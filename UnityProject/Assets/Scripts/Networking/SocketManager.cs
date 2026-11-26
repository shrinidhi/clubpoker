//
// Responsibilities:
//   - Socket.io client connection with JWT authentication handshake
//   - Connection state machine (Disconnected, Connecting, Connected, Reconnecting)
//   - Automatic reconnection within the 60-second backend grace period
//
// Usage:
//   SocketManager.Instance.Connect(accessToken)    ← call after login
//   SocketManager.Instance.Disconnect()            ← call on logout
//   SocketManager.Instance.On("event", handler)    ← subscribe to server events
//   SocketManager.Instance.Emit("event", payload)  ← send events to server
//
// Subscribe to lifecycle events:
//   SocketManager.Instance.OnStateChanged    += YourHandler
//   SocketManager.Instance.OnAuthenticated   += YourHandler
//   SocketManager.Instance.OnReconnectFailed += YourHandler

using System;
using System.Collections;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using SocketIOClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ClubPoker.Core;
using ClubPoker.Networking.Models;

namespace ClubPoker.Networking
{
    public class SocketManager : MonoBehaviour
    {
        public static SocketManager Instance { get; private set; }

        #region Public Events

        /// <summary>Fired whenever the connection state changes.</summary>
        public event Action<SocketConnectionState> OnStateChanged;

        public static event Action<string> OnAppBackgrounded;
        public static event Action<int>    OnCountdownTick;

        /// <summary>
        /// Fired when socket:authenticated is received from the server.
        /// Subscribers should emit player:join_table or player:reconnect at this point.
        /// </summary>
        public event Action<SocketAuthenticatedPayload> OnAuthenticated;

        /// <summary>
        /// Fired when all reconnection attempts are exhausted (60-second grace period expired).
        /// Subscribers should navigate the player back to Lobby and clear table state.
        /// </summary>
        public event Action OnReconnectFailed;

        /// <summary>
        /// Fired when the server refuses the handshake for too many failed logins,
        /// or a connect is skipped because that block is still running. No retry
        /// can succeed until it lifts, so screens waiting on the socket (a join, the
        /// reconnecting overlay) must stop waiting and let the player out.
        /// </summary>
        public event Action OnRateLimited;

        /// <summary>
        /// Fired when an unexpected mid-game disconnect starts the reconnect sequence.
        /// The Game layer (ReconnectHandler) handles this by refreshing the JWT via
        /// AuthManager — the cached handshake token may have expired during the hand,
        /// and Networking cannot reference Auth directly.
        /// </summary>
        public event Action OnReconnecting;

        #endregion

        #region Constants

        private const int    RECONNECT_INTERVAL_SECONDS = 5;
        private const int    RECONNECT_MAX_ATTEMPTS      = 12; // 12 × 5s = 60s
        private const string EVENT_AUTHENTICATED         = "socket:authenticated";

        #endregion

        #region Private Fields

        private SocketIOUnity         _socket;
        private SocketConnectionState _state                = SocketConnectionState.Disconnected;
        private string                _accessToken;
        private string                _currentTableId;
        private bool                  _intentionalDisconnect;
        private int                   _reconnectAttempts;
        private Coroutine             _reconnectCoroutine;

        // Server rejected the handshake token this reconnect cycle. First time we
        // refresh and keep going; second time we stop — retrying a token the
        // server won't take only feeds its "too many failed attempts" block.
        private int                   _authRejectionsThisCycle;

        // Server said "too many failed authentication attempts". Every attempt
        // during the block counts against us, so don't make any until this time.
        // The wait doubles each time the server is still blocking when we come
        // back (1 → 2 → 4 → 8 min) and resets once a connection authenticates.
        //
        // Silent on purpose: this happens on background reconnects (unlocking the
        // phone), not when the player logs in, so a "too many login attempts" toast
        // was wrong — and re-shown on every attempt, it never seemed to go away.
        private const float           RATE_LIMIT_BACKOFF_SECONDS     = 60f;
        private const float           RATE_LIMIT_MAX_BACKOFF_SECONDS = 480f;
        private float                 _rateLimitedUntil;
        private int                   _rateLimitStrikes;
        private Coroutine             _rateLimitRetryCoroutine;

        // Set the first time the socket authenticates. Before that there's no
        // "dropped" socket to restore — see RestoreIdleSocketRoutine.
        private bool                  _hasBeenConnected;

        private const float           IDLE_RECONNECT_DELAY_SECONDS = 2f;
        private Coroutine             _idleReconnectCoroutine;

        private bool                  _refreshedBeforeConnect;

        private readonly Dictionary<string, Action<string>> _eventHandlers = new();

        #endregion

        #region Public Properties

        /// <summary>Current connection state. Read-only — changed only via SetState().</summary>
        public SocketConnectionState State          => _state;
        public bool                  IsConnected    => _state == SocketConnectionState.Connected;
        public bool                  IsReconnecting => _state == SocketConnectionState.Reconnecting;

        public static event Action OnInstanceReady;
        /// <summary>
        /// The tableId the player is currently seated at.
        /// Set by TableJoinHandler after a successful join.
        /// Used by the reconnect flow to know which table to return to.
        /// </summary>
        public string CurrentTableId => _currentTableId;

        #endregion

        #region Unity Lifecycle

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            OnInstanceReady?.Invoke();
        }

        private void OnDestroy()
        {
            DisconnectInternal();
        }

        private void OnApplicationPause(bool paused)
        {
            // App backgrounded while seated at a table.
            // Notify ReconnectHandler immediately so it can fetch the reconnect token
            // while the JWT is still valid — before the socket drops.
            if (paused && IsConnected && !string.IsNullOrEmpty(_currentTableId))
            {
                Debug.Log("[SocketManager] App backgrounded — notifying ReconnectHandler.");
                OnAppBackgrounded?.Invoke(_currentTableId);
            }

            // Back from background off a table (club / menu screens): the OS often
            // killed the socket while the phone was locked. Table resumes are
            // driven by ReconnectHandler, so leave those alone.
            if (!paused && string.IsNullOrEmpty(_currentTableId))
                RestoreIdleSocketAfter(0f);
        }

        /// <summary>
        /// Reconnect a socket that dropped on its own while no table was open.
        /// Skipped after a deliberate Disconnect (logout), while already
        /// connecting, and while the server's login block is running — any attempt
        /// then only extends the block.
        /// </summary>
        private void RestoreIdleSocketAfter(float delaySeconds)
        {
            if (_idleReconnectCoroutine != null)
                StopCoroutine(_idleReconnectCoroutine);
            _idleReconnectCoroutine = StartCoroutine(RestoreIdleSocketRoutine(delaySeconds));
        }

        private IEnumerator RestoreIdleSocketRoutine(float delaySeconds)
        {
            if (delaySeconds > 0f)
                yield return new WaitForSecondsRealtime(delaySeconds);
            _idleReconnectCoroutine = null;

            // Only a socket that was up and then dropped. App start fires a resume
            // too — before config / login are ready, that isn't ours to connect.
            if (!_hasBeenConnected ||
                _intentionalDisconnect ||
                _state != SocketConnectionState.Disconnected ||
                !string.IsNullOrEmpty(_currentTableId) ||
                _rateLimitedUntil > Time.realtimeSinceStartup)
                yield break;

            string token = ApiClient.Instance != null ? ApiClient.Instance.AccessToken : _accessToken;
            if (string.IsNullOrEmpty(token))
                yield break;

            Debug.Log("[SocketManager] Socket dropped off-table — reconnecting.");
            Connect(token);
        }

        #endregion

        #region Public API — Connection

        /// <summary>
        /// Connect to the Socket.io server with JWT authentication.
        /// JWT is sent in the Socket.io handshake auth object:
        ///   { auth: { token: accessToken } }
        /// On success the server emits socket:authenticated.
        /// On failure (A001) the socket is immediately disconnected by the server.
        /// </summary>
        public void Connect(string accessToken)
        {
            Debug.Log("[SocketManager] Connect called.");
            if (string.IsNullOrEmpty(accessToken))
            {
                Debug.LogError("[SocketManager] Cannot connect — access token is null.");
                return;
            }

            if (_state == SocketConnectionState.Connected ||
                _state == SocketConnectionState.Connecting)
            {
                Debug.LogWarning("[SocketManager] Already connected or connecting — ignoring.");
                return;
            }

            if (IsRateLimited())
                return;

            // No server URL yet (config still loading). Checked before the state
            // flips to Connecting — failing after it left the state stuck there,
            // and every later Connect was ignored as "already connecting".
            if (ConfigManager.Instance == null || ConfigManager.Instance.Config == null)
            {
                Debug.LogWarning("[SocketManager] Config not loaded yet — not connecting.");
                return;
            }

            // An expired token is a guaranteed rejection that counts toward the
            // server's block. Refresh instead — AuthManager.RefreshSessionAsync
            // calls Connect again with the new token once it succeeds.
            string freshest = ApiClient.Instance != null && !string.IsNullOrEmpty(ApiClient.Instance.AccessToken)
                ? ApiClient.Instance.AccessToken
                : accessToken;
            // Only once in a row: if the token still looks expired when the refresh
            // calls back in (wrong device clock), connect anyway rather than loop.
            if (!_refreshedBeforeConnect && ApiClient.IsTokenExpired(freshest) && ApiClient.Instance != null)
            {
                _refreshedBeforeConnect = true;
                Debug.Log("[SocketManager] Token expired — refreshing before connecting.");
                ApiClient.Instance.RefreshAccessTokenAsync().Forget();
                return;
            }
            _refreshedBeforeConnect = false;

            _accessToken           = accessToken;
            _intentionalDisconnect = false;

            SetState(SocketConnectionState.Connecting);
            InitialiseSocket();
        }

        /// <summary>
        /// Cleanly disconnect. Call on logout or when leaving a table permanently.
        /// Prevents automatic reconnection from triggering.
        /// </summary>
        public void Disconnect()
        {
            _intentionalDisconnect   = true;
            _currentTableId          = null;
            _authRejectionsThisCycle = 0;
            if (_idleReconnectCoroutine != null)
            {
                StopCoroutine(_idleReconnectCoroutine);
                _idleReconnectCoroutine = null;
            }
            StopReconnectCoroutine();
            DisconnectInternal();
            SetState(SocketConnectionState.Disconnected);
        }

        /// <summary>
        /// Leaving a table: drop this socket (and every table room it was in) and
        /// open a fresh one. The same socket carries the club / player-notification
        /// rooms, so a plain Disconnect after a leave left the club screen with no
        /// live events (chip requests, buy-in results, scroll messages…) until the
        /// next token refresh or table join. ClubSocketHandler rejoins those rooms
        /// when the new socket authenticates.
        /// </summary>
        public void ReconnectWithoutTable()
        {
            Disconnect();

            string token = ApiClient.Instance != null ? ApiClient.Instance.AccessToken : null;
            if (!string.IsNullOrEmpty(token))
                Connect(token);
        }

        /// <summary>
        /// Set the table the player is currently seated at.
        /// Called by TableJoinHandler after game:state_update confirms the join.
        /// </summary>
        public void SetCurrentTable(string tableId)
        {
            _currentTableId = tableId;
            Debug.Log($"[SocketManager] Current table: {tableId}");
        }

        /// <summary>Clear the current table context when leaving a table.</summary>
        public void ClearCurrentTable() => _currentTableId = null;

        #endregion

        #region Public API — Events

        /// <summary>
        /// Subscribe to a Socket.io server event.
        /// The handler receives the raw JSON string.
        /// Parse with JsonConvert.DeserializeObject on the calling side.
        /// Callback is guaranteed to run on the Unity main thread.
        /// </summary>
        public void On(string eventName, Action<string> handler)
        {
            if (_socket == null)
            {
                Debug.LogError($"[SocketManager] Cannot subscribe to '{eventName}' — socket not initialised.");
                return;
            }
            // One handler per event, by design: InitialiseSocket() builds a fresh
            // socket on every reconnect attempt and ReapplyEventHandlers() replays
            // this dictionary, so re-registering has to replace rather than stack.
            //
            // The trap is that a SECOND component claiming an event silently evicts
            // the first — and because the dictionary is overwritten too, every later
            // socket gets the wrong handler as well. That's how ReconnectHandler took
            // game:state_update from TableJoinHandler and the table stopped rendering
            // after any reconnect. Shout about it rather than failing silently.
            if (_eventHandlers.TryGetValue(eventName, out Action<string> existing) &&
                existing != null && existing != handler &&
                existing.Target != handler.Target)
            {
                Debug.LogError(
                    $"[SocketManager] '{eventName}' is being re-registered by " +
                    $"{handler.Target?.GetType().Name ?? "?"}, replacing " +
                    $"{existing.Target?.GetType().Name ?? "?"}. Only ONE component may " +
                    $"own an event — the previous owner will stop receiving it.");
            }

            _socket.Off(eventName);
            _eventHandlers[eventName] = handler;

            _socket.On(eventName, response =>
            {
                try
                {
                    string json = response.GetValue().ToString() ?? "null";
                    Debug.Log($"[SocketManager] ← {eventName}: {json}");
                    UnityThread.ExecuteInUpdate(() => handler?.Invoke(json));
                }
                catch (Exception e)
                {
                    Debug.LogError($"[SocketManager] Error handling '{eventName}': {e.Message}");
                }
            });
        }

        /// <summary>Unsubscribe from a Socket.io server event.</summary>
        public void Off(string eventName)
        {
            if (_socket == null) return;
            _socket.Off(eventName);
            _eventHandlers.Remove(eventName);
        }

        /// <summary>
        /// Emit a Socket.io event with a payload object.
        /// The payload is serialised to JSON automatically.
        /// </summary>
        public void Emit(string eventName, object payload)
        {
            if (!IsConnected)
            {
                Debug.LogWarning($"[SocketManager] Cannot emit '{eventName}' — not connected.");
                return;
            }

            string json = JsonConvert.SerializeObject(payload);

            // Newtonsoft parses nested values into JObject/JArray, and the socket
            // library serialises with System.Text.Json, which sees a JObject as an
            // IEnumerable of properties and writes it as [] — so a nested block like
            // {"autoRebuy":{"enabled":true}} left here as JObject arrives at the
            // server as {"autoRebuy":{"enabled":[],"thresholdPct":[]}}. Flatten the
            // tokens to plain dictionaries/lists/primitives first.
            var parsed = JsonConvert.DeserializeObject<Dictionary<string, object>>(json);
            var data   = new Dictionary<string, object>();

            if (parsed != null)
            {
                foreach (var pair in parsed)
                    data[pair.Key] = ToPlainObject(pair.Value);
            }

            _socket.Emit(eventName, data);
            Debug.Log($"[SocketManager] → {eventName}: {json}");
        }

        /// <summary>
        /// Newtonsoft JToken → plain CLR object, recursively. Anything that isn't a
        /// token is already plain and passes through untouched.
        /// </summary>
        private static object ToPlainObject(object value)
        {
            switch (value)
            {
                case JObject obj:
                {
                    var map = new Dictionary<string, object>();

                    foreach (var property in obj.Properties())
                        map[property.Name] = ToPlainObject(property.Value);

                    return map;
                }

                case JArray array:
                {
                    var list = new List<object>();

                    foreach (JToken item in array)
                        list.Add(ToPlainObject(item));

                    return list;
                }

                case JValue jvalue:
                    return jvalue.Value;

                default:
                    return value;
            }
        }

        /// <summary>Emit a Socket.io event with no payload.</summary>

        public void Emit(string eventName)
        {
            if (!IsConnected)
            {
                Debug.LogWarning($"[SocketManager] Cannot emit '{eventName}' — not connected.");
                return;
            }
            _socket.Emit(eventName);
        }

        #endregion

        #region Socket Initialisation

        private void InitialiseSocket()
        {
            DisconnectInternal();

            string serverUrl = ConfigManager.Instance.Config.webSocketUrl;

            // Always handshake with the freshest token. ApiClient is the source of
            // truth — its token is rotated by AuthManager.RefreshSessionAsync (on
            // 401 or on a reconnect refresh). Falling back to the cached _accessToken
            // only if ApiClient has none. Without this, a JWT that expired during the
            // hand would be reused on every reconnect attempt → "Invalid or expired token".
            if (ApiClient.Instance != null && !string.IsNullOrEmpty(ApiClient.Instance.AccessToken))
                _accessToken = ApiClient.Instance.AccessToken;

            var options = new SocketIOOptions
            {
                // JWT sent in Socket.io handshake auth object
                // Server reads: socket.handshake.auth.token
                Auth = new Dictionary<string, string>
                {
                    { "token", _accessToken }
                },
                Transport            = SocketIOClient.Transport.TransportProtocol.WebSocket,
                // We own reconnection (grace period, token refresh). The library's
                // own reconnect is on by default and ignores ReconnectionAttempts
                // for its first try: after a lock-screen / network drop it re-ran
                // the handshake with the token baked into these options — often
                // expired by then. Each of those is a failed login on the server,
                // and enough of them trip its "too many attempts" block.
                Reconnection         = false,
                ReconnectionAttempts = 0,
                ConnectionTimeout    = TimeSpan.FromSeconds(10)
            };

            _socket = new SocketIOUnity(serverUrl, options);

            BindSocketEvents();
            ReapplyEventHandlers();
            _socket.Connect();

            Debug.Log($"[SocketManager] Connecting to {serverUrl}...");
        }

        // Re-registers all handlers that were subscribed via On() onto the new socket.
        // Required after reconnect — InitialiseSocket creates a fresh _socket instance.
        private void ReapplyEventHandlers()
        {
            foreach (var kvp in _eventHandlers)
            {
                string eventName = kvp.Key;
                Action<string> handler = kvp.Value;
                _socket.On(eventName, response =>
                {
                    try
                    {
                        string json = response.GetValue().ToString();
                        UnityThread.ExecuteInUpdate(() => handler?.Invoke(json));
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[SocketManager] Error handling '{eventName}': {e.Message}");
                    }
                });
            }
        }

        #endregion

        #region Socket Event Binding

        private void BindSocketEvents()
        {
            // A disposed socket can still raise late events (seen: "transport close"
            // then "Invalid or expired token" well after a leave's Disconnect). They
            // belong to a connection we've already let go of — ignore them, or they
            // log as errors and drive this manager's state for the live socket.
            var socket = _socket;
            bool IsStale() => !ReferenceEquals(socket, _socket);

            _socket.OnConnected += (sender, args) =>
            {
                UnityThread.ExecuteInUpdate(() =>
                {
                    if (IsStale()) return;
                    Debug.Log("[SocketManager] Transport connected — awaiting authentication.");
                });
            };

            _socket.On(EVENT_AUTHENTICATED, response =>
            {
                UnityThread.ExecuteInUpdate(() =>
                {
                    if (IsStale()) return;
                    try
                    {
                        string json = response.GetValue().ToString();

                        Debug.Log(
                            "[SocketManager] =============================");

                        Debug.Log(
                            "[SocketManager] socket:authenticated RECEIVED");

                        Debug.Log(
                            "[SocketManager] RAW AUTH RESPONSE: " + json);

                        var payload =
                            JsonConvert.DeserializeObject<SocketAuthenticatedPayload>(json);

                        _reconnectAttempts       = 0;
                        _authRejectionsThisCycle = 0;
                        _rateLimitStrikes        = 0;
                        _hasBeenConnected        = true;
                        StopRateLimitRetry();

                        SetState(SocketConnectionState.Connected);

                        Debug.Log(
                            $"[SocketManager] Authenticated. " +
                            $"PlayerId: {payload?.PlayerId}, " +
                            $"Username: {payload?.Username}");

                        Debug.Log(
                            "[SocketManager] Invoking OnAuthenticated...");

                        OnAuthenticated?.Invoke(payload);

                        Debug.Log(
                            "[SocketManager] OnAuthenticated invoked.");

                        Debug.Log(
                            "[SocketManager] =============================");
                    }
                    catch (Exception e)
                    {
                        Debug.LogError(
                            "[SocketManager] Failed to parse socket:authenticated: " +
                            e.Message);
                    }
                });
            });

            _socket.OnDisconnected += (sender, reason) =>
            {
                UnityThread.ExecuteInUpdate(() =>
                {
                    if (IsStale()) return;
                    Debug.LogWarning($"[SocketManager] Disconnected — reason: {reason}");

                    if (_intentionalDisconnect)
                    {
                        SetState(SocketConnectionState.Disconnected);
                        return;
                    }

                    // Unexpected disconnect while at a table — begin reconnect sequence
                    if (!string.IsNullOrEmpty(_currentTableId))
                    {
                        Debug.Log("[SocketManager] Unexpected disconnect during game — starting reconnect.");
                        StartReconnection();
                    }
                    else
                    {
                        // Not at a table, but the socket still carries the club and
                        // player-notification rooms. The library no longer
                        // reconnects by itself, so bring it back once (fresh token).
                        SetState(SocketConnectionState.Disconnected);
                        DisconnectInternal();
                        RestoreIdleSocketAfter(IDLE_RECONNECT_DELAY_SECONDS);
                    }
                });
            };

            _socket.OnError += (sender, error) =>
            {
                UnityThread.ExecuteInUpdate(() =>
                {
                    if (IsStale()) return;
                    HandleSocketError(error);
                });
            };

        }

        #endregion

        #region Errors

        // Connect errors used to be logged as "Auth failed (A001) — JWT invalid or
        // expired" whatever the server said, which hid the real cause (e.g. the
        // server's login rate limit). Now: log the server's reason, and react to it.
        private void HandleSocketError(string error)
        {
            string msg = error ?? string.Empty;

            // CP-337: the session was revoked (logged in elsewhere). No retry can
            // succeed, so stop here and let Auth log out.
            if (msg.IndexOf("session has ended", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Debug.LogWarning($"[SocketManager] Session revoked by server — not reconnecting. Server: {msg}");
                Disconnect();
                ApiClient.Instance?.NotifySessionRevoked(null);
                return;
            }

            bool rateLimited = msg.IndexOf("too many", StringComparison.OrdinalIgnoreCase) >= 0;
            bool authRejected = !rateLimited &&
                (msg.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 msg.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 msg.IndexOf("unauthori", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 msg.Contains("A001") || msg.Contains("A002"));

            if (rateLimited)
            {
                _rateLimitStrikes++;
                float backoff = Mathf.Min(
                    RATE_LIMIT_BACKOFF_SECONDS * Mathf.Pow(2f, _rateLimitStrikes - 1),
                    RATE_LIMIT_MAX_BACKOFF_SECONDS);

                Debug.LogError($"[SocketManager] Server is blocking logins (rate limit, " +
                               $"strike {_rateLimitStrikes}) — retrying silently in {backoff}s. " +
                               $"Server: {msg}");
                _rateLimitedUntil = Time.realtimeSinceStartup + backoff;
                ScheduleRateLimitRetry();

                if (_intentionalDisconnect)
                    return;

                // A token refresh mid-reconnect flips the state to Connecting, so the
                // state alone can't say a reconnect just died. The running loop can.
                bool wasReconnecting = _state == SocketConnectionState.Reconnecting ||
                                       _reconnectCoroutine != null;
                StopReconnectCoroutine();
                DisconnectInternal();
                SetState(SocketConnectionState.Disconnected);
                if (wasReconnecting)
                    OnReconnectFailed?.Invoke();
                OnRateLimited?.Invoke();
                return;
            }

            Debug.LogError(authRejected
                ? $"[SocketManager] Server rejected the socket token: {msg}"
                : $"[SocketManager] Error: {msg}");

            if (_intentionalDisconnect || !authRejected)
            {
                // Same as before for non-auth errors during the first connect.
                if (!_intentionalDisconnect && _state == SocketConnectionState.Connecting)
                    SetState(SocketConnectionState.Disconnected);
                return;
            }

            _authRejectionsThisCycle++;

            if (_state == SocketConnectionState.Connecting)
            {
                SetState(SocketConnectionState.Disconnected);

                // One refresh; AuthManager.RefreshSessionAsync reconnects on success.
                if (_authRejectionsThisCycle == 1 && ApiClient.Instance != null)
                {
                    Debug.Log("[SocketManager] Refreshing token and retrying once.");
                    ApiClient.Instance.RefreshAccessTokenAsync().Forget();
                }
                return;
            }

            if (_state == SocketConnectionState.Reconnecting)
            {
                if (_authRejectionsThisCycle == 1 && ApiClient.Instance != null)
                {
                    // The loop's next attempt picks up the new token from ApiClient.
                    Debug.Log("[SocketManager] Refreshing token before the next reconnect attempt.");
                    ApiClient.Instance.RefreshAccessTokenAsync().Forget();
                    return;
                }

                Debug.LogError("[SocketManager] Token rejected again after refresh — stopping reconnect.");
                StopReconnectCoroutine();
                DisconnectInternal();
                SetState(SocketConnectionState.Disconnected);
                OnReconnectFailed?.Invoke();
            }
        }

        private bool IsRateLimited()
        {
            float left = _rateLimitedUntil - Time.realtimeSinceStartup;
            if (left <= 0f)
                return false;

            Debug.LogWarning($"[SocketManager] Server login block — not connecting for another {Mathf.CeilToInt(left)}s.");
            OnRateLimited?.Invoke();
            return true;
        }

        /// <summary>
        /// Reconnect by itself once the block lifts — nothing else would: the idle
        /// restore only runs on resume, and the table screen has already given up.
        /// Survives Disconnect() on purpose (the table calls it when it gives up);
        /// a logout is told apart by its cleared token.
        /// </summary>
        private void ScheduleRateLimitRetry()
        {
            StopRateLimitRetry();
            _rateLimitRetryCoroutine = StartCoroutine(RateLimitRetryRoutine());
        }

        private void StopRateLimitRetry()
        {
            if (_rateLimitRetryCoroutine == null)
                return;
            StopCoroutine(_rateLimitRetryCoroutine);
            _rateLimitRetryCoroutine = null;
        }

        private IEnumerator RateLimitRetryRoutine()
        {
            // Realtime: keeps counting across the phone being locked.
            while (Time.realtimeSinceStartup < _rateLimitedUntil)
                yield return new WaitForSecondsRealtime(
                    Mathf.Max(0.5f, _rateLimitedUntil - Time.realtimeSinceStartup));

            _rateLimitRetryCoroutine = null;

            // Already back (a resume or a screen reconnected first), or logged out.
            if (_state != SocketConnectionState.Disconnected)
                yield break;

            string token = ApiClient.Instance != null ? ApiClient.Instance.AccessToken : null;
            if (string.IsNullOrEmpty(token))
                yield break;

            Debug.Log("[SocketManager] Login block over — reconnecting.");

            if (!string.IsNullOrEmpty(_currentTableId))
                StartReconnection();
            else
                Connect(token);
        }

        #endregion

        #region Reconnection

        /// <summary>
        /// The network went away. Socket.io only notices a dead link when a ping goes
        /// unanswered, and it uses the server's handshake values for that — currently
        /// pingInterval 25s + pingTimeout 60s, so ~85 seconds of silence before it
        /// reacts. On Android the OS usually tears the socket down and we get an error
        /// immediately, but on desktop (and behind captive portals, or on a wifi link
        /// that is associated but dead) the socket just goes quiet and nothing fires.
        /// NetworkMonitor knows sooner, so let it drive.
        /// </summary>
        public void NotifyNetworkLost()
        {
            if (string.IsNullOrEmpty(_currentTableId))
                return;

            if (_state == SocketConnectionState.Reconnecting)
                return;

            Debug.LogWarning("[SocketManager] Network lost — reconnecting without waiting for ping timeout.");
            StartReconnection();
        }

        /// <summary>
        /// Restart the reconnect cycle from zero, on demand. Used by the "I'm back"
        /// button so a player whose grace period lapsed while their network was down
        /// can retry the moment it returns, instead of being stranded.
        /// </summary>
        public void RetryReconnectNow()
        {
            if (_state == SocketConnectionState.Connected)
            {
                Debug.Log("[SocketManager] Manual reconnect ignored — already connected.");
                return;
            }

            Debug.Log("[SocketManager] Manual reconnect requested.");
            StartReconnection();
        }

        private void StartReconnection()
        {
            if (IsRateLimited())
            {
                SetState(SocketConnectionState.Disconnected);
                OnReconnectFailed?.Invoke();
                return;
            }

            SetState(SocketConnectionState.Reconnecting);
            _reconnectAttempts = 0;
            _authRejectionsThisCycle = 0;

            // Ask the Game layer to refresh the JWT before we retry the handshake.
            // The refresh updates ApiClient.AccessToken, which InitialiseSocket reads.
            OnReconnecting?.Invoke();

            StopReconnectCoroutine();
            _reconnectCoroutine = StartCoroutine(ReconnectCoroutine());
        }

        private IEnumerator ReconnectCoroutine()
        {
            Debug.Log($"[SocketManager] Reconnect started — " +
                      $"{RECONNECT_MAX_ATTEMPTS} attempts × {RECONNECT_INTERVAL_SECONDS}s = 60s grace period.");

            // The countdown is a clock, not an attempt counter. Emitting it once per
            // attempt made the label jump 60 → 55 → 50, because attempts are 5s
            // apart. Track the whole grace period and emit on each whole second.
            const float GRACE_SECONDS = RECONNECT_MAX_ATTEMPTS * RECONNECT_INTERVAL_SECONDS;

            float graceElapsed = 0f;
            int lastEmitted = -1;

            OnCountdownTick?.Invoke((int)GRACE_SECONDS);
            lastEmitted = (int)GRACE_SECONDS;

            while (_reconnectAttempts < RECONNECT_MAX_ATTEMPTS)
            {
                _reconnectAttempts++;

                Debug.Log($"[SocketManager] Reconnect attempt " +
                          $"{_reconnectAttempts}/{RECONNECT_MAX_ATTEMPTS} " +
                          $"(~{Mathf.Max(0, Mathf.CeilToInt(GRACE_SECONDS - graceElapsed))}s remaining)");

                // The JWT refresh started by OnReconnecting runs alongside this loop,
                // so the first attempt could otherwise go out with the old, expired
                // token — a certain rejection that counts toward the server's block.
                if (ApiClient.IsTokenExpired(ApiClient.Instance != null ? ApiClient.Instance.AccessToken : _accessToken))
                    Debug.Log("[SocketManager] Token still expired — waiting for refresh, skipping this attempt.");
                else
                    InitialiseSocket();

                // Wait up to RECONNECT_INTERVAL_SECONDS for connection
                float elapsed = 0f;
                while (elapsed < RECONNECT_INTERVAL_SECONDS)
                {
                    if (_state == SocketConnectionState.Connected)
                    {
                        Debug.Log("[SocketManager] Reconnect successful.");
                        _reconnectCoroutine = null;
                        yield break;
                    }

                    elapsed      += Time.deltaTime;
                    graceElapsed += Time.deltaTime;

                    int remaining = Mathf.Max(0, Mathf.CeilToInt(GRACE_SECONDS - graceElapsed));
                    if (remaining != lastEmitted)
                    {
                        lastEmitted = remaining;
                        OnCountdownTick?.Invoke(remaining);
                    }

                    yield return null;
                }
            }

            // Grace period exhausted
            Debug.LogError("[SocketManager] All reconnect attempts failed. Grace period expired.");
            SetState(SocketConnectionState.Disconnected);
            OnReconnectFailed?.Invoke();
            _reconnectCoroutine = null;
        }

        private void StopReconnectCoroutine()
        {
            if (_reconnectCoroutine == null) return;
            StopCoroutine(_reconnectCoroutine);
            _reconnectCoroutine = null;
        }

        #endregion

        #region State Machine

        /// <summary>
        /// The only method that changes connection state.
        /// Never set _state directly — always go through SetState().
        /// Fires OnStateChanged so all subscribers stay in sync.
        /// </summary>
        private void SetState(SocketConnectionState newState)
        {
            if (_state == newState) return;
            SocketConnectionState previous = _state;
            _state = newState;

            if (newState == SocketConnectionState.Connected)
                _authRejectionsThisCycle = 0;

            Debug.Log($"[SocketManager] {previous} → {newState}");
            OnStateChanged?.Invoke(newState);
        }

        #endregion

        #region Internal Helpers

        private void DisconnectInternal()
        {
            if (_socket == null) return;
            try
            {
                _socket.Disconnect();
                _socket.Dispose();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SocketManager] Disconnect error: {e.Message}");
            }
            finally
            {
                _socket = null;
            }
        }

        #endregion
    }
}