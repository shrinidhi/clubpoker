
using ClubPoker.Core;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace ClubPoker.Auth
{
    /// <summary>
    /// Singleton MonoBehaviour that owns all authentication flows:
    /// registration, login, logout, silent token refresh, and guest sessions.
    ///
    /// Views call AuthManager methods and react to the returned result objects
    /// defined in AuthViewModels.cs.
    ///
    /// AuthManager is the ONLY class that reads and writes TokenStore.
    /// ApiClient is the ONLY class that makes HTTP calls.
    /// </summary>
    public class AuthManager : MonoBehaviour, IAuthProvider
    {
        public static AuthManager Instance { get; private set; }

        /// <summary>
        /// The current player's runtime session.
        /// Read by any system that needs identity (lobby, game, UI chips display).
        /// </summary>

        public UserSession Session { get; set; } = new UserSession();

        /// <summary>
        /// Raised after the session's name / avatar change (nickname or avatar
        /// saved, full profile loaded), so screens already showing them — the
        /// main-menu header — refresh without a scene reload.
        /// </summary>
        public static event Action OnProfileChanged;

        // Ensures only one token refresh runs at a time.
        // If multiple requests hit 401 simultaneously, the first acquires the
        // lock and refreshes. The rest wait, then return true since the token
        // is already fresh by the time they proceed.
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        // ── Lifecycle ─────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;

            DontDestroyOnLoad(gameObject);
        }

        private void Start()
        {
            ApiClient.Instance.SetAuthProvider(this);
            SoundSettings.OnChanged += OnSoundToggled;
            MusicSettings.OnChanged += OnMusicToggled;
            Loc.OnLanguageChanged += OnLanguageChanged;
            RestoreSessionFromStorage();
        }

        private void OnDestroy()
        {
            SoundSettings.OnChanged -= OnSoundToggled;
            MusicSettings.OnChanged -= OnMusicToggled;
            Loc.OnLanguageChanged -= OnLanguageChanged;
        }

        /// <summary>
        /// On cold start, check TokenStore for a persisted token and push it
        /// into ApiClient so authenticated requests work immediately without
        /// the user needing to log in again.
        /// </summary>
        private void RestoreSessionFromStorage()
        {
            string accessToken = TokenStore.LoadAccessToken();
            if (!string.IsNullOrEmpty(accessToken))
            {
                string refreshToken = TokenStore.LoadRefreshToken();
                ApiClient.Instance.SetTokens(accessToken, refreshToken);
                Debug.Log("[AuthManager] Session restored from storage.");

                Session = new UserSession { Id = "restored" };
                LoadSettingsAsync().Forget();
                return;
            }

            string guestToken = TokenStore.LoadGuestToken();
            if (!string.IsNullOrEmpty(guestToken))
            {
                ApiClient.Instance.SetTokens(guestToken, null);
                Session.IsGuest = true;
                Debug.Log("[AuthManager] Guest session restored from storage.");
                LoadSettingsAsync().Forget();
            }
        }

        // ── Register ──────────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/auth/register
        ///
        /// Request:  { username, email, password, captchaId, captchaCode }
        /// Response: { status: "ok", data: { player: {...}, tokens: {...} } }
        ///
        /// Success → tokens stored, session populated, 1000 chip bonus returned.
        /// U001    → duplicate username, view highlights username field.
        /// U002    → duplicate email, view highlights email field.
        /// V001    → validation error e.g. weak password.
        /// A007    → rate limited, too many register attempts.
        /// </summary>
        public async UniTask<RegisterResult> RegisterAsync(
            string username, string email, string password,
            string captchaId, string captchaCode, bool rememberMe = true)
        {
            try
            {
                var request = new RegisterRequest
                {
                    Username = username,
                    Email = email,
                    Password = password,
                    CaptchaId = captchaId,
                    CaptchaCode = captchaCode
                };

                // Register returns the same player + tokens shape as login
                LoginResponse data =
                    await ApiClient.Instance.Post<LoginResponse>(
                        "/api/auth/register", request);

                TokenStore.SaveTokens(
                    data.Tokens.AccessToken,
                    data.Tokens.RefreshToken,
                    rememberMe);

                ApiClient.Instance.SetTokens(
                    data.Tokens.AccessToken,
                    data.Tokens.RefreshToken);

                Session = UserSession.From(data.Player);

                SocketManager.Instance.Connect(data.Tokens.AccessToken);
                LoadSettingsAsync().Forget();

                TokenStore.SaveRememberedLogin(rememberMe ? email : null);

                Debug.Log($"[AuthManager] Register success. User: {data.Player.Username}");

                return new RegisterResult { Success = true };
            }
            catch (ValidationException e)
            {
                // V001 weak password — U001/U002 duplicate field errors
                // View switches on ErrorCode to highlight the correct field
                Debug.LogWarning($"[AuthManager] Register validation error: {e.Code} — {e.Message}");
                return new RegisterResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (AuthException e) when (e.Code == "A007")
            {
                Debug.LogWarning("[AuthManager] Register rate limited.");
                return new RegisterResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (ApiException e)
            {
                Debug.LogError($"[AuthManager] Register failed: {e.Code} — {e.Message}");
                return new RegisterResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Register unexpected error: {e.Message}");
                return new RegisterResult
                {
                    Success = false,
                    ErrorCode = "N001",
                    ErrorMessage = Loc.Get("network_error")
                };
            }
        }

        // ── Login ─────────────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/auth/login
        ///
        /// Request:  { email, password } or { username, password }
        /// Response: { status: "success", data: { player: {...}, tokens: {...} } }
        ///
        /// Success → tokens stored, session populated.
        /// A006    → wrong password, view shows inline error on password field.
        /// A007    → account locked, view shows lockout countdown timer.
        /// </summary>
        /// <summary>Login refused (403): the account is self-excluded or banned. The
        /// server's message says which; never retried.</summary>
        public const string AccountExcludedCode = "A015";

        /// <param name="emailOrUsername">Contains '@' → sent as email, else as username.</param>
        public async UniTask<LoginResult> LoginAsync(
            string emailOrUsername, string password, bool rememberMe = true)
        {
            try
            {
                bool isEmail = emailOrUsername.Contains("@");
                var request = new LoginRequest
                {
                    Email = isEmail ? emailOrUsername : null,
                    Username = isEmail ? null : emailOrUsername,
                    Password = password
                };

                LoginResponse data =
                    await ApiClient.Instance.Post<LoginResponse>(
                        "/api/auth/login", request);

                StartSession(data, rememberMe);

                // Remember Me → pre-fill what they typed next time; off → forget it.
                TokenStore.SaveRememberedLogin(rememberMe ? emailOrUsername : null);
                TokenStore.SaveRememberedPassword(rememberMe ? password : null);

                Debug.Log($"[AuthManager] Login success. User: {data.Player.Username}");

                return new LoginResult { Success = true };
            }
            catch (AuthException e) when (e.Code == "A007")
            {
                // Account locked — pass remaining seconds to view for countdown
                Debug.LogWarning($"[AuthManager] Account locked. Remaining: {e.LockoutRemainingSeconds}s");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message,
                    LockoutRemainingSeconds = e.LockoutRemainingSeconds
                };
            }
            catch (ApiException e) when (e.Code == AccountExcludedCode)
            {
                // Self-excluded or banned: this account can't log in again, so stop
                // anything from trying — the Login prefill (remembered login +
                // password) and a stored session Splash would try at every start.
                Debug.LogWarning($"[AuthManager] Login refused, account excluded/banned: {e.Message}");

                TokenStore.SaveRememberedLogin(null);
                TokenStore.SaveRememberedPassword(null);
                ClearLocalSession();

                return new LoginResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (AuthException e) when (e.Code == "A006")
            {
                Debug.LogWarning("[AuthManager] Login failed: wrong password.");

                // The saved one may be out of date (changed on another device).
                TokenStore.SaveRememberedPassword(null);

                return new LoginResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (ApiException e)
            {
                Debug.LogError($"[AuthManager] Login failed: {e.Code} — {e.Message}");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Login unexpected error: {e.Message}");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = "N001",
                    ErrorMessage = Loc.Get("network_error")
                };
            }
        }

        /// <summary>
        /// Email or username of the last login made with Remember Me, for the
        /// Login screen to pre-fill. Survives logout and expired sessions; null if none.
        /// </summary>
        public string RememberedLogin => TokenStore.LoadRememberedLogin();

        /// <summary>Password saved with RememberedLogin, or null if none.</summary>
        public string RememberedPassword => TokenStore.LoadRememberedPassword();

        /// Store tokens, set the session and connect the socket after any login
        /// that returns { player, tokens } — email or social.
        private void StartSession(LoginResponse data, bool rememberMe)
        {
            TokenStore.SaveTokens(
                data.Tokens.AccessToken,
                data.Tokens.RefreshToken,
                rememberMe);

            string verifyRefresh = TokenStore.LoadRefreshToken();
            Debug.Log($"[AuthManager] Refresh token stored verify: {!string.IsNullOrEmpty(verifyRefresh)}");

            ApiClient.Instance.SetTokens(
                data.Tokens.AccessToken,
                data.Tokens.RefreshToken);

            Session = UserSession.From(data.Player);

            if (SocketManager.Instance != null)
                SocketManager.Instance.Connect(data.Tokens.AccessToken);

            LoadSettingsAsync().Forget();
        }

        // ── Player Settings ───────────────────────────────────────────────────

        /// <summary>
        /// Server-saved settings for the logged-in player. Null until loaded
        /// (and after logout) — screens should fall back to local values.
        /// </summary>
        public PlayerSettings Settings { get; private set; }

        /// Raised once settings arrive after login / session restore.
        public static event Action OnSettingsLoaded;

        // True while server values are pushed into local settings, so the
        // change events they fire aren't sent back to the server.
        private bool _applyingServerSettings;

        /// <summary>
        /// GET /api/player/settings — called after every login, register,
        /// guest session and session restore. Failure keeps local settings.
        /// </summary>
        public async UniTaskVoid LoadSettingsAsync()
        {
            try
            {
                // Session restore runs in Start, before AppInitializer has loaded the
                // config — ApiClient would NRE on Config.apiBaseUrl and settings were
                // silently skipped on every app restart. Wait for the server URL.
                await UniTask.WaitUntil(
                    () => ConfigManager.Instance != null && ConfigManager.Instance.IsConfigLoaded,
                    cancellationToken: this.GetCancellationTokenOnDestroy());

                var res = await ApiClient.Instance.Get<PlayerSettingsResponse>("/api/player/settings");
                Settings = res?.Settings;
                if (Settings == null) return;

                ApplySettingsLocally(Settings);
                OnSettingsLoaded?.Invoke();
                Debug.Log("[AuthManager] Settings loaded.");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AuthManager] Settings load failed (using local): {e.Message}");
            }
        }

        /// <summary>
        /// PUT /api/player/settings with only the changed fields, e.g.
        /// { "soundEnabled": false }. Guests are skipped — the server can't
        /// save their settings (guest ids aren't real users), so theirs stay
        /// on the device.
        /// </summary>
        public async UniTask UpdateSettingsAsync(Dictionary<string, object> changes)
        {
            if (Session == null || Session.IsGuest) return;

            // Session is never null — logged out it's an empty UserSession — so
            // the token is the real "logged in" check. Without it (e.g. changing
            // language on the Login screen) the server answers A001. The value is
            // already saved on the device; ApplySettingsLocally pushes it after login.
            if (string.IsNullOrEmpty(ApiClient.Instance?.AccessToken)) return;

            try
            {
                var res = await ApiClient.Instance.Put<PlayerSettingsResponse>(
                    "/api/player/settings", changes);

                if (res?.Settings != null)
                    Settings = res.Settings;
            }
            catch (Exception e)
            {
                // Local value already changed — the player keeps it on this device.
                Debug.LogWarning($"[AuthManager] Settings save failed: {e.Message}");
            }
        }

        // Push server values into the systems that use them.
        private void ApplySettingsLocally(PlayerSettings settings)
        {
            _applyingServerSettings = true;
            try
            {
                if (SoundSettings.IsOn != settings.SoundEnabled)
                    SoundSettings.SetOn(settings.SoundEnabled);

                if (MusicSettings.IsOn != settings.MusicEnabled)
                    MusicSettings.SetOn(settings.MusicEnabled);

                ApplyServerLanguage(settings.Language);
            }
            finally
            {
                _applyingServerSettings = false;
            }
        }

        private void OnSoundToggled(bool on)
        {
            if (_applyingServerSettings) return;

            UpdateSettingsAsync(new Dictionary<string, object> { ["soundEnabled"] = on }).Forget();
        }

        // Language picked before the server's settings arrived (e.g. on the Login
        // screen) wins and is pushed up; otherwise the server's choice is applied,
        // so the language follows the account across devices.
        private void ApplyServerLanguage(string serverLanguage)
        {
            if (Loc.ChosenByPlayerThisRun)
            {
                if (serverLanguage != Loc.Language)
                    UpdateSettingsAsync(new Dictionary<string, object> { ["language"] = Loc.Language }).Forget();
                return;
            }

            if (Loc.IsSupported(serverLanguage) && serverLanguage != Loc.Language)
                Loc.SetLanguage(serverLanguage, byPlayer: false);
        }

        private void OnLanguageChanged()
        {
            if (_applyingServerSettings) return;

            UpdateSettingsAsync(new Dictionary<string, object> { ["language"] = Loc.Language }).Forget();
        }

        private void OnMusicToggled(bool on)
        {
            if (_applyingServerSettings) return;

            UpdateSettingsAsync(new Dictionary<string, object> { ["musicEnabled"] = on }).Forget();
        }

        // ── Social Login ──────────────────────────────────────────────────────

        private readonly Dictionary<SocialProvider, ISocialAuthProvider> _socialProviders =
            new Dictionary<SocialProvider, ISocialAuthProvider>
            {
                { SocialProvider.Google,   new GoogleAuthProvider() },
                { SocialProvider.Facebook, new FacebookAuthProvider() },
                { SocialProvider.Apple,    new AppleAuthProvider() }
            };

        /// <summary>
        /// Sign in with Google / Facebook / Apple: the provider's SDK gives a token,
        /// the server verifies it and returns { player, tokens } like email login.
        ///
        /// POST /api/auth/social/google   { idToken }      A010 = token not verified
        /// POST /api/auth/social/facebook { accessToken }
        ///     (iOS Limited Login sends { authenticationToken } — server doesn't take it yet)
        /// POST /api/auth/social/apple    { identityToken, nonce, authorizationCode?,
        ///                                  user?, email?, givenName?, familyName? }
        ///     (email/name only on the first Apple sign-in; contract to confirm with backend)
        ///
        /// ErrorCode "CANCELLED" → player closed the provider's UI; show nothing.
        /// </summary>
        public async UniTask<LoginResult> SocialLoginAsync(SocialProvider provider)
        {
            ISocialAuthProvider sdk = _socialProviders[provider];

            SocialTokenResult token = await sdk.SignInAsync();

            if (token.Cancelled)
                return new LoginResult { Success = false, ErrorCode = "CANCELLED" };

            if (!token.Success)
            {
                Debug.LogWarning($"[AuthManager] {provider} sign-in failed: {token.Error}");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = "SOCIAL",
                    ErrorMessage = token.Error
                };
            }

            try
            {
                string path = provider switch
                {
                    SocialProvider.Google => "/api/auth/social/google",
                    SocialProvider.Facebook => "/api/auth/social/facebook",
                    _ => "/api/auth/social/apple"
                };

                // The provider names the field, e.g. { "accessToken": "…" } —
                // Facebook on iOS may send { "authenticationToken": "…" } instead.
                var request = new Dictionary<string, object> { [token.Field] = token.Token };

                if (token.Extras != null)
                    foreach (var extra in token.Extras)
                        request[extra.Key] = extra.Value;

                LoginResponse data = await ApiClient.Instance.Post<LoginResponse>(path, request);

                // Social sign-ins stay signed in — there's no Remember Me for them.
                StartSession(data, rememberMe: true);

                // Self-exclusion re-verifies through the same provider.
                if (Session != null)
                    Session.AuthProvider = ProviderName(provider);

                Debug.Log($"[AuthManager] {provider} login success. User: {data.Player.Username}");

                return new LoginResult { Success = true };
            }
            catch (ApiException e)
            {
                // Our server rejected the token — drop the provider's account
                // so the next try shows the account picker again.
                sdk.SignOut();
                Debug.LogError($"[AuthManager] {provider} login failed: {e.Code} — {e.Message}");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (Exception e)
            {
                sdk.SignOut();
                Debug.LogError($"[AuthManager] {provider} login unexpected error: {e.Message}");
                return new LoginResult
                {
                    Success = false,
                    ErrorCode = "N001",
                    ErrorMessage = Loc.Get("network_error")
                };
            }
        }

        // ── Silent Token Refresh ──────────────────────────────────────────────

        /// <summary>
        /// POST /api/auth/refresh
        ///
        /// Request:  { refreshToken }
        /// Response: { status: "ok", data: { accessToken, refreshToken } }
        ///
        /// Called by ApiClient's 401 interceptor — never by views directly.
        /// SemaphoreSlim guarantees only one refresh runs at a time.
        /// On failure, LogoutAsync(callServer: false) is called automatically.
        ///
        /// Error codes from this endpoint:
        ///   A001 — token invalid or malformed
        ///   A002 — refresh token expired
        /// Both mean the session is unrecoverable — force logout in both cases.
        /// </summary>
        public async UniTask<bool> RefreshSessionAsync()
        {
            // Snapshot access token before waiting — if it changes while we wait,
            // another caller already refreshed and we can skip.
            string tokenBeforeWait = ApiClient.Instance.AccessToken;

            bool gotLock = await _refreshLock.WaitAsync(TimeSpan.FromSeconds(10));
            if (!gotLock)
            {
                Debug.LogWarning("[AuthManager] Refresh lock timed out.");
                return false;
            }

            // If another caller refreshed while we were waiting, the token changed.
            // Reuse their result — don't burn the freshly-issued refresh token again.
            string tokenAfterWait = ApiClient.Instance.AccessToken;
            if (!string.IsNullOrEmpty(tokenAfterWait) && tokenAfterWait != tokenBeforeWait)
            {
                _refreshLock.Release();
                Debug.Log("[AuthManager] Token already refreshed by concurrent caller — reusing.");
                return true;
            }

            try
            {
                string storedRefreshToken = TokenStore.LoadRefreshToken();
                if (string.IsNullOrEmpty(storedRefreshToken))
                {
                    Debug.LogWarning("[AuthManager] No refresh token in storage.");
                    return false;
                }

                var request = new RefreshTokenRequest
                {
                    RefreshToken = storedRefreshToken
                };

                // Refresh response is flat on data — not nested under player/tokens
                RefreshTokenResponse data =
                    await ApiClient.Instance.Post<RefreshTokenResponse>(
                        "/api/auth/refresh", request);

                bool rememberMe = TokenStore.HasRememberMe();
                TokenStore.SaveTokens(data.AccessToken, data.RefreshToken, rememberMe);
                ApiClient.Instance.SetTokens(data.AccessToken, data.RefreshToken);

                // Only auto-connect when the socket is idle. If it is already
                // Reconnecting/Connecting (mid-game reconnect drives the refresh),
                // don't spawn a second socket — that path re-reads the fresh token
                // from ApiClient on its next attempt.
                if (SocketManager.Instance != null &&
                    SocketManager.Instance.State == SocketConnectionState.Disconnected)
                    SocketManager.Instance.Connect(data.AccessToken);
                Debug.Log("[AuthManager] Token refreshed successfully.");
                return true;
            }
            catch (AuthException e)
            {
                // The server explicitly rejected the refresh token — it really is
                // dead, so a full logout is correct.
                Debug.LogError($"[AuthManager] Refresh token rejected ({e.Code}): {e.Message}");
                HandleSessionRevoked(null);
                return false;
            }
            catch (Exception e)
            {
                // Anything else — offline, DNS failure, timeout, 5xx — says nothing
                // about the token's validity. Logging out here wipes stored tokens
                // and boots the player to Login the moment their connection blips,
                // mid-hand. Keep the session; the caller retries.
                Debug.LogWarning($"[AuthManager] Token refresh unreachable — keeping session: {e.Message}");
                return false;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        // ── Logout ────────────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/auth/logout
        ///
        /// Request:  { refreshToken }
        /// Response: { status: "ok", data: { message: "Logged out successfully" } }
        ///
        /// Full logout sequence:
        ///   1. POST /api/auth/logout — blacklists token server-side (best effort)
        ///   2. TokenStore.ClearAll() — wipes all encrypted tokens from PlayerPrefs
        ///   3. ApiClient.ClearTokens() — clears in-memory tokens
        ///   4. ResponseCache.Clear() — clears cached response data
        ///   5. Session reset
        ///   6. Navigate to LoginScene
        ///
        /// Pass callServer: false when triggered by a failed refresh — the token
        /// is already invalid server-side so the network call is pointless.
        /// </summary>
        public async UniTask LogoutAsync(bool callServer = true)
        {
            Debug.Log("[AuthManager] Logging out...");

            if (callServer)
            {
                try
                {
                    string refreshToken = TokenStore.LoadRefreshToken();
                    var request = new LogoutRequest { RefreshToken = refreshToken };
                    await ApiClient.Instance.Post<object>("/api/auth/logout", request);
                }
                catch (Exception e)
                {
                    // Server call failing must never block local cleanup
                    Debug.LogWarning($"[AuthManager] Server logout failed (continuing): {e.Message}");
                }
            }

            ClearLocalSession();
            GameSceneManager.Instance.LoadScene("Scene_Login");
        }

        private void ClearLocalSession()
        {
            TokenStore.ClearAll();
            ApiClient.Instance.ClearTokens();

            // Forget Google / Facebook accounts too, so the next social login
            // can pick a different one.
            foreach (var sdk in _socialProviders.Values)
                sdk.SignOut();

            if (ResponseCache.Instance != null)
                ResponseCache.Instance.InvalidateAll();

            Session = new UserSession();
            Settings = null;
            _lastClubs = null;
            _lastClubsPlayerId = null;

            SocketManager.Instance.Disconnect();
            Debug.Log("[AuthManager] Logout complete.");
        }

        // ── Session Revoked (CP-337) ──────────────────────────────────────────

        /// <summary>Why the player was logged out, for the Login screen to show once.</summary>
        public string PendingLoginMessage { get; private set; }

        public string TakePendingLoginMessage()
        {
            string message = PendingLoginMessage;
            PendingLoginMessage = null;
            return message;
        }

        /// <summary>
        /// The server ended this session: another device logged in, the password was
        /// reset, or the refresh token was rejected. Retrying never helps, so log out
        /// without calling the server and tell the player why on the Login screen.
        /// Socket event, REST 401 and socket refusal can all arrive for one revoke.
        /// </summary>
        public void HandleSessionRevoked(string reason)
        {
            // Already logged out — the rest of a burst for the same revoke.
            if (string.IsNullOrEmpty(ApiClient.Instance.AccessToken))
                return;

            Debug.LogWarning($"[AuthManager] Session revoked by server (reason: {reason ?? "unknown"}).");

            PendingLoginMessage = reason switch
            {
                "superseded" => Loc.Get("msg.logged_in_elsewhere"),
                "password_changed" => Loc.Get("msg.password_changed_logout"),
                _ => Loc.Get("msg.session_ended")
            };

            // The saved password is the old one now.
            if (reason == "password_changed")
                TokenStore.SaveRememberedPassword(null);

            ClearLocalSession();

            // Splash routes to Login by itself when its own call fails; loading it here
            // as well would load it twice.
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            bool beforeLogin = scene.Contains("Splash") || scene.Contains("Bootstrap") ||
                               scene.Contains("Login") || scene.Contains("Register");

            if (!beforeLogin)
                GameSceneManager.Instance.LoadScene("Scene_Login");
        }

        // ── Guest Session ─────────────────────────────────────────────────────

        /// <summary>
        /// POST /api/auth/guest
        ///
        /// Response: { status: "success", data: {
        ///     player: { id, username, avatar, walletChips, isGuest: true },
        ///     tokens: { accessToken, expiresIn: 7200 },   ← no refreshToken
        ///     guestId, guestChips, temporary: true
        /// }}
        ///
        /// Guest sessions cannot be refreshed — expiry is final.
        /// Expiry is calculated from server-provided expiresIn seconds.
        /// Restricted features: Leaderboard, HandHistory, ProfileEdit.
        /// </summary>
        public async UniTask<AuthResult> LoginAsGuestAsync()
        {
            try
            {
                GuestResponseData data =
                    await ApiClient.Instance.Post<GuestResponseData>(
                        "/api/auth/guest", null);

                // Calculate expiry from server-provided seconds rather than hardcoding
                DateTime expiresAt = DateTime.UtcNow.AddSeconds(data.Tokens.ExpiresIn);

                TokenStore.SaveGuestToken(data.Tokens.AccessToken, expiresAt);
                TokenStore.SaveGuestProfile(data.Player.Id, data.Player.Username, data.Player.WalletChips);
                ApiClient.Instance.SetTokens(data.Tokens.AccessToken, null);

                Session = UserSession.FromGuest(data.Player, expiresAt);

                SocketManager.Instance.Connect(data.Tokens.AccessToken);
                LoadSettingsAsync().Forget();

                Debug.Log($"[AuthManager] Guest session created. " +
                          $"User: {data.Player.Username}, Expires: {expiresAt:u}");

                return AuthResult.Ok();
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Guest login failed: {e.Message}");
                return AuthResult.Fail("N001", "Could not create guest session. Please try again.");
            }
        }

        // ── Guest helpers ─────────────────────────────────────────────────────

        /// <summary>
        /// Returns true if the current guest session has expired.
        /// Call this on app resume or before navigating to any restricted feature.
        /// </summary>
        public bool IsGuestSessionExpired()
        {
            if (!Session.IsGuest) return false;
            return TokenStore.GuestTimeRemaining() == TimeSpan.Zero;
        }

        /// <summary>
        /// Returns time remaining on the guest session.
        /// Used by the UI to display a countdown timer.
        /// </summary>
        public TimeSpan GuestTimeRemaining() => TokenStore.GuestTimeRemaining();

        /// <summary>
        /// Returns true if the feature is blocked for guest users.
        /// Views call this before rendering a screen — if true, show the
        /// upgrade prompt instead of the actual feature content.
        /// </summary>
        public bool IsFeatureRestrictedForGuest(GuestRestrictedFeature feature)
        {
            if (!Session.IsGuest) return false;
            return feature switch
            {
                GuestRestrictedFeature.Leaderboard => true,
                GuestRestrictedFeature.HandHistory => true,
                GuestRestrictedFeature.ProfileEdit => true,
                GuestRestrictedFeature.CreateTable => true,
                GuestRestrictedFeature.Transaction => true,
                GuestRestrictedFeature.CreateClub => true,
                GuestRestrictedFeature.SearchClub => true,
                GuestRestrictedFeature.AccountSettings => true,
                _ => false
            };
        }

        // ── Profile ─────────────────────────────────────────────────────
        public async UniTask<PlayerFullProfileData> GetPlayerProfileAsync()
        {
            try
            {
                PlayerFullProfileData profile =
                    await ApiClient.Instance.Get<PlayerFullProfileData>(
                        "/api/player/profile/full"
                    );

                if (profile == null)
                {
                    Debug.LogError("❌ Profile Data Null");
                    return null;
                }

                if (Session != null)
                {
                    Session.HasFullProfile = true;
                    Session.PlayerCode = profile.PlayerCode;

                    // Only overwrite with a value: a server that doesn't send the
                    // field yet must not wipe what the social login recorded.
                    if (!string.IsNullOrEmpty(profile.AuthProvider))
                        Session.AuthProvider = profile.AuthProvider.ToLowerInvariant();

                    if (!string.IsNullOrEmpty(profile.Nickname))
                        Session.Nickname = profile.Nickname;

                    // Non-nullable in the model: a missing field arrives as MinValue.
                    if (profile.RegisteredAt > DateTime.MinValue)
                        Session.RegisteredAt = profile.RegisteredAt;

                    OnProfileChanged?.Invoke();
                }

                Debug.Log("✅ Profile Loaded: " + profile.Username);
                return profile;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Full Profile Failed: " + e.Message);
                return null;
            }
        }

        // Nickname (display name, spaces allowed): PUT /api/player/profile {nickname}.
        // Not /profile/update like the avatar — only this endpoint applies the
        // nickname change cost. Username and avatar are untouched.
        public async UniTask<UpdateProfileData> UpdateNicknameAsync(string nickname)
        {
            try
            {
                UpdateProfileData data =
                    await ApiClient.Instance.Put<UpdateProfileData>(
                        "/api/player/profile",
                        new { nickname = nickname }
                    );

                if (data != null)
                {
                    Session.Nickname = data.Nickname;
                    OnProfileChanged?.Invoke();
                }

                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Update Nickname Failed: " + e.Message);
                throw;
            }
        }

        // Avatar only. Username is the login handle and isn't editable from the
        // profile, so it isn't sent; nickname is sent separately (above).
        public async UniTask<UpdateProfileData> UpdateAvatarAsync(string avatar)
        {
            try
            {
                UpdateProfileData data =
                    await ApiClient.Instance.Put<UpdateProfileData>(
                        "/api/player/profile/update",
                        new { avatar = avatar }
                    );

                if (data == null)
                    return null;

                Session.Avatar = data.Avatar;
                OnProfileChanged?.Invoke();

                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Update Profile Failed: " + e.Message);
                throw;
            }
        }

        // ── Captcha ───────────────────────────────────────────────────────────

        /// <summary>
        /// GET /api/auth/captcha — a fresh captcha each call (never cached:
        /// the server treats each one as single-use). Null on failure.
        /// </summary>
        public async UniTask<CaptchaResponse> GetCaptchaAsync()
        {
            try
            {
                var res = await ApiClient.Instance.Get<CaptchaResponse>("/api/auth/captcha");

                if (!string.IsNullOrEmpty(res?.DevCode))
                    Debug.Log($"[AuthManager] Captcha devCode: {res.DevCode}");

                return res;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] Captcha Error: " + e.Message);
                return null;
            }
        }

        // ── Forgot Password ───────────────────────────────────────────────────
        // request (email + captcha) → code emailed → verify (code) → resetToken
        // → reset (resetToken + new password) → player logs in again.

        /// <summary>
        /// POST /api/auth/forgot-password/request
        /// Same success whether or not the email is registered.
        /// V009 → wrong / expired / missing captcha.
        /// </summary>
        public async UniTask<PasswordResetRequestResult> RequestPasswordResetAsync(
            string email, string captchaId, string captchaCode)
        {
            try
            {
                var res = await ApiClient.Instance.Post<ForgotPasswordRequestResponse>(
                    "/api/auth/forgot-password/request",
                    new ForgotPasswordRequest
                    {
                        Email = email,
                        CaptchaId = captchaId,
                        CaptchaCode = captchaCode
                    });

                if (!string.IsNullOrEmpty(res?.DevCode))
                    Debug.Log($"[AuthManager] Reset code devCode: {res.DevCode}");

                return new PasswordResetRequestResult { Success = true, DevCode = res?.DevCode };
            }
            catch (ApiException e)
            {
                Debug.LogWarning($"[AuthManager] Reset request failed: {e.Code} — {e.Message}");
                return new PasswordResetRequestResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Reset request unexpected error: {e.Message}");
                return new PasswordResetRequestResult
                {
                    Success = false,
                    ErrorCode = "N001",
                    ErrorMessage = Loc.Get("network_error")
                };
            }
        }

        /// <summary>
        /// POST /api/auth/forgot-password/verify
        /// V010 → incorrect or expired code.
        /// </summary>
        public async UniTask<PasswordResetCodeResult> VerifyPasswordResetCodeAsync(
            string email, string code)
        {
            try
            {
                var res = await ApiClient.Instance.Post<ForgotPasswordVerifyResponse>(
                    "/api/auth/forgot-password/verify",
                    new ForgotPasswordVerifyRequest { Email = email, Code = code });

                return new PasswordResetCodeResult { Success = true, ResetToken = res?.ResetToken };
            }
            catch (ApiException e)
            {
                Debug.LogWarning($"[AuthManager] Reset code verify failed: {e.Code} — {e.Message}");
                return new PasswordResetCodeResult
                {
                    Success = false,
                    ErrorCode = e.Code,
                    ErrorMessage = e.Message
                };
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Reset code verify unexpected error: {e.Message}");
                return new PasswordResetCodeResult
                {
                    Success = false,
                    ErrorCode = "N001",
                    ErrorMessage = Loc.Get("network_error")
                };
            }
        }

        /// <summary>
        /// POST /api/auth/forgot-password/reset
        /// A009 → reset token invalid or expired (start over with a new code).
        /// V001 → new password too weak.
        /// </summary>
        public async UniTask<AuthResult> ResetPasswordAsync(string resetToken, string newPassword)
        {
            try
            {
                await ApiClient.Instance.Post<object>(
                    "/api/auth/forgot-password/reset",
                    new ResetPasswordRequest { ResetToken = resetToken, NewPassword = newPassword });

                // The saved password no longer works.
                TokenStore.SaveRememberedPassword(null);

                return AuthResult.Ok();
            }
            catch (ApiException e)
            {
                Debug.LogWarning($"[AuthManager] Password reset failed: {e.Code} — {e.Message}");
                return AuthResult.Fail(e.Code, e.Message);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] Password reset unexpected error: {e.Message}");
                return AuthResult.Fail("N001", Loc.Get("network_error"));
            }
        }

        // ── Account Settings ──────────────────────────────────────────────────
        // Bind email, change password, self-exclusion (side menu → Account setting).

        // One route for both steps: { email } sends the code, { email, otp } binds.
        private const string BIND_EMAIL_ENDPOINT = "/api/auth/bind-email";

        /// <summary>Emails a one-time code to <paramref name="email"/>.</summary>
        public async UniTask<BindEmailCodeResult> RequestBindEmailCodeAsync(string email)
        {
            BindEmailCodeResponse response = null;

            AuthResult sent = await ForResultAsync(async () =>
                response = await ApiClient.Instance.Post<BindEmailCodeResponse>(BIND_EMAIL_ENDPOINT,
                    new BindEmailRequest { Email = email }), "Bind email code");

            return new BindEmailCodeResult
            {
                Success = sent.Success,
                ErrorCode = sent.ErrorCode,
                ErrorMessage = sent.ErrorMessage,
                ExpiresInMinutes = ParseMinutes(response?.ExpiresIn)
            };
        }

        // "15 minutes" → 15, "1 hour" → 60; anything else → null. The server's text is
        // English, so only the number is used and the sentence is built from Loc.
        private static int? ParseMinutes(string duration)
        {
            if (string.IsNullOrEmpty(duration))
                return null;

            var match = System.Text.RegularExpressions.Regex.Match(
                duration, @"(\d+)\s*(min|hour|hr)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int amount) || amount <= 0)
                return null;

            return match.Groups[2].Value.ToLowerInvariant() == "min" ? amount : amount * 60;
        }

        /// <summary>Binds the email once the emailed code checks out.</summary>
        public async UniTask<AuthResult> ConfirmBindEmailAsync(string email, string code)
        {
            AuthResult result = await ForResultAsync(() => ApiClient.Instance.Post<object>(BIND_EMAIL_ENDPOINT,
                new BindEmailRequest { Email = email, Otp = code }), "Bind email");

            if (result.Success)
                Session.Email = email;

            return result;
        }

        /// <summary>
        /// PUT /api/player/password { currentPassword, newPassword } — success has no
        /// data. The server ends every session on a change, so after a success the
        /// popup says so, then logs out through HandleSessionRevoked("password_changed"):
        /// Login opens with the password field empty.
        /// </summary>
        public async UniTask<AuthResult> ChangePasswordAsync(string currentPassword, string newPassword)
        {
            AuthResult result = await ForResultAsync(() => ApiClient.Instance.Put<object>(
                "/api/player/password",
                new ChangePasswordRequest { CurrentPassword = currentPassword, NewPassword = newPassword }),
                "Change password");

            return result;
        }

        // ── Self-exclusion (two steps) ───────────────────────────────────────
        // 1. POST /api/auth/self-exclusion/verify — re-prove identity → verificationToken
        // 2. POST /api/auth/self-exclusion { confirmed, verificationToken }
        // Both fail with V011 while the player is still in any club.

        private static string ProviderName(SocialProvider provider) => provider switch
        {
            SocialProvider.Google   => "google",
            SocialProvider.Facebook => "facebook",
            _                       => "apple"
        };

        /// <summary>The social provider this account signs in with, or null for a
        /// username + password account (re-verifies with the password).</summary>
        public SocialProvider? AccountSocialProvider => Session?.AuthProvider switch
        {
            "google"   => SocialProvider.Google,
            "facebook" => SocialProvider.Facebook,
            "apple"    => SocialProvider.Apple,
            _          => (SocialProvider?)null
        };

        /// <summary>Step 1 for a username account: { password }.</summary>
        public UniTask<SelfExclusionVerifyResult> VerifySelfExclusionWithPasswordAsync(string password) =>
            VerifySelfExclusionAsync(new SelfExclusionVerifyRequest { Password = password });

        /// <summary>
        /// Step 1 for a social account: run the provider's native sign-in again and
        /// send its token { provider, token }. ErrorCode "CANCELLED" = the player
        /// closed the provider's sign-in; show nothing.
        /// </summary>
        public async UniTask<SelfExclusionVerifyResult> VerifySelfExclusionWithProviderAsync(
            SocialProvider provider)
        {
            SocialTokenResult signIn = await _socialProviders[provider].SignInAsync();

            if (signIn.Cancelled)
                return SelfExclusionVerifyResult.Fail("CANCELLED", null);

            if (!signIn.Success)
            {
                Debug.LogWarning($"[AuthManager] Self-exclusion {provider} sign-in failed: {signIn.Error}");
                // Same meaning as the server's A010: the provider sign-in didn't work.
                return SelfExclusionVerifyResult.Fail("A010", signIn.Error);
            }

            return await VerifySelfExclusionAsync(new SelfExclusionVerifyRequest
            {
                Provider = ProviderName(provider),
                Token    = signIn.Token
            });
        }

        private async UniTask<SelfExclusionVerifyResult> VerifySelfExclusionAsync(
            SelfExclusionVerifyRequest request)
        {
            SelfExclusionVerifyResponse response = null;

            AuthResult result = await ForResultAsync(async () =>
                response = await ApiClient.Instance.Post<SelfExclusionVerifyResponse>(
                    "/api/auth/self-exclusion/verify", request), "Self-exclusion verify");

            if (!result.Success)
                return SelfExclusionVerifyResult.Fail(result.ErrorCode, result.ErrorMessage);

            if (string.IsNullOrEmpty(response?.VerificationToken))
                return SelfExclusionVerifyResult.Fail("N001", Loc.Get("something_went_wrong"));

            return SelfExclusionVerifyResult.Ok(response.VerificationToken);
        }

        /// <summary>
        /// Step 2: POST /api/auth/self-exclusion { confirmed: true, verificationToken }
        /// — deletes the account for good; chips and diamonds are forfeited. After a
        /// success the popup says so, then calls <see cref="CompleteSelfExclusion"/>.
        /// </summary>
        public UniTask<AuthResult> SelfExcludeAsync(string verificationToken) =>
            ForResultAsync(() => ApiClient.Instance.Post<SelfExclusionResponse>(
                "/api/auth/self-exclusion",
                new SelfExclusionRequest { Confirmed = true, VerificationToken = verificationToken }),
                "Self-exclusion");

        /// <summary>
        /// True if the player is in any club — self-exclusion is refused (V011)
        /// until they leave or disband every one. False when the list can't be
        /// loaded: the server still enforces it.
        /// </summary>
        public async UniTask<bool> IsInAnyClubAsync()
        {
            List<ClubListData> clubs = await GetClubsAsync();
            return clubs != null && clubs.Count > 0;
        }

        /// <summary>
        /// The account is gone: wipe everything saved on this device — device
        /// settings too — and land on Login.
        /// </summary>
        public void CompleteSelfExclusion()
        {
            // Nothing to log out of on the server, and the remembered login would
            // only fail.
            TokenStore.SaveRememberedLogin(null);
            TokenStore.SaveRememberedPassword(null);

            // A failed call in the meantime may already have logged out.
            bool loggedIn = !string.IsNullOrEmpty(ApiClient.Instance.AccessToken);
            if (loggedIn)
                ClearLocalSession();

            // Full wipe, not just the account's keys: sound, music and theme go too
            // (values already loaded this run stay until the app restarts), and the
            // language goes back to English.
            PlayerPrefs.DeleteAll();
            PlayerPrefs.Save();
            Loc.ResetToDefault();
            PendingLoginMessage = null;

            if (loggedIn)
                GameSceneManager.Instance.LoadScene("Scene_Login");
        }

        private static async UniTask<AuthResult> ForResultAsync<T>(Func<UniTask<T>> request, string label)
        {
            try
            {
                await request();
                return AuthResult.Ok();
            }
            catch (ApiException e)
            {
                Debug.LogWarning($"[AuthManager] {label} failed: {e.Code} — {e.Message}");
                return AuthResult.Fail(e.Code, e.Message);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AuthManager] {label} unexpected error: {e.Message}");
                return AuthResult.Fail("N001", Loc.Get("network_error"));
            }
        }

        // ── Get All Avtar ─────────────────────────────────────────────────────
        public async UniTask<List<AvatarData>> GetAvatarsAsync()
        {
            try
            {
                var res = await ApiClient.Instance.Get<AvatarListResponse>("/api/player/avatars");
                return res.Avatars;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] Avatar Error: " + e.Message);
                return new List<AvatarData>();
            }
        }

        // ── HUD Chips Data ─────────────────────────────────────────────────────

        public async UniTask<ChipsData> GetChipsAsync()
        {
            if (Session.IsGuest)
            {
                return new ChipsData
                {
                    WalletChips = Session.WalletChips,
                    LockedInTables = 0,
                    AvailableChips = Session.WalletChips
                };
            }

            try
            {
                var data = await ApiClient.Instance
                    .Get<ChipsData>("/api/player/chips");

                if (data == null)
                {
                    Debug.LogError("[AuthManager] Chips NULL");
                    return null;
                }

                Debug.Log("[AuthManager] Chips Loaded: " + data.WalletChips);

                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] Chips Error: " + e.Message);
                throw;
            }
        }



        // ── Buy In Data ─────────────────────────────────────────────────────

        /// <summary>
        /// Buy chips onto a table stack. <paramref name="clubId"/> switches the
        /// funding source: with it the server debits the player's club chips and
        /// answers with "source": "club" plus the new club balance; without it the
        /// global wallet pays.
        /// </summary>
        public async UniTask<BuyInResponse> BuyInAsync(string tableId, int amount,
                                                       string clubId = null)
        {
            try
            {
                object body = string.IsNullOrEmpty(clubId)
                    ? (object)new
                    {
                        tableId = tableId,
                        amount = amount
                    }
                    : new
                    {
                        tableId = tableId,
                        amount = amount,
                        clubId = clubId
                    };

                var result = await ApiClient.Instance
                    .Post<BuyInResponse>("/api/economy/buyin", body);

                // Keep the club balance the popups show in step with what was just
                // spent, without a second round trip.
                // Not on an already-seated answer: nothing was spent, and it may
                // carry no clubChips at all (would read as a 0 balance).
                if (result != null && !result.AlreadySeated && result.Data.Source == "club")
                    ClubWallet.Set(clubId, result.Data.ClubChips);



                Debug.Log("[AuthManager] BuyIn Success: " + amount);

                return result;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] BuyIn Error: " + e.Message);
                throw;
            }
        }

        /// <summary>
        /// Move chips from the table stack back to the wallet without leaving the
        /// seat (club tables). Mirror of buy-in, so it returns the same shape:
        /// the new table stack and wallet balance.
        /// </summary>
        public async UniTask<BuyInResponse> WithdrawChipsAsync(string tableId, int amount)
        {
            try
            {
                var body = new
                {
                    tableId = tableId,
                    amount = amount
                };

                var result = await ApiClient.Instance
                    .Post<BuyInResponse>("/api/economy/withdraw", body);

                Debug.Log("[AuthManager] Withdraw Success: " + amount);

                return result;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] Withdraw Error: " + e.Message);
                throw;
            }
        }



        // ── ClaimDailyBonus ─────────────────────────────────────────────────────
        public async UniTask<DailyBonusResult> ClaimDailyBonusAsync()
        {
            DailyBonusResult result = new DailyBonusResult();

            try
            {
                var data = await ApiClient.Instance.Post<DailyBonusData>(
                    "/api/economy/daily-bonus", null
                );

                if (data == null)
                {
                    Debug.LogError("❌ Data NULL");
                    result.Success = false;
                    return result;
                }

                Debug.Log("✅ BONUS RECEIVED: " + data.BonusAmount);

                result.Success = true;
                result.ChipsGranted = data.BonusAmount;
                result.NewBalance = data.NewBalance;

                if (!string.IsNullOrEmpty(data.NextBonusAt))
                {
                    result.NextBonusTime = DateTime.Parse(
                        data.NextBonusAt,
                        null,
                        DateTimeStyles.RoundtripKind
                    );
                }

                // Update session so AutoShowDailyBonusAsync won't re-show popup this session
                if (Session != null)
                    Session.LastDailyBonus = DateTime.UtcNow;

                return result;
            }
            catch (ApiException ex)
            {
                Debug.LogError("❌ API ERROR: " + ex.Message);

                result.Success = false;
                result.ErrorCode = ex.Code;
                result.ErrorMessage = ex.Message;

                // ✅ 409 E001 handle
                if (ex.Code == "E001" && ex.Extra != null)
                {
                    if (ex.Extra.ContainsKey("nextBonusAvailableAt"))
                    {
                        string next = ex.Extra["nextBonusAvailableAt"].ToString();

                        result.NextBonusTime = DateTime.Parse(
                            next,
                            null,
                            DateTimeStyles.RoundtripKind
                        );
                    }
                }

                return result;
            }
        }


        // ── Lobby Table ─────────────────────────────────────────────────────
        public async UniTask<List<TableData>> GetTablesAsync(string variant)
        {
            string endpoint = "/api/lobby/tables?limit=50&status=all";

            if (!string.IsNullOrEmpty(variant) && variant != "all")
                endpoint += $"&variant={variant}";

            Debug.Log("🌐 API CALL: " + endpoint);

            try
            {
                var data = await ApiClient.Instance.Get<TablesData>(endpoint);

                if (data == null)
                {
                    Debug.LogError("❌ TablesData NULL");
                    return new List<TableData>();
                }

                if (data.Items == null)
                {
                    Debug.LogError("❌ Items NULL");
                    return new List<TableData>();
                }

                // Persistent tables only, highest seat count first.
                var tables = data.Items
                    .Where(t => t.IsPersistent)
                    .OrderByDescending(t => t.CurrentPlayers)
                    .ToList();

                Debug.Log($"✅ Tables Count: {data.Items.Count} (persistent: {tables.Count})");

                return tables;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ GetTables Error: " + e.Message);
                return new List<TableData>();
            }
        }

        // Single table detail (incl. maxPlayers): GET /api/lobby/tables/{id}
        public async UniTask<TableData> GetTableDetailAsync(string tableId)
        {
            string endpoint = $"/api/lobby/tables/{tableId}";

            try
            {
                return await ApiClient.Instance.Get<TableData>(endpoint);
            }
            catch (Exception e)
            {
                Debug.LogError($"❌ GetTableDetail Error ({tableId}): " + e.Message);
                return null;
            }
        }

        // Per-table live hand status: GET /api/lobby/tables/{id}/active
        public async UniTask<TableActiveData> GetTableActiveAsync(string tableId)
        {
            string endpoint = $"/api/lobby/tables/{tableId}/active";

            try
            {
                return await ApiClient.Instance.Get<TableActiveData>(endpoint);
            }
            catch (Exception e)
            {
                Debug.LogError($"❌ GetTableActive Error ({tableId}): " + e.Message);
                return null;
            }
        }

        // Spectate a table: POST /api/lobby/tables/{id}/spectate
        // Throws (e.g. GameException G006) on failure so the caller can surface it.
        public async UniTask<SpectateData> SpectateTableAsync(string tableId)
        {
            string endpoint = $"/api/lobby/tables/{tableId}/spectate";
            return await ApiClient.Instance.Post<SpectateData>(endpoint, new { });
        }

        // Join the waiting list for a table: POST /api/lobby/tables/{id}/waiting-list
        // Used in the Watch & Wait flow so the server notifies via table:seat_available.
        public async UniTask JoinWaitingListAsync(string tableId)
        {
            string endpoint = $"/api/lobby/tables/{tableId}/waiting-list";
            await ApiClient.Instance.Post<object>(endpoint, new { });
        }

        // Stand up / leave a table: POST /api/lobby/tables/{id}/leave — chips returned.
        /// <summary>chipsReturned &gt; 0 when the leave also cancelled a pending
        /// Auth-Buyin request and refunded it.</summary>
        public async UniTask<LeaveTableResponse> LeaveTableAsync(string tableId)
        {
            string endpoint = $"/api/lobby/tables/{tableId}/leave";
            return await ApiClient.Instance.Post<LeaveTableResponse>(endpoint, new { });
        }

        /// <summary>
        /// GET /api/player/active-seat — the seat we still hold, if any (after
        /// Back, an app restart, or another device). Null when there's none.
        /// </summary>
        public async UniTask<ActiveSeat> GetActiveSeatAsync()
        {
            ActiveSeat seat = await ApiClient.Instance.Get<ActiveSeat>("/api/player/active-seat");
            return seat != null && !string.IsNullOrEmpty(seat.TableId) ? seat : null;
        }

        // ── Create Table ─────────────────────────────────────────────────────
        public async UniTask<CreateTableResponse> CreateTableAsync(CreateTableRequest request)
        {
            string endpoint = "/api/lobby/tables";

            Debug.Log("📤 CREATE TABLE REQUEST:");
            Debug.Log(JsonConvert.SerializeObject(request, Formatting.Indented));

            try
            {
                var result = await ApiClient.Instance.Post<CreateTableResponse>(endpoint, request);

                Debug.Log("✅ TABLE CREATED: " + result.TableId);
                return result;
            }
            catch (ValidationException e)
            {
                Debug.LogError($"❌ Validation Error: {e.Code} - {e.Message}");
                throw;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ CreateTable Failed: " + e.Message);
                throw;
            }
        }



        public async UniTask<LinkClubTableResponse> LinkClubTableAsync(string tableId, string clubId, string clubTableId)
        {
            var body = new { clubId, clubTableId };
            var result = await ApiClient.Instance.Post<LinkClubTableResponse>(
                $"/api/lobby/tables/{tableId}/link-club-table",
                body
            );
            Debug.Log($"✅ Club table link: tableId={tableId} clubTableId={clubTableId} " +
                      $"linked={result?.linked} existing={result?.existingTableId}");
            return result;
        }

        /// <summary>
        /// Drop the link between a club table row and the engine table it points at,
        /// so the row goes back to being an unstarted template. Same endpoint as the
        /// link, with clear:true. Called when the last player leaves.
        /// </summary>
        public async UniTask UnlinkClubTableAsync(string tableId, string clubId, string clubTableId)
        {
            var body = new { clubId, clubTableId, clear = true };
            await ApiClient.Instance.Post<object>(
                $"/api/lobby/tables/{tableId}/link-club-table",
                body
            );
            Debug.Log($"✅ Club table unlinked: tableId={tableId} clubTableId={clubTableId}");
        }

        // ── Quick Join ─────────────────────────────────────────────────────

        public async UniTask<TableData> QuickJoinAsync(string variant = null)
        {
            try
            {
                Debug.Log("🚀 Quick Join Started...");

                var request = new QuickJoinRequest
                {
                    Variant = string.IsNullOrEmpty(variant) ? null : variant
                };

                var response = await ApiClient.Instance.Post<QuickJoinResponse>(
                    "/api/lobby/quickjoin",
                    request
                );

                Debug.Log("✅ Quick Join Success");
                Debug.Log("🎯 Table ID: " + response.TableId);

                return response.Table;
            }
            catch (LobbyException ex)
            {
                if (ex.Code == "L001")
                {
                    Debug.LogWarning("⚠️ No Tables Available (L001)");
                    throw;
                }

                Debug.LogError($"❌ Lobby Error: {ex.Message}");
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogError("❌ QuickJoin Failed: " + ex.Message);
                throw;
            }
        }


        // ── Leaderboard ─────────────────────────────────────────────────────

        public async UniTask<GlobalLeaderboardData> GetGlobalLeaderboard(int page, int limit)
        {
            return await ApiClient.Instance
                .Get<GlobalLeaderboardData>($"/api/leaderboard/global?page={page}&limit={limit}");
        }

        public async UniTask<WeeklyLeaderboardData> GetWeeklyLeaderboard(int page, int limit)
        {
            return await ApiClient.Instance
                .Get<WeeklyLeaderboardData>($"/api/leaderboard/weekly?page={page}&limit={limit}");
        }



        // ── Transaction ─────────────────────────────────────────────────────
        public async UniTask<TransactionHistoryData> GetTransactions(int page, int limit, string type = "all")
        {
            string url = $"/api/economy/transactions?page={page}&limit={limit}&type={type}";

            var res = await ApiClient.Instance.Get<ApiResponse<TransactionHistoryData>>(url);

            return res.Data;
        }


        /// <summary>
        /// Take a seat. The body is the buy-in amount and nothing else, club table
        /// or not — the club chips were already spent by POST /api/economy/buyin,
        /// which is where clubId belongs. Sending it here too made the seat call
        /// look like a second, club-funded purchase.
        /// </summary>
        public async UniTask<JoinTableResponse> JoinTableAsync(string tableId, int buyIn)
        {
            try
            {
                object body = new { buyInAmount = buyIn };

                var result = await ApiClient.Instance.Post<JoinTableResponse>(
                    $"/api/lobby/tables/{tableId}/join",
                    body
                );

                Debug.Log($"✅ Joined Table → Seat: {result.seat}");

                return result;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ JoinTable Error: " + e.Message);
                throw;
            }
        }


        /// <summary>Server code: the player already holds an active seat at this table.</summary>
        private const string AlreadySeatedCode = "G016";

        /// <summary>
        /// Buy in, then take a seat — the one path every "open this table" goes
        /// through, because the player may already be sitting there (they left the
        /// screen with Back to Club, or the app was killed).
        ///
        /// 1. POST /api/economy/buyin. alreadySeated: true → nothing debited, go
        ///    straight in with the stack it reports (no join call). Any other
        ///    error throws "Buy-in failed: …".
        /// 2. POST /api/lobby/tables/{id}/join. alreadySeated: true → same, our
        ///    seat and stack come back in the 200. Any other error: POST /leave
        ///    to hand the buy-in back, then rethrow.
        ///
        /// G016 is what servers on older code (prod) still send for the same
        /// case — kept as a fallback, handled exactly like alreadySeated.
        /// Never /leave on an already-seated answer — that unseats the player
        /// and was how rejoining lost the chips on the table.
        /// </summary>
        public async UniTask<SeatResult> BuyInAndJoinAsync(string tableId, int amount,
                                                           string clubId = null)
        {
            var result = new SeatResult();
            bool refunded = false;

            try
            {
                BuyInResponse buyIn = await BuyInAsync(tableId, amount, clubId);
                if (buyIn != null && buyIn.AlreadySeated)
                {
                    Debug.Log($"[AuthManager] BuyIn {tableId}: already seated — rejoining " +
                              $"(stack {buyIn.TableChips}, seat {buyIn.Seat})");
                    result.AlreadySeated = true;
                    result.TableChips = buyIn.TableChips;
                    result.Seat = buyIn.Seat ?? -1;
                    return result;
                }
            }
            catch (ApiException e) when (e.Code == AlreadySeatedCode)
            {
                Debug.Log($"[AuthManager] BuyIn {tableId}: already seated (G016) — rejoining");
                result.AlreadySeated = true;
            }
            catch (ApiException e)
            {
                ApiException failed = WithMessage(e, GameMessages.BuyInFailedReason(e.Message));
                failed.Data[BuyInFailedKey] = true;
                throw failed;
            }

            try
            {
                JoinTableResponse joined = await JoinTableAsync(tableId, amount);
                result.Joined = joined;
                result.AlreadySeated = joined != null && joined.alreadySeated;
                if (result.AlreadySeated)
                {
                    // Seated already; the server refunded anything step 1 took.
                    Debug.Log($"[AuthManager] Join {tableId}: already seated — keeping seat " +
                              $"(stack {joined.tableChips}, seat {joined.seat})");
                    result.TableChips = joined.tableChips;
                    result.Seat = joined.seat;
                    refunded = true;
                }
            }
            catch (ApiException e) when (e.Code == AlreadySeatedCode)
            {
                Debug.Log($"[AuthManager] Join {tableId}: already seated (G016) — buy-in refunded, keeping seat");
                result.Joined = null;
                result.AlreadySeated = true;
                refunded = true;
            }
            catch (Exception)
            {
                // Not seated, but the buy-in went through — give it back. Its own
                // failure must not hide the join error the player needs to see.
                try { await LeaveTableAsync(tableId); }
                catch (Exception leaveError)
                {
                    Debug.LogWarning($"[AuthManager] /leave after failed join {tableId}: {leaveError.Message}");
                }

                // The buy-in was debited and handed back; show the real balance.
                if (!string.IsNullOrEmpty(clubId))
                    ClubWallet.RefreshAsync(clubId).Forget();

                throw;
            }

            // A refunded club buy-in leaves the cached club balance one buy-in short.
            if (refunded && !string.IsNullOrEmpty(clubId))
                ClubWallet.RefreshAsync(clubId).Forget();

            return result;
        }

        private const string BuyInFailedKey = "buyInFailed";

        /// <summary>
        /// True when BuyInAndJoinAsync failed at the buy-in step. Its message
        /// already reads "Buy-in failed: …", so show it as is rather than inside
        /// "Failed to join: …".
        /// </summary>
        public static bool IsBuyInFailure(Exception e) =>
            e != null && e.Data.Contains(BuyInFailedKey);

        // Same error with new text. Keeps the subtype — callers catch GameException
        // etc. and localize by code.
        private static ApiException WithMessage(ApiException e, string message) => e switch
        {
            AuthException       => new AuthException(e.Code, message),
            GameException       => new GameException(e.Code, message, e.LockoutRemainingSeconds),
            ValidationException => new ValidationException(e.Code, message),
            EconomyException    => new EconomyException(e.Code, message),
            LobbyException      => new LobbyException(e.Code, message),
            SystemApiException  => new SystemApiException(e.Code, message),
            NetworkException    => new NetworkException(e.Code, message),
            _ => new ApiException(e.Code, message, e.LockoutRemainingSeconds, e.Extra),
        };

        public async UniTask<JoinTableResponse> JoinByCodeAsync(string shareCode, int buyIn)
        {
            try
            {
                var body = new { shareCode = shareCode, buyIn = buyIn };

                var result = await ApiClient.Instance.Post<JoinTableResponse>(
                    "/api/lobby/tables/join-by-code",
                    body
                );

                Debug.Log($"Joined by code → Table: {result.tableId}, Seat: {result.seat}");

                return result;
            }
            catch (Exception e)
            {
                Debug.LogError("JoinByCode Error: " + e.Message);
                throw;
            }
        }

        public async UniTask StartTableAsync(string tableId, int rounds)
        {
            var body = new
            {
                rounds = rounds
            };

            await ApiClient.Instance.Post<object>(
                $"/api/lobby/tables/{tableId}/start",
                body
            );

            Debug.Log("Game started");
        }




        public async UniTask<ClubData> CreateClubAsync(
            string name, string badge, string description, string logoUrl = null)
        {
            try
            {
                var request = new CreateClubRequest
                {
                    Name = name,
                    Badge = badge,
                    Description = description,
                    LogoUrl = logoUrl
                };

                // The photo is a long base64 string — log its size, not the payload.
                Debug.Log($"📤 CREATE CLUB REQUEST: name={name}, badge={badge}, " +
                          $"photo={(logoUrl == null ? "none" : logoUrl.Length + " chars")}");

                var response = await ApiClient.Instance.Post<CreateClubApiResponse>(
                    "/api/clubs",
                    request
                );

                Debug.Log("✅ CLUB CREATED: " + response.Club.Name);
                Debug.Log("Club Code: " + response.Club.ClubCode);

                return response.Club;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Create Club Failed: " + e.Message);
                throw;
            }
        }


        // Clubs from the last successful /api/clubs, and whose they are. Memory only:
        // the home screen shows them at once while it fetches a fresh list, and screens
        // that only need "in a club?" (self-exclusion) can answer without a request.
        private List<ClubListData> _lastClubs;
        private string _lastClubsPlayerId;

        /// <summary>The player's clubs at the last successful club-list fetch this
        /// session, or null if unknown. For display only — may be out of date.</summary>
        public IReadOnlyList<ClubListData> LastKnownClubs =>
            _lastClubsPlayerId != null && _lastClubsPlayerId == Session?.Id
                ? _lastClubs
                : null;

        /// <summary>How many clubs the player was in at the last successful club-list
        /// fetch this session, or null if unknown. May be out of date — confirm with
        /// <see cref="GetClubsAsync"/>.</summary>
        public int? LastKnownClubCount => LastKnownClubs?.Count;

        /// <summary>The player is no longer in this club (removed, quit, disbanded):
        /// drop it now so the home screen doesn't show it until the next fetch.</summary>
        public void ForgetClub(string clubId)
        {
            // A new list, not RemoveAll: the old one may be on screen.
            _lastClubs = _lastClubs?.FindAll(
                c => !string.Equals(c.ClubId, clubId, StringComparison.OrdinalIgnoreCase));
        }

        private void RememberClubs(List<ClubListData> clubs, string playerId)
        {
            // Logged out or switched account while the request was running.
            if (playerId == null || playerId != Session?.Id)
                return;

            _lastClubs = new List<ClubListData>(clubs);
            _lastClubsPlayerId = playerId;
        }

        /// <summary>The player's clubs; an empty list if the request failed.</summary>
        public async UniTask<List<ClubListData>> GetClubsAsync() =>
            await FetchClubsAsync() ?? new List<ClubListData>();

        /// <summary>The player's clubs, or null if the request failed — for callers
        /// that must tell "no clubs" from "couldn't load".</summary>
        public async UniTask<List<ClubListData>> FetchClubsAsync()
        {
            string playerId = Session?.Id;

            try
            {
                var response = await ApiClient.Instance
                    .Get<ClubListApiResponse>("/api/clubs");

                if (response == null || response.Clubs == null)
                {
                    Debug.LogWarning("No Clubs Found");
                    var none = new List<ClubListData>();
                    RememberClubs(none, playerId);
                    return none;
                }

                Debug.Log("✅ Clubs Count: " + response.Clubs.Count);
                RememberClubs(response.Clubs, playerId);

                return response.Clubs;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Clubs Failed: " + e.Message);
                return null;
            }
        }


        public async UniTask<ClubTableData> CreateClubTableAsync(
      string clubId,
      CreateClubTableRequest request)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables";

                Debug.Log("📤 CREATE CLUB TABLE REQUEST:");
                Debug.Log(JsonConvert.SerializeObject(request, Formatting.Indented));

                CreateClubTableApiResponse response =
                    await ApiClient.Instance.Post<CreateClubTableApiResponse>(
                        endpoint,
                        request
                    );

                if (response == null || response.Table == null)
                {
                    Debug.LogError("❌ Create Club Table Response Null");
                    return null;
                }

                Debug.Log("✅ Club Table Created: " + response.Table.Name);
                Debug.Log("Table ID: " + response.Table.Id);

                return response.Table;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Create Club Table Failed: " + e.Message);
                throw;
            }
        }



        public async UniTask<List<ClubTableData>> GetClubTablesAsync(string clubId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables";

                ClubTablesApiResponse response =
                    await ApiClient.Instance.Get<ClubTablesApiResponse>(endpoint);

                if (response == null || response.Tables == null)
                    return new List<ClubTableData>();

                Debug.Log("✅ Club Tables Count: " + response.Tables.Count);

                return response.Tables;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Club Tables Failed: " + e.Message);
                // Null, not empty: a failed fetch mustn't read as "this club has no tables".
                return null;
            }
        }


        public async UniTask<(ClubSearchData club, string errorCode, string errorMessage)>
        SearchClubAsync(string clubCode)
        {
            try
            {
                string endpoint = $"/api/clubs/find?code={clubCode}";

                ClubSearchApiResponse response =
                    await ApiClient.Instance.Get<ClubSearchApiResponse>(endpoint);

                if (response == null || response.Club == null)
                    return (null, "NOT_FOUND", "Club not found");

                return (response.Club, null, null);
            }
            catch (ApiException e)
            {
                Debug.LogError($"❌ Club Search Failed: {e.Code} - {e.Message}");

                return (null, e.Code, e.Message);
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Club Search Failed: " + e.Message);

                return (null, "UNKNOWN", "Something went wrong");
            }
        }

        public async UniTask<(bool success, string errorMessage)> ApplyToClubAsync(
       string clubId,
       string message)
        {
            try
            {
                var body = new
                {
                    message = message
                };

                await ApiClient.Instance.Post<object>(
                    $"/api/clubs/{clubId}/apply",
                    body
                );

                Debug.Log("✅ Apply request sent");

                return (true, "");
            }
            catch (ApiException e)
            {
                Debug.LogError("========== APPLY ERROR ==========");
                Debug.LogError("Code : " + e.Code);
                Debug.LogError("Message : " + e.Message);

                return (false, e.Message);
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Apply Failed : " + e.Message);

                return (false, PlayerError.Text(e));
            }
        }



        public async UniTask<ClubTableTemplateData> SaveClubTableTemplateAsync(
    string clubId,
    SaveClubTableTemplateRequest request)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables/template";

                Debug.Log("📤 SAVE TEMPLATE REQUEST:");
                Debug.Log(JsonConvert.SerializeObject(request, Formatting.Indented));

                SaveClubTableTemplateApiResponse response =
                    await ApiClient.Instance.Post<SaveClubTableTemplateApiResponse>(
                        endpoint,
                        request
                    );

                if (response == null || response.Template == null)
                    return null;

                Debug.Log("✅ Template Saved: " + response.Template.Name);

                return response.Template;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Save Template Failed: " + e.Message);
                throw;
            }
        }


        public async UniTask<List<ClubTableTemplateData>> GetClubTableTemplatesAsync(string clubId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables/templates";

                ClubTableTemplatesApiResponse response =
                    await ApiClient.Instance.Get<ClubTableTemplatesApiResponse>(endpoint);

                if (response == null || response.Templates == null)
                    return new List<ClubTableTemplateData>();

                response.Templates.RemoveAll(template => template == null);

                Debug.Log("✅ Templates Count: " + response.Templates.Count);

                return response.Templates;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Templates Failed: " + e.Message);
                return new List<ClubTableTemplateData>();
            }
        }


        public async UniTask<BulkCreateClubTablesApiResponse> BulkCreateClubTablesAsync(
    string clubId,
    BulkCreateClubTablesRequest request)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables/bulk";

                Debug.Log("📤 BULK CREATE TABLE REQUEST:");
                Debug.Log(JsonConvert.SerializeObject(request, Formatting.Indented));

                BulkCreateClubTablesApiResponse response =
                    await ApiClient.Instance.Post<BulkCreateClubTablesApiResponse>(
                        endpoint,
                        request
                    );

                Debug.Log("✅ Bulk Tables Created: " + response.Created);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Bulk Create Tables Failed: " + e.Message);
                throw;
            }
        }





        public async UniTask<DeleteClubTableApiResponse> DeleteClubTableAsync(
    string clubId,
    string tableId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables/{tableId}";

                DeleteClubTableApiResponse response =
                    await ApiClient.Instance.Delete<DeleteClubTableApiResponse>(endpoint);

                Debug.Log("✅ Table Disbanded: " + response.Name);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Delete Club Table Failed: " + e.Message);
                throw;
            }
        }


        /// <param name="minutes">Duration the host picked. 0 = server default. The
        /// server may still add its own fixed amount — trust
        /// <see cref="ExtendTableResponse.AddedMinutes"/>, not this.</param>
        public async UniTask<ExtendTableResponse> ExtendTableAsync(
      string clubId,
      string tableId,
      int minutes = 0)
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/tables/{tableId}/extend";

                object body = minutes > 0
                    ? new { durationMinutes = minutes }
                    : (object)new { };

                ExtendTableResponse response =
                    await ApiClient.Instance.Post<ExtendTableResponse>(
                        endpoint,
                        body
                    );

                if (response == null)
                {
                    Debug.LogError("❌ Extend Table Response Null");
                    return null;
                }

                Debug.Log(
                    $"✅ Table Extended: {response.TableId}, +{response.AddedMinutes} min"
                );

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Extend Table Failed: " + e.Message);
                throw;
            }
        }

        // ── Host privilege switches ─────────────────────────────────────────
        // One endpoint per setting, all PUT { enabled }. tableId is the club
        // table ROW id, same as delete/extend. Throw on failure so the caller
        // keeps the switch where it was.

        public UniTask<ClubTableSettingResponse> SetTableAuthBuyInAsync(
            string clubId, string tableId, bool enabled) =>
            SetClubTableSettingAsync(clubId, tableId, "auth-buyin", enabled);

        public UniTask<ClubTableSettingResponse> SetTableAutoOpenAsync(
            string clubId, string tableId, bool enabled) =>
            SetClubTableSettingAsync(clubId, tableId, "auto-open", enabled);

        public UniTask<ClubTableSettingResponse> SetTableAutoExtendAsync(
            string clubId, string tableId, bool enabled) =>
            SetClubTableSettingAsync(clubId, tableId, "auto-extend", enabled);

        // ── Buy-in authorization (host side) ────────────────────────────────
        // tableId is the club table ROW id, same as the settings calls.

        /// <summary>Pending requests only — the list is the host's to-do queue.</summary>
        public async UniTask<List<BuyInRequestItem>> GetBuyInRequestsAsync(
            string clubId, string tableId)
        {
            try
            {
                BuyInRequestsResponse response =
                    await ApiClient.Instance.Get<BuyInRequestsResponse>(
                        $"/api/clubs/{clubId}/tables/{tableId}/buyin-requests?status=PENDING");

                return response?.Requests ?? new List<BuyInRequestItem>();
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Buy-In Requests Failed: " + e.Message);
                throw;
            }
        }

        /// <summary>The server can still turn an approve into a rejection (see
        /// <see cref="ResolveBuyInResponse.Action"/>) — check it, don't assume.</summary>
        public UniTask<ResolveBuyInResponse> ApproveBuyInRequestAsync(
            string clubId, string tableId, string requestId) =>
            ResolveBuyInRequestAsync(clubId, tableId, requestId, "approve");

        public UniTask<ResolveBuyInResponse> RejectBuyInRequestAsync(
            string clubId, string tableId, string requestId) =>
            ResolveBuyInRequestAsync(clubId, tableId, requestId, "reject");

        /// <summary>Player side: withdraw our own pending request. The server
        /// refunds the held chips and emits club:buyin_resolved "cancelled".</summary>
        public UniTask<ResolveBuyInResponse> CancelBuyInRequestAsync(
            string clubId, string tableId, string requestId) =>
            ResolveBuyInRequestAsync(clubId, tableId, requestId, "cancel");

        private async UniTask<ResolveBuyInResponse> ResolveBuyInRequestAsync(
            string clubId, string tableId, string requestId, string action)
        {
            try
            {
                ResolveBuyInResponse response =
                    await ApiClient.Instance.Post<ResolveBuyInResponse>(
                        $"/api/clubs/{clubId}/tables/{tableId}/buyin-requests/{requestId}/{action}",
                        new { });

                Debug.Log($"✅ Buy-in request {requestId} {action} → " +
                          $"{response?.Action} (returned {response?.AmountReturned ?? 0})");

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError($"❌ Buy-in request {action} Failed: " + e.Message);
                throw;
            }
        }

        private async UniTask<ClubTableSettingResponse> SetClubTableSettingAsync(
            string clubId, string tableId, string setting, bool enabled)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/tables/{tableId}/{setting}";

                ClubTableSettingResponse response =
                    await ApiClient.Instance.Put<ClubTableSettingResponse>(
                        endpoint,
                        new { enabled }
                    );

                Debug.Log($"✅ Table {setting} = {enabled}");

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError($"❌ Table {setting} Failed: " + e.Message);
                throw;
            }
        }

        public async UniTask<List<ClubApplicationData>> GetClubApplicationsAsync(string clubId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/applications";

                ClubApplicationsApiResponse response =
                    await ApiClient.Instance.Get<ClubApplicationsApiResponse>(endpoint);

                if (response == null || response.Applications == null)
                    return new List<ClubApplicationData>();

                return response.Applications;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Applications Failed: " + e.Message);
                return new List<ClubApplicationData>();
            }
        }

        public async UniTask<bool> ApproveClubApplicationAsync(
            string clubId,
            string applicationId)
        {
            try
            {
                await ApiClient.Instance.Post<object>(
                    $"/api/clubs/{clubId}/applications/{applicationId}/approve",
                    null
                );

                Debug.Log("✅ Application Approved");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Approve Failed: " + e.Message);
                return false;
            }
        }

        public async UniTask<bool> RejectClubApplicationAsync(
            string clubId,
            string applicationId)
        {
            try
            {
                await ApiClient.Instance.Post<object>(
                    $"/api/clubs/{clubId}/applications/{applicationId}/reject",
                    null
                );

                Debug.Log("✅ Application Rejected");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Reject Failed: " + e.Message);
                return false;
            }
        }


        public async UniTask<List<ClubMemberData>> GetClubMembersAsync(string clubId)
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/members?role=ALL&sortBy=chips&limit=50";

                ClubMembersApiResponse response =
                    await ApiClient.Instance.Get<ClubMembersApiResponse>(endpoint);

                if (response == null || response.Members == null)
                    return new List<ClubMemberData>();

                Debug.Log("✅ Club Members Count: " + response.Members.Count);

                return response.Members;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Club Members Failed: " + e.Message);
                return new List<ClubMemberData>();
            }
        }


        public async UniTask<List<ClubMemberData>> GetClubMembersAsync(
    string clubId,
    string role = "ALL")
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/members?role={role}&sortBy=chips&limit=50";

                ClubMembersApiResponse response =
                    await ApiClient.Instance.Get<ClubMembersApiResponse>(endpoint);

                if (response == null || response.Members == null)
                    return new List<ClubMemberData>();

                return response.Members;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Club Members Failed: " + e.Message);
                return new List<ClubMemberData>();
            }
        }

        public async UniTask<AgentDataApiResponse> GetAgentDataAsync(
            string clubId,
            string agentUserId)
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/members/{agentUserId}/agent-data";

                AgentDataApiResponse response =
                    await ApiClient.Instance.Get<AgentDataApiResponse>(endpoint);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Agent Data Failed: " + e.Message);
                return null;
            }
        }


        public async UniTask<ClubMemberData> GetMemberDetailAsync(
     string clubId,
     string userId)
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/members/{userId}";

                MemberDetailResponse response =
                    await ApiClient.Instance.Get<MemberDetailResponse>(
                        endpoint
                    );

                return response.Member;
            }
            catch (Exception e)
            {
                Debug.LogError(e.Message);
                return null;
            }
        }


        public async UniTask<bool> UpdateMemberRoleAsync(
        string clubId,
        string userId,
        string role)
        {
            try
            {
                await ApiClient.Instance.Put<object>(
                    $"/api/clubs/{clubId}/members/{userId}/role",
                    new
                    {
                        role = role
                    });

                return true;
            }
            catch (Exception e)
            {
                Debug.LogError(e.Message);
                return false;
            }
        }

        public async UniTask<DeleteClubMemberResponse> DeleteClubMemberAsync(
    string clubId,
    string userId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/members/{userId}";

                DeleteClubMemberResponse response =
                    await ApiClient.Instance.Delete<DeleteClubMemberResponse>(endpoint);

                Debug.Log("✅ Member Removed: " + response.UserId);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Delete Member Failed: " + e.Message);
                throw;
            }
        }



        public async UniTask<List<ClubMemberData>> GetClubMembersAsync(
    string clubId,
    string role = "ALL",
    string sortBy = "chips")
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/members?role={role}&sortBy={sortBy}&limit=50";

                ClubMembersApiResponse response =
                    await ApiClient.Instance.Get<ClubMembersApiResponse>(endpoint);

                if (response == null || response.Members == null)
                    return new List<ClubMemberData>();

                return response.Members;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Club Members Failed: " + e.Message);
                return new List<ClubMemberData>();
            }
        }

        public async UniTask<List<string>> GetClubOnlineMembersAsync(string clubId)
        {
            try
            {
                string endpoint = $"/api/clubs/{clubId}/online";

                ClubOnlineApiResponse response =
                    await ApiClient.Instance.Get<ClubOnlineApiResponse>(endpoint);

                if (response == null || response.Online == null)
                    return new List<string>();

                Debug.Log("✅ Online Count: " + response.Count);

                return response.Online;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Online Members Failed: " + e.Message);
                return new List<string>();
            }
        }



        public async UniTask<bool> UpdateTableManagerAsync(
    string clubId,
    string userId,
    bool isTableManager)
        {
            try
            {
                await ApiClient.Instance.Put<object>(
                    $"/api/clubs/{clubId}/members/{userId}/table-manager",
                    new
                    {
                        isTableManager = isTableManager
                    });

                Debug.Log("✅ Table Manager Updated : " + isTableManager);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Table Manager Update Failed : " + e.Message);
                return false;
            }
        }





        public async UniTask<PlayerStatsData> GetPlayerStatsAsync()
        {
            try
            {
                PlayerStatsData data =
                    await ApiClient.Instance.Get<PlayerStatsData>(
                        "/api/player/stats/self"
                    );

                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get Player Stats Failed: " + e.Message);
                return null;
            }
        }

        public async UniTask<AllInStatsData> GetPlayerAllInStatsAsync()
        {
            try
            {
                AllInStatsData data =
                    await ApiClient.Instance.Get<AllInStatsData>(
                        "/api/player/stats/allin"
                    );

                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Get All-In Stats Failed: " + e.Message);
                return null;
            }
        }

        public async UniTask<KickPlayerResponse> KickPlayerAsync(
      string tableId,
      string playerId)
        {
            try
            {
                string endpoint =
                    $"/api/lobby/tables/{tableId}/kick/{playerId}";

                KickPlayerResponse response =
                    await ApiClient.Instance.Post<KickPlayerResponse>(
                        endpoint,
                        null
                    );

                Debug.Log("✅ Player Kicked : " + response.PlayerId);
                Debug.Log("Socket Count : " + response.SocketCount);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Kick Player Failed : " + e.Message);
                return null;
            }
        }


        public async UniTask<KickListResponse> GetKickListAsync(string tableId)
        {
            try
            {
                return await ApiClient.Instance.Get<KickListResponse>(
                    $"/api/lobby/tables/{tableId}/kick-list"
                );
            }
            catch (Exception e)
            {
                Debug.LogError("GetKickList Error : " + e.Message);
                return null;
            }
        }

        public async UniTask<WaitingListResponse> GetWaitingListAsync(string tableId)
        {
            try
            {
                string endpoint =
                    $"/api/lobby/tables/{tableId}/waiting-list";

                WaitingListResponse response =
                    await ApiClient.Instance.Get<WaitingListResponse>(
                        endpoint);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("Get Waiting List Failed : " + e.Message);
                return null;
            }
        }

        public async UniTask<JoinWaitingListResponse> JoinWaitingList(string tableId)
        {
            try
            {
                string endpoint =
                    $"/api/lobby/tables/{tableId}/waiting-list";

                JoinWaitingListResponse response =
                    await ApiClient.Instance.Post<JoinWaitingListResponse>(
                        endpoint,
                        // Session.Username is empty after an email login; the
                        // server names the entry from the token anyway.
                        new
                        {
                            username = !string.IsNullOrEmpty(Session?.Username)
                                ? Session.Username
                                : Session?.Nickname ?? ""
                        }
                    );

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("Join Waiting List Failed : " + e.Message);
                return null;
            }
        }

        public async UniTask<LeaveWaitingListResponse> LeaveWaitingListAsync(string tableId)
        {
            try
            {
                string endpoint =
                    $"/api/lobby/tables/{tableId}/waiting-list";

                LeaveWaitingListResponse response =
                    await ApiClient.Instance.Delete<LeaveWaitingListResponse>(
                        endpoint);

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("Leave Waiting List Failed : " + e.Message);
                return null;
            }
        }


        public async UniTask<List<GameChatPayload>> GetTableChatMessagesAsync(string tableId, int limit = 50)
        {
            try
            {
                if (string.IsNullOrEmpty(tableId))
                {
                    Debug.LogError("[Chat API] Table ID is empty");
                    return new List<GameChatPayload>();
                }
                string endpoint = $"/api/chat/table/{tableId}?limit={limit}";

                Debug.Log("[Chat API] GET: " + endpoint);

                ChatMessagesResponse response = await ApiClient.Instance.Get<ChatMessagesResponse>(endpoint);

                if (response == null)
                {
                    Debug.LogError("[Chat API] Response is null");
                    return new List<GameChatPayload>();
                }

                if (!string.Equals(response.status, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    Debug.LogWarning("[Chat API] Invalid response status: " + response.status);
                    return new List<GameChatPayload>();
                }

                if (response.data == null || response.data.messages == null)
                {
                    Debug.Log("[Chat API] No messages found");
                    return new List<GameChatPayload>();
                }

                Debug.Log("[Chat API] Messages loaded: " + response.data.messages.Count
                );

                return response.data.messages;
            }
            catch (Exception e)
            {
                Debug.LogError("[Chat API] GetTableChatMessagesAsync failed: " + e.Message);
                return new List<GameChatPayload>();
            }
        }


        public async UniTask<JoinByCodeResponse> JoinByCodeAsync(string shareCode)
        {
            try
            {
                JoinByCodeRequest request = new JoinByCodeRequest
                {
                    ShareCode = shareCode
                };

                JoinByCodeResponse response =
                    await ApiClient.Instance.Post<JoinByCodeResponse>(
                        "/api/lobby/tables/join-by-code",
                        request
                    );

                Debug.Log(
                    $"✅ Join code valid | " +
                    $"Table: {response.TableId} | " +
                    $"Variant: {response.Variant} | " +
                    $"Seats Left: {response.SeatsLeft}"
                );

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ JoinByCode Error: " + e.Message);
                throw;
            }
        }



        /// period: "30d" | "total".
        public UniTask<CareerOverviewData> GetCareerOverviewAsync(string period = "30d", string variant = "ALL")
        {
            return FetchCareerOverviewAsync($"period={period}", variant);
        }

        /// Custom range, both days inclusive — the 7-day tab's date picker.
        public UniTask<CareerOverviewData> GetCareerOverviewAsync(DateTime from, DateTime to, string variant = "ALL")
        {
            // Invariant: a device on e.g. the Thai calendar would otherwise send year 2569.
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return FetchCareerOverviewAsync(
                $"from={from.ToString("yyyy-MM-dd", inv)}&to={to.ToString("yyyy-MM-dd", inv)}", variant);
        }

        private async UniTask<CareerOverviewData> FetchCareerOverviewAsync(string rangeQuery, string variant)
        {
            try
            {
                // ALL is the server default, so it's left off the query.
                string endpoint = $"/api/player/career/overview?{rangeQuery}";
                if (!string.IsNullOrEmpty(variant) && variant != "ALL")
                    endpoint += $"&variant={variant}";

                CareerOverviewData data = await ApiClient.Instance.Get<CareerOverviewData>(endpoint);
                Debug.Log($"Career loaded | {rangeQuery} | Sessions: {data?.Sessions?.Count ?? 0}");
                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("Get Career Overview Failed: " + e.Message);
                return null;
            }
        }



        public async UniTask<CareerHandHistoryData> GetCareerHandHistoryAsync(string tableId, int limit = 50)
        {
            try
            {
                string endpoint = $"/api/history/hands?tableId={tableId}&limit={limit}";
                CareerHandHistoryData data = await ApiClient.Instance.Get<CareerHandHistoryData>(endpoint);
                Debug.Log($"Career hand history loaded | Table: {tableId} | Hands: {data?.Items?.Count ?? 0}");
                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("Get career hand history failed: " + e.Message);
                return null;
            }
        }


        public async UniTask<CareerHandDetailData> GetCareerHandDetailAsync(string handId)
        {
            try
            {
                string endpoint = "/api/history/hands/" + handId;
                CareerHandDetailData data = await ApiClient.Instance.Get<CareerHandDetailData>(endpoint);

                Debug.Log(
                    "Career hand detail loaded | Hand ID: " +
                    handId +
                    " | Actions: " +
                    (data?.Actions?.Count ?? 0)
                );

                return data;
            }
            catch (System.Exception e)
            {
                Debug.LogError("Career hand detail failed: " + e.Message);
                return null;
            }
        }

        public async UniTask<DiamondData> GetDiamondsAsync()
        {
            try
            {
                DiamondData data = await ApiClient.Instance.Get<DiamondData>("/api/player/diamonds");

                if (data == null)
                {
                    Debug.LogError("[AuthManager] Diamond data null");
                    return null;
                }

                Debug.Log($"[AuthManager] Diamonds loaded | Balance: {data.Balance} | Available: {data.Available}");
                return data;
            }
            catch (Exception e)
            {
                Debug.LogError("[AuthManager] Diamond API failed: " + e.Message);
                return null;
            }
        }



        public async UniTask<List<ShopPackageData>> GetShopPackagesAsync()
        {
            try
            {
                ShopPackagesData data =
                    await ApiClient.Instance.Get<ShopPackagesData>(
                        "/api/shop/packages"
                    );

                if (data == null || data.Packages == null)
                {
                    Debug.LogError("[AuthManager] Shop packages null");
                    return new List<ShopPackageData>();
                }

                Debug.Log(
                    "[AuthManager] Shop packages loaded: " +
                    data.Packages.Count
                );

                return data.Packages;
            }
            catch (Exception e)
            {
                Debug.LogError(
                    "[AuthManager] Shop packages failed: " +
                    e.Message
                );

                return new List<ShopPackageData>();
            }
        }


        public async UniTask<DiamondPurchaseValidateData> ValidateDiamondPurchaseAsync(DiamondPurchaseValidateRequest request)
        {
            if (request == null)
                throw new Exception("Purchase request is null");

            DiamondPurchaseValidateData response = await ApiClient.Instance.Post<DiamondPurchaseValidateData>("/api/shop/purchase/validate", request);

            Debug.Log(
                "[Diamond Purchase] Validation successful | " +
                "Transaction: " + response?.TransactionId +
                " | Package: " + response?.PackageId +
                " | Total: " + (response?.TotalDiamonds ?? 0)
            );

            return response;
        }



        public async UniTask<GoldExchangeData> ExchangeDiamondsToChipsAsync(int diamonds, int chips)
        {
            if (diamonds <= 0) throw new Exception("Diamond amount must be greater than zero");
            if (chips <= 0) throw new Exception("Chips amount must be greater than zero");

            GoldExchangeRequest request = new GoldExchangeRequest
            {
                Diamonds = diamonds,
                Chips = chips
            };

            GoldExchangeData response = await ApiClient.Instance.Post<GoldExchangeData>(
                "/api/economy/exchange",
                request
            );

            Debug.Log(
                "[Gold Exchange] Success: " + (response?.Success ?? false) +
                " | Diamonds spent: " + (response?.DiamondsSpent ?? 0) +
                " | Chips received: " + (response?.ChipsReceived ?? 0)
            );

            return response;
        }



        // Notification views use the same authenticated API client as the rest of the app.
        public async UniTask<NotificationsData> GetNotificationsAsync(int page = 1, int limit = 30)
        {
            if (ApiClient.Instance == null) throw new InvalidOperationException("API client is not ready.");
            page = Math.Max(1, page);
            limit = Math.Max(1, Math.Min(30, limit));
            var data = await ApiClient.Instance.Get<NotificationsData>(
                $"/api/notifications?limit={limit}&page={page}");
            if (data == null) throw new InvalidOperationException("Notification response was empty.");
            return data;
        }

        public async UniTask<ReadNotificationData> MarkNotificationReadAsync(string notificationId)
        {
            if (ApiClient.Instance == null) throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrEmpty(notificationId)) throw new ArgumentException("Notification ID is required.");
            var data = await ApiClient.Instance.Post<ReadNotificationData>("/api/notifications/read",
                new ReadNotificationRequest { NotificationId = notificationId });
            if (data == null || !data.IsRead || data.NotificationId != notificationId)
                throw new InvalidOperationException("Notification was not marked as read.");
            return data;
        }

        public async UniTask<MarkAllNotificationsReadData> MarkAllNotificationsReadAsync()
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            var data = await ApiClient.Instance.Post<MarkAllNotificationsReadData>(
                "/api/notifications/read",
                new Dictionary<string, object> { { "all", true } }
            );

            if (data == null)
                throw new InvalidOperationException("Mark-all response was empty.");

            return data;
        }

        public async UniTask<DeleteNotificationData> DeleteNotificationAsync(string notificationId)
        {
            if (ApiClient.Instance == null) throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrEmpty(notificationId)) throw new ArgumentException("Notification ID is required.");
            var data = await ApiClient.Instance.Delete<DeleteNotificationData>(
                "/api/notifications/" + Uri.EscapeDataString(notificationId));
            if (data == null || !data.Deleted) throw new InvalidOperationException("Notification was not deleted.");
            return data;
        }

        public async UniTask<DeleteNotificationData> DeleteReadNotificationsAsync()
        {
            if (ApiClient.Instance == null) throw new InvalidOperationException("API client is not ready.");
            var data = await ApiClient.Instance.Delete<DeleteNotificationData>("/api/notifications/read");
            if (data == null || !data.Deleted) throw new InvalidOperationException("Read notifications were not deleted.");
            return data;
        }

        public async UniTask<PlayerByUsernameData> GetPlayerByUsernameAsync(string username)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(username))
                throw new ArgumentException("Player username is required.", nameof(username));

            string name = username.Trim();
            string path = "/api/player/by-username/" + Uri.EscapeDataString(name);
            var player = await ApiClient.Instance.Get<PlayerByUsernameData>(path);

            if (player == null || string.IsNullOrWhiteSpace(player.Id))
                throw new InvalidOperationException("Player lookup returned no player.");

            return player;
        }

        public async UniTask<SendFriendRequestResponse> SendFriendRequestAsync(string recipientId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(recipientId))
                throw new ArgumentException("Recipient ID is required.", nameof(recipientId));

            string id = recipientId.Trim();

            if (!string.IsNullOrWhiteSpace(Session?.Id) &&
                string.Equals(Session.Id, id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("You cannot send a friend request to yourself.");

            var response = await ApiClient.Instance.Post<SendFriendRequestResponse>(
                "/api/friends/requests",
                new SendFriendRequestBody { RecipientId = id });

            if (response == null || string.IsNullOrWhiteSpace(response.Id))
                throw new InvalidOperationException("Friend request response was empty.");

            if (!string.Equals(response.RecipientId, id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The server returned a different recipient.");

            if (!string.Equals(response.Status, "PENDING", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The server did not confirm a pending friend request.");

            return response;
        }



        public async UniTask<FriendRequestsResponse> GetFriendRequestsAsync(string direction)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            string normalizedDirection = (direction ?? "").Trim().ToLowerInvariant();

            if (normalizedDirection != "incoming" && normalizedDirection != "outgoing")
                throw new ArgumentException("Direction must be incoming or outgoing.", nameof(direction));

            var response = await ApiClient.Instance.Get<FriendRequestsResponse>(
                "/api/friends/requests?direction=" + normalizedDirection);

            if (response == null)
                throw new InvalidOperationException("Friend requests response was empty.");

            if (!string.Equals(response.Direction, normalizedDirection, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The server returned a different request direction.");

            return response;
        }


        public async UniTask<AcceptFriendRequestResponse> AcceptFriendRequestAsync(string requestId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(requestId))
                throw new ArgumentException("Request ID is required.", nameof(requestId));

            var response = await ApiClient.Instance.Post<AcceptFriendRequestResponse>(
                "/api/friends/requests/" + Uri.EscapeDataString(requestId.Trim()) + "/accept",
                new { });

            if (response == null || !response.Accepted)
                throw new InvalidOperationException("The server did not confirm accepting the request.");

            return response;
        }

        public async UniTask<RejectFriendRequestResponse> RejectFriendRequestAsync(string requestId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(requestId))
                throw new ArgumentException("Request ID is required.", nameof(requestId));

            var response = await ApiClient.Instance.Post<RejectFriendRequestResponse>(
                "/api/friends/requests/" + Uri.EscapeDataString(requestId.Trim()) + "/reject",
                new { });

            if (response == null || !response.Rejected)
                throw new InvalidOperationException("The server did not confirm rejecting the request.");

            return response;
        }

        public async UniTask<CancelFriendRequestResponse> CancelFriendRequestAsync(string requestId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(requestId))
                throw new ArgumentException("Request ID is required.", nameof(requestId));

            var response = await ApiClient.Instance.Delete<CancelFriendRequestResponse>(
                "/api/friends/requests/" + Uri.EscapeDataString(requestId.Trim()));

            if (response == null || !response.Cancelled)
                throw new InvalidOperationException("The server did not confirm cancelling the request.");

            return response;
        }


        public async UniTask<FriendSearchResponse> SearchFriendsAsync(string query)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(query))
                return new FriendSearchResponse { Results = new List<FriendSearchPlayerData>() };

            var response = await ApiClient.Instance.Get<FriendSearchResponse>(
                "/api/friends/search?q=" + Uri.EscapeDataString(query.Trim()));

            if (response == null)
                throw new InvalidOperationException("Friend search response was empty.");

            return response;
        }


        public async UniTask<FriendsListResponse> GetFriendsAsync()
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            var response = await ApiClient.Instance.Get<FriendsListResponse>("/api/friends");
            if (response == null)
                throw new InvalidOperationException("Friends response was empty.");

            return response;
        }

        public async UniTask<FriendTablesResponse> GetFriendTablesAsync()
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            var response = await ApiClient.Instance.Get<FriendTablesResponse>("/api/friends/tables");
            if (response == null)
                throw new InvalidOperationException("Friend tables response was empty.");

            return response;
        }

        public async UniTask<RemoveFriendResponse> RemoveFriendAsync(string friendshipId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (string.IsNullOrWhiteSpace(friendshipId))
                throw new ArgumentException("Friendship ID is required.", nameof(friendshipId));

            var response = await ApiClient.Instance.Delete<RemoveFriendResponse>(
                "/api/friends/" + Uri.EscapeDataString(friendshipId.Trim()));

            if (response == null || !response.Removed)
                throw new InvalidOperationException("The server did not confirm removing the friend.");

            return response;
        }


        public async UniTask<CareerFavoritesResponse> GetCareerFavoritesAsync(int page = 1, int limit = 50)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");

            if (page < 1 || limit < 1 || limit > 50)
                throw new ArgumentOutOfRangeException("Favorites page must be positive and limit must be 1–50.");

            var response = await ApiClient.Instance.Get<CareerFavoritesResponse>(
                "/api/player/career/favorites?page=" + page + "&limit=" + limit);

            if (response == null)
                throw new InvalidOperationException("Favorite hands response was empty.");

            return response;
        }

        public async UniTask<SaveCareerFavoriteResponse> SaveCareerFavoriteAsync(string handId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrWhiteSpace(handId))
                throw new ArgumentException("Hand ID is required.", nameof(handId));

            var response = await ApiClient.Instance.Post<SaveCareerFavoriteResponse>(
                "/api/player/career/favorites",
                new SaveCareerFavoriteRequest { HandId = handId });

            if (response?.Favorite == null ||
                !string.Equals(response.Favorite.HandId, handId, StringComparison.Ordinal))
                throw new InvalidOperationException("The server did not confirm saving this hand.");

            return response;
        }


        public async UniTask<RemoveCareerFavoriteResponse> RemoveCareerFavoriteAsync(string handId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrWhiteSpace(handId))
                throw new ArgumentException("Hand ID is required.", nameof(handId));

            var response = await ApiClient.Instance.Delete<RemoveCareerFavoriteResponse>(
                "/api/player/career/favorites/" + Uri.EscapeDataString(handId));

            if (response == null || !response.Removed ||
                !string.Equals(response.HandId, handId, StringComparison.Ordinal))
                throw new InvalidOperationException("The server did not confirm removing this favorite.");

            return response;
        }

        public async UniTask<CareerFavoriteDetailData> GetCareerFavoriteDetailAsync(string handId)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrWhiteSpace(handId))
                throw new ArgumentException("Hand ID is required.", nameof(handId));

            var response = await ApiClient.Instance.Get<CareerFavoriteDetailData>(
                "/api/history/hands/" + Uri.EscapeDataString(handId));

            if (response == null ||
                !string.Equals(response.HandId, handId, StringComparison.Ordinal))
                throw new InvalidOperationException("Hand detail response was empty or mismatched.");

            return response;
        }

        public async UniTask<CareerHandHistoryData> GetCareerHandHistoryPageAsync(
          string tableId, int page = 1, int limit = 50)
        {
            if (ApiClient.Instance == null)
                throw new InvalidOperationException("API client is not ready.");
            if (string.IsNullOrWhiteSpace(tableId))
                throw new ArgumentException("Table ID is required.", nameof(tableId));
            if (page < 1 || limit < 1)
                throw new ArgumentOutOfRangeException("History page and limit must be positive.");

            var response = await ApiClient.Instance.Get<CareerHandHistoryData>(
                "/api/history/hands?tableId=" + Uri.EscapeDataString(tableId) +
                "&page=" + page + "&limit=" + limit);

            if (response == null)
                throw new InvalidOperationException("Hand history response was empty.");

            return response;
        }

        public async UniTask<MemberRestrictionData> GetMemberRestrictionAsync(
     string clubId,
     string memberId)
        {
            string endpoint =
                $"/api/clubs/{clubId}/members/{memberId}/restriction";

            try
            {
                var response =
                    await ApiClient.Instance.Get<MemberRestrictionApiResponse>(endpoint);

                if (response == null)
                {
                    Debug.LogError("[Restriction GET] Response is NULL");
                    return null;
                }

                if (response.Restriction == null)
                {
                    Debug.LogError("[Restriction GET] Restriction is NULL");
                    return null;
                }

                Debug.Log("[Restriction GET] Loaded successfully");

                Debug.Log(
                    JsonConvert.SerializeObject(
                        response.Restriction,
                        Formatting.Indented
                    )
                );

                return response.Restriction;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Restriction GET] Exception: {ex}");
                return null;
            }
        }
        public async UniTask<MemberRestrictionData> UpdateMemberRestrictionAsync(
    string clubId,
    string memberId,
    object requestBody)
        {
            string endpoint =
                $"/api/clubs/{clubId}/members/{memberId}/restriction";

            try
            {
                var response =
                    await ApiClient.Instance.Put<MemberRestrictionApiResponse>(
                        endpoint,
                        requestBody
                    );

                if (response == null)
                {
                    Debug.LogError("[Restriction PUT] Response is NULL");
                    return null;
                }

                Debug.Log("[Restriction PUT] Updated successfully");

                return response.Restriction;
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[Restriction PUT] Exception: {ex}");
                return null;
            }
        }

        public async UniTask<ClubTableTemplateDeleteResponse> DeleteClubTableTemplateAsync(string clubId, int slot)
        {
            try
            {
                string endpoint =
                    $"/api/clubs/{clubId}/tables/template/{slot}";

                ClubTableTemplateDeleteResponse response =
                    await ApiClient.Instance.Delete<ClubTableTemplateDeleteResponse>(
                        endpoint
                    );

                if (response == null || !response.Deleted)
                {
                    Debug.LogError("❌ Template Delete Failed");
                    return null;
                }

                Debug.Log($"✅ Template Deleted Successfully. Slot: {response.Slot}");

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("❌ Delete Template Failed: " + e.Message);
                throw;
            }
        }


        public async UniTask<PlayerByCodeData> GetPlayerByCodeAsync(string playerCode)
        {
            try
            {
                string endpoint =
                    $"/api/player/by-code/{playerCode}";

                PlayerByCodeData response =
                    await ApiClient.Instance.Get<PlayerByCodeData>(endpoint);

                if (response == null || string.IsNullOrEmpty(response.Id))
                    throw new Exception("Player not found.");

                return response;
            }
            catch (Exception e)
            {
                Debug.LogError("[Get Player By Code] " + e.Message);
                throw;
            }
        }

        public async UniTask<MyLobbyTablesResponse> GetMyLobbyTablesAsync()
        {
            var response = await ApiClient.Instance.Get<MyLobbyTablesResponse>(
                "/api/lobby/tables?mine=true&limit=50");

            return response;
        }

        public async UniTask<DeleteMyLobbyTableResponse> DeleteMyLobbyTableAsync(string tableId)
        {
            return await ApiClient.Instance.Delete<DeleteMyLobbyTableResponse>(
                "/api/lobby/tables/" + tableId);
        }

    }



}

