using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Newtonsoft.Json;
using ClubPoker.Core;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using ClubPoker.Auth;

namespace ClubPoker.Game
{
    public class TableJoinHandler : MonoBehaviour
    {
        public static TableJoinHandler Instance { get; private set; }
        private int lastRoundNumber = -1;

        private GameStateUpdatePayload currentGameState;
        #region Events

        public static event Action<GameStateUpdatePayload> OnTableJoined;
        public static event Action<string> OnJoinFailed;
        public static event Action<string> OnStateSyncFailed;

        #endregion

        #region Constants

        private const float JOIN_TIMEOUT_SECONDS = 10f;

        private const string SCENE_GAME_TABLE = "Scene_GameTable";

        private const string EVENT_JOIN_TABLE = "player:join_table";
        private const string EVENT_STATE_UPDATE = "game:state_update";
        private const string EVENT_GAME_ERROR = "game:error";
        private const string EVENT_REQUEST_STATE = "player:request_state";

        // NEW
        private const string EVENT_YOUR_CARDS = "game:your_cards";
        private const string EVENT_COMMUNITY_CARDS = "game:community_cards";
        private const string EVENT_YOUR_TURN = "game:your_turn";
        private const string EVENT_TIMER_TICK = "game:timer_tick";
        private const string EVENT_TIMER_START = "game:timer_start";
        private const string EVENT_PLAYER_ACTED = "game:player_acted";
        private const string EVENT_GAME_ROUND_END = "game:round_end";
        private const string EVENT_GAME_POT_UPDATE = "game:pot_update";
        private const string EVENT_SIDE_POT_RESULTS = "game:side_pot_results";
        private const string EVENT_PLAYER_BUSTED = "game:player_busted";
        private const string EVENT_GAME_DEALER_MOVED = "game:dealer_moved";
        private const string EVENT_PLAYER_JOINED = "game:player_joined";
        private const string EVENT_PLAYER_LEFT = "game:player_left";
        private const string EVENT_PLAYER_DISCONNECTED = "game:player_disconnected";
        private const string EVENT_PLAYER_RECONNECTED = "game:player_reconnected";
        private const string EVENT_GAME_PAUSED = "game:game_paused";
        private const string EVENT_GAME_RESUMED = "game:game_resumed";
        private const string EVENT_PLAYER_SITTING_OUT = "game:player_sitting_out";
        private const string EVENT_PLAYER_CAME_BACK = "game:player_came_back";
        private const string EVENT_GAME_CHAT = "game:chat";
        private const string EVENT_TIME_BANK = "game:time_bank_activated";
        private const string EVENT_SEAT_AVAILABLE = "table:seat_available";
        private const string EVENT_WAITING_LIST_UPDATED = "table:waiting_list_updated";
        private const string EVENT_LEAVE_TABLE = "player:leave_table";
        private const string EVENT_PLAYER_STRADDLE = "player:straddle";
        private const string EVENT_STRADDLE_ACK = "table:straddle_ack";
        // Stand up is server-owned now: the client raises a flag and the server
        // resolves it at hand end, so every client sees it and a drop mid-hand
        // doesn't lose the request.
        private const string EVENT_STAND_UP = "player:stand_up";
        private const string EVENT_STAND_UP_ACK = "table:stand_up_ack";
        private const string EVENT_BUYIN_RESOLVED = "club:buyin_resolved";
        private const string EVENT_LEAVE_NEXT_BB = "player:leave_next_bb";
        private const string EVENT_LEAVE_NEXT_BB_ACK = "table:leave_next_bb_ack";
        private const string EVENT_MOVED_TO_SPECTATOR = "game:moved_to_spectator";
        private const string EVENT_TABLE_CLOSED = "table:closed";

        private const string EVENT_JACKPOT_TRIGGERED = "jackpot:triggered";
        private const string EVENT_MANUAL_TOP_UP = "table:manual_top_up";



        #endregion

        #region Private Fields
        private bool _voluntaryStraddleAvailable;
        private bool _voluntaryStraddleEnabled;
        private bool _straddleAckPending;
        public string _pendingTableId;
        private bool _pendingIsSpectator;

        // Watch & Wait (Path B): the table we're spectating and the buy-in to use
        // when a seat frees (table:seat_available).
        private string _watchWaitTableId;
        private int _watchWaitBuyIn;

        // True while converting spectator → seated in the GameTable scene, so the
        // join's confirming state_update renders in place instead of reloading.
        private bool _convertingInPlace;

        // Stand Up  set when the player chooses to stand up mid-hand —
        // auto-fold every turn, then leave at round_end and become a spectator.
        public bool IsStoodUp { get; private set; }

        // Current role at the table: true = watching (observer), false = seated player.
        public bool IsSpectator { get; private set; }
        private bool _waitingForConfirmation;
        private Coroutine _timeoutCoroutine;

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

            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.OnAuthenticated += OnSocketAuthenticated;
                SocketManager.Instance.OnRateLimited += OnSocketRateLimited;
            }
            else
            {
                SocketManager.OnInstanceReady += OnSocketManagerReady;
            }
        }

        private void OnSocketManagerReady()
        {
            SocketManager.OnInstanceReady -= OnSocketManagerReady;

            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.OnAuthenticated += OnSocketAuthenticated;
                SocketManager.Instance.OnRateLimited += OnSocketRateLimited;
            }
        }

        /// <summary>
        /// The server is refusing logins for a while. A join still waiting for the
        /// socket would otherwise wait forever — its timeout only starts once
        /// join_table is sent, which needs a connection — so fail it now and let
        /// the entry screen take its loader down.
        /// </summary>
        private void OnSocketRateLimited()
        {
            if (string.IsNullOrEmpty(_pendingTableId) && !_waitingForConfirmation)
                return;

            // "Could not connect, try again" — not the server's login-block wording,
            // which reads as if the player had mistyped a password.
            HandleJoinFailure(GameMessages.TableUnreachable);
        }

        private void OnDestroy()
        {
            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.OnAuthenticated -= OnSocketAuthenticated;
                SocketManager.Instance.OnRateLimited -= OnSocketRateLimited;

                SocketManager.Instance.Off(EVENT_STATE_UPDATE);
                SocketManager.Instance.Off(EVENT_GAME_ERROR);
                SocketManager.Instance.Off(EVENT_YOUR_CARDS);
                SocketManager.Instance.Off(EVENT_COMMUNITY_CARDS);
                SocketManager.Instance.Off(EVENT_YOUR_TURN);
                SocketManager.Instance.Off(EVENT_TIMER_TICK);
                SocketManager.Instance.Off(EVENT_TIMER_START);
                SocketManager.Instance.Off(EVENT_PLAYER_ACTED);
                SocketManager.Instance.Off(EVENT_GAME_ROUND_END);
                SocketManager.Instance.Off("game:run_it_prompt");
                SocketManager.Instance.Off("game:run_it_waiting");
                SocketManager.Instance.Off("game:run_it_resolved");
                SocketManager.Instance.Off("game:multi_runout_start");
                SocketManager.Instance.Off("game:multi_runout_board");

                SocketManager.Instance.Off(EVENT_GAME_POT_UPDATE);
                SocketManager.Instance.Off(EVENT_SIDE_POT_RESULTS);
                SocketManager.Instance.Off(EVENT_PLAYER_BUSTED);
                SocketManager.Instance.Off(EVENT_GAME_DEALER_MOVED);
                SocketManager.Instance.Off(EVENT_PLAYER_JOINED);
                SocketManager.Instance.Off(EVENT_PLAYER_LEFT);
                SocketManager.Instance.Off(EVENT_PLAYER_DISCONNECTED);
                SocketManager.Instance.Off(EVENT_PLAYER_RECONNECTED);
                SocketManager.Instance.Off(EVENT_GAME_PAUSED);
                SocketManager.Instance.Off(EVENT_GAME_RESUMED);
                SocketManager.Instance.Off(EVENT_PLAYER_SITTING_OUT);
                SocketManager.Instance.Off(EVENT_PLAYER_CAME_BACK);
                SocketManager.Instance.Off(EVENT_GAME_CHAT);
                SocketManager.Instance.Off(EVENT_TIME_BANK);
                SocketManager.Instance.Off(EVENT_SEAT_AVAILABLE);
                SocketManager.Instance.Off(EVENT_WAITING_LIST_UPDATED);
                SocketManager.Instance.Off(EVENT_STAND_UP_ACK);
                SocketManager.Instance.Off(EVENT_LEAVE_NEXT_BB_ACK);
                SocketManager.Instance.Off(EVENT_BUYIN_RESOLVED);
                SocketManager.Instance.Off(EVENT_MOVED_TO_SPECTATOR);
                SocketManager.Instance.Off(EVENT_TABLE_CLOSED);
                SocketManager.Instance.Off(EVENT_STRADDLE_ACK);
                SocketManager.Instance.Off(EVENT_JACKPOT_TRIGGERED);
                SocketManager.Instance.Off(EVENT_MANUAL_TOP_UP);
            }

            SocketManager.OnInstanceReady -= OnSocketManagerReady;
        }

        #endregion

        #region Public API

        public void JoinTable(string tableId, bool isSpectator = false)
        {
            if (string.IsNullOrEmpty(tableId))
            {
                Debug.LogError("[TableJoinHandler] tableId is null");
                return;
            }

            if (_waitingForConfirmation)
            {
                Debug.LogWarning("[TableJoinHandler] Previous join cancelled");

                StopTimeoutCoroutine();
                _waitingForConfirmation = false;
            }

            _pendingTableId = tableId;
            _pendingIsSpectator = isSpectator;

            // A hand on another table (or a previous visit) isn't this one.
            if (TableContext.TableId != tableId)
                DealtIntoCurrentHand = false;

            // The table screen shows what TableContext names — keep it on the
            // table actually being joined, whichever screen started the join.
            TableContext.SyncTableId(tableId);

            // A different table's seat count says nothing about this one. Left set,
            // it would bounce a spectator off a table that simply hasn't filled yet.
            _sawSeatedPlayers = false;

            // Take the new role NOW, not when join_table is finally emitted. A
            // stand-up between hands disconnects the socket first, so the emit waits
            // on a reconnect — and for those seconds IsSpectator still said "seated"
            // while the seat was already gone. The drawer read that and left Stand Up
            // and Sit Out tappable with nothing to act on.
            //
            // A failed join leaves this set to the role we were trying to reach,
            // which errs towards fewer live controls rather than more.
            IsSpectator = isSpectator;

            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetSpectatorMode(IsSpectator);

            Debug.Log($"[TableJoinHandler] Joining table: {tableId} (spectator: {isSpectator})");

            if (SocketManager.Instance.IsConnected)
            {
                EmitJoinTable(tableId);
            }
            else if (!SocketManager.Instance.IsReconnecting)
            {
                // Socket was intentionally disconnected (e.g. after game over) — reconnect now
                Debug.Log("[TableJoinHandler] Socket disconnected — reconnecting before join");
                string token = Networking.ApiClient.Instance != null ? Networking.ApiClient.Instance.AccessToken : null;
                if (!string.IsNullOrEmpty(token))
                    SocketManager.Instance.Connect(token);
                // EmitJoinTable fires from OnSocketAuthenticated once connected
            }
            else
            {
                Debug.Log("[TableJoinHandler] Waiting for socket authentication");
            }
        }

        // ── Held club seat ───────────────────────────────────────────────────

        // Set while rejoining a held club seat. Cleared once the first state
        // tells us whether the seat is still ours.
        private string _heldSeatTableId;
        private Action _onHeldSeatRejoined;
        private Action _onHeldSeatGone;

        /// <summary>
        /// Back into a club seat we never gave up (see HeldClubSeat), without a
        /// buy-in: join the socket as a player while already in GameTable. The
        /// server's state_update brings back our seat and stack.
        ///
        /// <paramref name="onSeatGone"/> runs instead if the server no longer
        /// has us seated (released while away, or the join is refused) — the
        /// caller opens the buy-in popup then.
        /// </summary>
        public void RejoinHeldSeat(string tableId, Action onRejoined, Action onSeatGone)
        {
            _heldSeatTableId = tableId;
            _onHeldSeatRejoined = onRejoined;
            _onHeldSeatGone = onSeatGone;

            Debug.Log($"[TableJoinHandler] Rejoining held club seat at {tableId}");

            // Already in GameTable — render in place, no scene reload.
            _convertingInPlace = true;
            JoinTable(tableId, isSpectator: false);
        }

        private bool IsRejoiningHeldSeat => _onHeldSeatGone != null;

        /// <summary>
        /// On a club table nobody has started yet (no engine table behind the row)
        /// with the buy-in closed: no seat, nothing to join. Marked as not seated so
        /// the empty seats show "+" and Exit doesn't ask to give up a seat.
        /// </summary>
        public void EnterAwaitingFirstBuyIn()
        {
            IsStoodUp = false;
            IsSpectator = true;
        }

        /// <summary>
        /// Start watching <paramref name="tableId"/> from the table screen we're
        /// already on (the club buy-in popup closed without buying in). Renders
        /// in place — a plain JoinTable would reload GameTable on the first state.
        /// </summary>
        public void WatchInPlace(string tableId)
        {
            if (string.IsNullOrEmpty(tableId))
                return;

            _convertingInPlace = true;
            JoinTable(tableId, isSpectator: true);
        }

        /// <summary>First state after a held-seat rejoin: are we in it?</summary>
        private void ResolveHeldSeatRejoin(GameStateUpdatePayload state)
        {
            string myId = GetCurrentPlayerId();
            bool seated = state?.Players != null &&
                          state.Players.Exists(p => p != null && p.Id == myId);

            if (!seated)
            {
                HeldSeatGone("not in the table state");
                return;
            }

            Action rejoined = _onHeldSeatRejoined;
            ClearHeldSeatRejoin();

            Debug.Log("[TableJoinHandler] Held club seat rejoined");
            rejoined?.Invoke();
        }

        /// <summary>The seat we came back for is gone: forget it, show us as a
        /// spectator, and let the caller offer the buy-in.</summary>
        private void HeldSeatGone(string why)
        {
            string tableId = _heldSeatTableId;
            Action gone = _onHeldSeatGone;
            ClearHeldSeatRejoin();

            Debug.Log($"[TableJoinHandler] Held club seat at {tableId} gone ({why}) — offering buy-in");

            HeldClubSeat.Forget(tableId);

            IsSpectator = true;
            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetSpectatorMode(true);

            gone?.Invoke();
        }

        private void ClearHeldSeatRejoin()
        {
            _heldSeatTableId = null;
            _onHeldSeatRejoined = null;
            _onHeldSeatGone = null;
        }

        // ── Watch & Wait (Path B) ────────────────────────────────────────────

        /// <summary>
        /// Enter a table as a spectator and wait for a seat. Remembers the buy-in
        /// to use when table:seat_available fires, then seats the player.
        /// </summary>
        public void BeginWatchAndWait(string tableId, int buyIn)
        {
            _watchWaitTableId = tableId;
            _watchWaitBuyIn = buyIn;

            JoinTable(tableId, isSpectator: true);
        }

        // ── Stand Up  ─────────────────────────────────────────────

        /// <summary>
        /// Stand up from the table. Between hands → leave immediately, locally.
        /// Mid-hand → raise the server's stand-up flag (player:stand_up), finish the
        /// hand, and the server releases the seat at hand end and tells us with
        /// game:moved_to_spectator.
        ///
        /// Standing up means "don't deal me in again", not "give up this hand": the
        /// chips are already in the pot and folding them away is a real cost. It
        /// also used to make the leave look instant — auto-folding heads-up ends the
        /// hand there and then, so round_end fired immediately and the player was
        /// out of the table on their very next turn (CLUB-1010).
        /// </summary>
        public void RequestStandUp()
        {
            // Can't stand up if we're already watching or already standing up.
            if (IsSpectator || IsStoodUp)
                return;

            string gs = GameStateManager.Instance != null ? GameStateManager.Instance.GameState : null;
            bool handInProgress = gs == "PRE_FLOP" || gs == "FLOP" || gs == "TURN" || gs == "RIVER";

            if (handInProgress)
            {
                // Mid-hand the SERVER owns the stand-up: player:stand_up sets a flag
                // it resolves in _resolveStandUps at hand end, which releases the
                // seat, returns the chips and emits game:moved_to_spectator. So this
                // no longer leaves by itself at round_end — doing both would release
                // the seat twice and settle the stack twice.
                //
                // The local flag stays, but only to drive this client's UI (the
                // drawer row becomes Cancel) until the server's own standingUp
                // arrives in the next state_update.
                IsStoodUp = true;
                _standUpSentToServer = EmitStandUp(true);

                if (!_standUpSentToServer)
                {
                    // Socket is down, so the server never heard it. Fall back to the
                    // local path at round_end rather than silently keeping the seat.
                    Debug.LogWarning("[StandUp] Socket down — falling back to local stand up at round end.");
                }

                ToastEvents.Show(GameMessages.StandUpAfterHand);
            }
            else
            {
                // Between hands there is no hand end for the server to resolve at,
                // and the player asked to leave now — keep the immediate local path
                // (leave + re-join as observer), which is also the only one that
                // works when the table is about to be empty.
                ExecuteStandUp().Forget();
            }
        }

        // True while a mid-hand stand-up is the server's to resolve. Tells
        // StandUpAfterResult to wait for game:moved_to_spectator instead of
        // releasing the seat itself.
        private bool _standUpSentToServer;

        /// <summary>
        /// player:stand_up {tableId, enabled}. Returns false when there was no live
        /// socket to send it on, so callers can fall back.
        /// </summary>
        private bool EmitStandUp(bool enabled)
        {
            string tableId = SocketManager.Instance != null
                ? SocketManager.Instance.CurrentTableId
                : null;

            if (SocketManager.Instance == null ||
                !SocketManager.Instance.IsConnected ||
                string.IsNullOrEmpty(tableId))
                return false;

            SocketManager.Instance.Emit(EVENT_STAND_UP,
                new Dictionary<string, object>
                {
                    { "tableId", tableId },
                    { "enabled", enabled }
                });

            Debug.Log($"[StandUp] Emit player:stand_up enabled={enabled}");

            return true;
        }

        /// <summary>
        /// Take back a stand-up that hasn't happened yet: player:stand_up with
        /// enabled:false clears the server's flag, so the hand ends with the seat
        /// kept. The seat is never at risk in between — the server only acts on the
        /// flag at hand end.
        ///
        /// Works right up to the moment the seat is released, which is when
        /// game:moved_to_spectator lands. Returns false when there was nothing to
        /// cancel (never asked, or already gone).
        /// </summary>
        public bool CancelStandUp()
        {
            if (!IsStoodUp)
                return false;

            IsStoodUp = false;

            if (_standUpSentToServer)
            {
                EmitStandUp(false);
                _standUpSentToServer = false;
            }

            ToastEvents.Show(GameMessages.StandUpCancelled);

            Debug.Log("[StandUp] Cancelled — seat kept");

            return true;
        }

        // ── Leave after big blind ────────────────────────────────

        /// <summary>The player asked to leave once they've played their next big
        /// blind. The server holds the flag and moves the seat to spectator with
        /// reason "left_after_bb"; this copy only drives the menu switch.</summary>
        public bool IsLeavingNextBB { get; private set; }

        /// <summary>Raised whenever <see cref="IsLeavingNextBB"/> changes, so an open
        /// menu can flip its switch.</summary>
        public event Action OnLeaveNextBBChanged;

        /// <summary>
        /// player:leave_next_bb {tableId, enabled}. Turning it off before the big
        /// blind comes round cancels it. The switch moves straight away and the ack
        /// corrects it if the server refuses. Returns false when the socket is down.
        /// </summary>
        public bool SetLeaveNextBB(bool enabled)
        {
            string tableId = SocketManager.Instance != null
                ? SocketManager.Instance.CurrentTableId
                : null;

            if (SocketManager.Instance == null ||
                !SocketManager.Instance.IsConnected ||
                string.IsNullOrEmpty(tableId))
            {
                ToastEvents.Show(GameMessages.StillReconnecting);
                return false;
            }

            SocketManager.Instance.Emit(EVENT_LEAVE_NEXT_BB,
                new Dictionary<string, object>
                {
                    { "tableId", tableId },
                    { "enabled", enabled }
                });

            Debug.Log($"[LeaveNextBB] Emit enabled={enabled}");

            _leaveNextBBAwaitingAck = true;
            ApplyLeaveNextBB(enabled);
            return true;
        }

        // Set between our emit and its ack, so state_update can't flip the switch
        // back with a value from before the server saw the change.
        private bool _leaveNextBBAwaitingAck;

        private void ApplyLeaveNextBB(bool enabled)
        {
            if (IsLeavingNextBB == enabled) return;

            IsLeavingNextBB = enabled;
            OnLeaveNextBBChanged?.Invoke();
        }

        /// table:leave_next_bb_ack {ok, enabled} — the server's value wins.
        private void OnLeaveNextBBAckReceived(string json)
        {
            try
            {
                var ack = Newtonsoft.Json.Linq.JObject.Parse(json);

                bool ok      = (bool?)ack["ok"] ?? false;
                bool enabled = (bool?)ack["enabled"] ?? false;

                Debug.Log($"[LeaveNextBB] ack ok={ok} enabled={enabled}");

                _leaveNextBBAwaitingAck = false;

                if (!ok)
                {
                    // Refused — whatever we asked for didn't happen, so put the
                    // switch back and say why.
                    ApplyLeaveNextBB(!IsLeavingNextBB);

                    string reason = ack["message"]?.ToString() ?? ack["error"]?.ToString();
                    ToastEvents.Show(string.IsNullOrEmpty(reason)
                        ? GameMessages.SomethingWentWrong
                        : reason);
                    return;
                }

                ApplyLeaveNextBB(enabled);
            }
            catch (Exception e)
            {
                Debug.LogError($"[LeaveNextBB] ack parse failed: {e.Message}");
            }
        }

        /// <summary>
        /// Call right after emitting player:sit_out. Applies the sit-out locally
        /// without waiting for the server broadcast: flag myself sitting out (so
        /// the your_turn auto-fold works even if the broadcast is late), fold if
        /// it's currently my turn, and hide the action buttons.
        /// </summary>
        public void NotifySitOutRequested()
        {
            string myId = Auth.AuthManager.Instance.Session.Id;

            if (GameStateManager.Instance != null)
            {
                GameStateManager.Instance.SetPlayerSitOut(myId, true);

                if (GameStateManager.Instance.CurrentTurnPlayerId == myId)
                    Fold();
            }

            if (TurnManager.Instance != null)
            {
                // Hiding the buttons alone left this turn's timer running: it expired
                // 30s later and sent a stale fold (G001), maybe into a later hand.
                if (TurnManager.Instance.IsMyTurn)
                    TurnManager.Instance.EndTurn();
                else
                    TurnManager.Instance.DisableAllActions();
            }
        }

        /// <summary>
        /// Call right after emitting player:come_back — clears the local sit-out
        /// flag so the next your_turn isn't auto-folded while the server
        /// confirmation is still in flight.
        /// </summary>
        public void NotifyComeBackRequested()
        {
            if (GameStateManager.Instance != null)
                GameStateManager.Instance.SetPlayerSitOut(
                    Auth.AuthManager.Instance.Session.Id, false);
        }

        /// <summary>
        /// Close down a spectator session and go back to the entry screen. No seat is
        /// involved, so there's no /leave and no chips to return — just drop the
        /// socket's table and navigate.
        /// </summary>
        private async UniTaskVoid LeaveEmptyTableAsSpectator()
        {
            if (GameStateManager.Instance != null)
                GameStateManager.Instance.Clear();

            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.ClearCurrentTable();

                if (SocketManager.Instance.IsConnected)
                    SocketManager.Instance.Disconnect();
            }

            IsSpectator = false;

            // Let the toast be read before the screen goes. Leaving on the same frame
            // shows the message and the scene change at once, so the player only sees
            // the lobby and never learns why.
            await UniTask.Delay((int)(EMPTY_TABLE_EXIT_DELAY * 1000));

            if (GameSceneManager.Instance != null)
                TableExitRouter.GoBackAndClear();
        }

        // Long enough to read the message, short enough not to feel stuck.
        private const float EMPTY_TABLE_EXIT_DELAY = 1.5f;

        // Names the cause and the consequence: without the second half, being dropped
        // back at the lobby reads as a crash or a kick.
        private static string EMPTY_TABLE_MESSAGE => GameMessages.TableEmptied;

        // An emptied table no longer throws the spectator out: empty seats show "+"
        // (CP-142), so they can stay and take a seat again. Testers expected to stay
        // put after everyone stood up. Flip back to restore the old leave-on-empty.
        private const bool LEAVE_WHEN_TABLE_EMPTIES = false;

        // Emit leave, call POST /leave, show chips toast. If a game can still run for
        // the others, watch as a spectator; otherwise leave the table entirely.
        private async UniTaskVoid ExecuteStandUp()
        {
            string tableId = SocketManager.Instance != null ? SocketManager.Instance.CurrentTableId : null;
            int chips = GetMyTableChips();

            // Standing up releases the seat, not the table: stay and watch as long as
            // anyone is still sitting there. It used to need TWO others (i.e. a hand
            // that can run without us), which threw the player out of the table
            // entirely from a heads-up game — the seat and the screen both gone on one
            // tap. A lone remaining player is still worth watching: they're waiting for
            // an opponent, and the stood-up player can buy back in from here.
            bool worthSpectating = !LEAVE_WHEN_TABLE_EMPTIES || CountOtherPlayers() >= 1;

            _standUpSentToServer = false;

            IsStoodUp = false;
            _leaveNextBBAwaitingAck = false;
            ApplyLeaveNextBB(false);   // the seat it was for is going

            if (string.IsNullOrEmpty(tableId))
                return;

            if (SocketManager.Instance.IsConnected)
                SocketManager.Instance.Emit(EVENT_LEAVE_TABLE,
                    new Dictionary<string, object> { { "tableId", tableId } });

            try
            {
                await Auth.AuthManager.Instance.LeaveTableAsync(tableId);

                // Chips-returned toast deliberately off: the balance on screen shows
                // the stack arriving, and as the hand ends a toast just talks over
                // the result.
                //
                // ToastEvents.Show(TableContext.IsClub
                //     ? $"Chips returned to club chips: {chips}"
                //     : $"Chips returned to wallet: {chips}");

                if (TableContext.IsClub)
                    Auth.ClubWallet.RefreshAsync(TableContext.ClubId).Forget();
            }
            catch (Exception e)
            {
                Debug.LogError("[StandUp] /leave failed: " + e.Message);
            }

            // We were the last one seated, and the server has already closed it.
            if (_closedTableId == tableId && TableContext.IsClub && TableContext.TableId == tableId)
            {
                IsSpectator = true;
                LeaveClosedTable(tableId);
                return;
            }

            if (worthSpectating)
            {
                // Close the player socket so the re-join handshakes fresh as an observer
                // (same as the spectator→seat conversion). beJoinAsSpectator → watch.
                if (SocketManager.Instance != null && SocketManager.Instance.IsConnected)
                    SocketManager.Instance.Disconnect();

                _convertingInPlace = true;
                JoinTable(tableId, isSpectator: true);
            }
            else
            {
                // Empty table — nobody left to watch at all.
                Debug.Log("[StandUp] Table empty — leaving.");
                ToastEvents.Show(EMPTY_TABLE_MESSAGE);
                if (GameStateManager.Instance != null)
                    GameStateManager.Instance.Clear();

                if (SocketManager.Instance != null)
                {
                    SocketManager.Instance.ClearCurrentTable();
                    if (SocketManager.Instance.IsConnected)
                        SocketManager.Instance.Disconnect();
                }

                // Let the toast land before the screen changes.
                await UniTask.Delay((int)(EMPTY_TABLE_EXIT_DELAY * 1000));

                // Seat gone → back to the entry screen (club or home) and clear.
                if (GameSceneManager.Instance != null)
                    TableExitRouter.GoBackAndClear();
            }
        }

        // Last table the server told us is closed.
        private string _closedTableId;

        /// <summary>
        /// table:closed {tableId, reason, message, chipsReturned}: the table is gone,
        /// e.g. club_table_emptied when the last seated player left. Someone still
        /// watching it would otherwise sit at a dead table.
        ///
        /// Club tables only: the club row outlives the table, so there is somewhere
        /// to stay. While still seated it's our own stand-up closing it, and
        /// ExecuteStandUp picks it up once /leave is done.
        /// </summary>
        private void OnTableClosedReceived(string json)
        {
            try
            {
                string tableId = Newtonsoft.Json.Linq.JObject.Parse(json)["tableId"]?.ToString();

                if (string.IsNullOrEmpty(tableId))
                    return;

                _closedTableId = tableId;

                if (!TableContext.IsClub || TableContext.TableId != tableId || !IsSpectator ||
                    PokerTableUI.Instance == null)
                    return;

                LeaveClosedTable(tableId);
            }
            catch (Exception e)
            {
                Debug.LogError($"[TableClosed] parse failed: {e.Message}");
            }
        }

        private void LeaveClosedTable(string tableId)
        {
            // A join still waiting on this table would only time out with an error.
            if (_pendingTableId == tableId)
            {
                StopTimeoutCoroutine();
                _waitingForConfirmation = false;
                _pendingTableId = null;
                _convertingInPlace = false;
            }

            if (PokerTableUI.Instance != null)
            {
                PokerTableUI.Instance.SetSpectatorMode(true);
                PokerTableUI.Instance.HideAllThinkingAndTimers();
            }

            ClubSeatFlow.OnWatchedTableClosedAsync(tableId).Forget();
        }

        private int CountOtherPlayers()
        {
            if (GameStateManager.Instance == null || GameStateManager.Instance.Players == null)
                return 0;

            string myId = Auth.AuthManager.Instance.Session.Id;
            int count = 0;
            foreach (var p in GameStateManager.Instance.Players)
                if (p.Id != myId) count++;
            return count;
        }

        /// <summary>
        /// The stack we last held at this table, kept so "+" can buy straight back
        /// in for the same amount instead of asking again.
        ///
        /// Snapshotted from every state_update while seated, because by the time
        /// the seat is actually released — moved_to_spectator, or our own stand-up —
        /// we are already out of players[] and the stack is unreadable.
        /// Zero means we have never been seated here (arrived as an observer).
        /// </summary>
        public int LastSeatStack { get; private set; }

        // The table LastSeatStack belongs to. This singleton outlives the table
        // screen, so without it the stack was reused at any table sat at later.
        private string _lastSeatTableId;

        /// <summary>The stack we last had at <paramref name="tableId"/> during this
        /// visit. 0 for a table we haven't sat at: ask for an amount there.</summary>
        public int LastSeatStackAt(string tableId) =>
            !string.IsNullOrEmpty(tableId) && tableId == _lastSeatTableId ? LastSeatStack : 0;

        /// <summary>The table screen was opened: a new visit, so "+" asks for the
        /// amount. Cleared here rather than on leaving, because after Back the kept
        /// seat's state_updates still arrive and would set it again. A seat we
        /// still hold is read back from the next state_update.</summary>
        public void ForgetSeatStack()
        {
            LastSeatStack = 0;
            _lastSeatTableId = null;
        }

        private void RememberMySeatStack(GameStateUpdatePayload state)
        {
            if (IsSpectator || state?.Players == null)
                return;

            string myId = Auth.AuthManager.Instance.Session.Id;

            foreach (var player in state.Players)
            {
                // Busting is not a buy-in amount to remember: keep the last stack we
                // actually had, so buying back in doesn't try to sit down for zero.
                if (player.Id == myId && player.Chips > 0)
                {
                    LastSeatStack = player.Chips;
                    _lastSeatTableId = state.TableId;
                    return;
                }
            }
        }

        private int GetMyTableChips()
        {
            string myId = Auth.AuthManager.Instance.Session.Id;
            var me = GameStateManager.Instance != null ? GameStateManager.Instance.GetPlayerById(myId) : null;
            return me?.Chips ?? 0;
        }

        private void OnSeatAvailableReceived(string json)
        {
            Debug.Log("[TableJoinHandler] table:seat_available ← " + json);

            try
            {
                var payload = JsonConvert.DeserializeObject<SeatAvailablePayload>(json);

                if (payload == null)
                    return;

                // Club table: the seat is offered, not taken — the waiting-list bar
                // shows the confirm popup and the player decides.
                if (payload.TableId != _watchWaitTableId)
                {
                    if (TableContext.IsClub && IsSpectator)
                        ClubSeatOffered?.Invoke(payload.TableId);
                    return;
                }

                if (!string.IsNullOrEmpty(payload.Message))
                    ToastEvents.Show(payload.Message);

                ConvertSpectatorToSeated();
            }
            catch (Exception e)
            {
                Debug.LogError("[TableJoinHandler] seat_available parse failed: " + e.Message);
            }
        }

        /// <summary>Club table, watching: the server offered us a seat from the
        /// waiting list (table:seat_available). Carries the table id.</summary>
        public static event Action<string> ClubSeatOffered;

        /// <summary>The waiting list changed. The payload shape isn't confirmed
        /// yet, so listeners re-read the list over REST instead of parsing it.</summary>
        public static event Action WaitingListChanged;

        /// <summary>We joined or left the list ourselves (bar or Real Time Result
        /// panel) — tell the other one to re-read it.</summary>
        public static void NotifyWaitingListChanged() => WaitingListChanged?.Invoke();

        /// <summary>table:waiting_list_updated, parsed: the full queue for that table,
        /// in order. Positions and count are filled in here — the event carries
        /// neither, only {tableId, waitingList:[{playerId, username}]}.</summary>
        public static event Action<string, WaitingListResponse> WaitingListReceived;

        private void OnWaitingListUpdatedReceived(string json)
        {
            Debug.Log("[TableJoinHandler] table:waiting_list_updated ← " + json);

            try
            {
                var payload = JsonConvert.DeserializeObject<WaitingListUpdatedPayload>(json);

                if (payload != null && !string.IsNullOrEmpty(payload.TableId))
                {
                    var list = new WaitingListResponse
                    {
                        WaitingList = payload.WaitingList ?? new List<WaitingPlayerData>()
                    };

                    // The array is the queue order; position is 1-based.
                    for (int i = 0; i < list.WaitingList.Count; i++)
                    {
                        if (list.WaitingList[i] != null && list.WaitingList[i].Position <= 0)
                            list.WaitingList[i].Position = i + 1;
                    }

                    list.Count = list.WaitingList.Count;
                    WaitingListReceived?.Invoke(payload.TableId, list);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[TableJoinHandler] waiting_list_updated parse failed: " + e.Message);
            }

            WaitingListChanged?.Invoke();
        }

        private class WaitingListUpdatedPayload
        {
            [JsonProperty("tableId")] public string TableId { get; set; }
            [JsonProperty("waitingList")] public List<WaitingPlayerData> WaitingList { get; set; }
        }

        // A seat opened → run Path A (buy-in + join) to convert spectator → player.
        private void ConvertSpectatorToSeated()
        {
            string tableId = _watchWaitTableId;
            int buyIn = _watchWaitBuyIn;

            // Clear first so a duplicate seat_available can't double-convert.
            _watchWaitTableId = null;

            TakeSeatAsync(tableId, buyIn).Forget();
        }

        /// <summary>
        /// Spectator → seated: the REST join already gave us the seat, but the first
        /// state_update showing it only comes after the socket reconnects and re-joins,
        /// which left the screen on spectator view / "waiting for players" for a few
        /// seconds. Draw our seat into the last snapshot now; the real state_update
        /// replaces it as normal.
        /// </summary>
        private void ShowMySeatNow(int seat, int chips)
        {
            var state = GameStateManager.Instance != null ? GameStateManager.Instance.CurrentState : null;
            var session = Auth.AuthManager.Instance != null ? Auth.AuthManager.Instance.Session : null;

            if (state == null || session == null || seat < 0)
                return;

            if (state.Players == null)
                state.Players = new List<GamePlayer>();

            if (state.Players.Exists(p => p.Id == session.Id))
                return;

            state.Players.Add(new GamePlayer
            {
                Id = session.Id,
                Username = session.Username,
                Chips = chips,
                Seat = seat,
            });

            // Re-apply so GameStateManager.Players (seat checks, overlay) sees us too.
            GameStateManager.Instance.SetFullState(state);

            IsSpectator = false;

            if (PokerTableUI.Instance != null)
            {
                PokerTableUI.Instance.SetSpectatorMode(false);
                PokerTableUI.Instance.RenderFullTable(state);
            }
        }

        /// <summary>
        /// Buy in and take a seat while already watching this table, without a scene
        /// reload. Used by the watch &amp; wait queue and by the club flow, where the
        /// player enters as an observer and chooses the buy-in inside GameTable.
        /// </summary>
        public void TakeSeat(string tableId, int buyIn) =>
            TakeSeatAsync(tableId, buyIn).Forget();

        /// <summary>Awaitable form. Throws on failure so a caller with its own error
        /// UI (the club buy-in popup) can stay open and show it.
        ///
        /// <paramref name="confirmTable"/> runs after the REST seat and before the
        /// socket join. It returns null to stay, or another table id to move to —
        /// the club flow uses it for CP-205, where our freshly created table lost
        /// the link race: leave it (refund) and seat at the winner instead.</summary>
        /// <param name="toastIfClosed">False when the caller handles a closed table
        /// itself, so the player isn't shown an error for something it recovers.</param>
        public async UniTask TakeSeatAsync(string tableId, int buyIn,
                                           Func<UniTask<string>> confirmTable = null,
                                           bool toastIfClosed = true)
        {
            if (string.IsNullOrEmpty(tableId))
                return;

            // One request at a time — a second tap would buy in again and file a
            // second request while the first is still with the host.
            // A request left over from another table is dead to us here — drop it.
            // So is one past the server's timeout whose resolved event never came.
            if ((IsAwaitingBuyInApproval && _pendingBuyInTableId != tableId) || PendingBuyInExpired)
                ClearPendingBuyIn();

            if (IsAwaitingBuyInApproval)
            {
                Core.ToastEvents.Show(GameMessages.BuyInAuthRequesting);
                return;
            }

            string movedTo = null;

            try
            {
                // Club seats are funded from club chips — the id is what selects that
                // source on the buy-in, and it's null on lobby tables. The seat call
                // below takes no clubId: the chips are already spent by then.
                string clubId = TableContext.ClubId;

                // Already seated here (G016) is a success: join the socket and the
                // server's state_update brings back our real seat and stack.
                Auth.SeatResult seat =
                    await Auth.AuthManager.Instance.BuyInAndJoinAsync(tableId, buyIn, clubId);

                JoinTableResponse joined = seat.Joined;

                // Auth-Buyin is on: the server filed a request for the host instead
                // of seating us. Stay a spectator — joining the socket as a
                // player here is exactly what let members skip the approval.
                if (joined != null && joined.pendingApproval)
                {
                    BeginAwaitingBuyInApproval(tableId, joined.requestId,
                        joined.amount > 0 ? joined.amount : buyIn,
                        joined.clubId, joined.clubTableId);
                    return;
                }

                // Moving tables means /leave on this one — never with a seat we
                // already held, that would stand us up.
                if (confirmTable != null && !seat.AlreadySeated)
                    movedTo = await confirmTable();

                if (!string.IsNullOrEmpty(movedTo) && movedTo != tableId)
                {
                    // Don't touch the socket for a table we're abandoning. The leave
                    // returns the buy-in to club chips — without it the chips stay
                    // stuck on a table nobody will ever reach, so it must not fail
                    // silently.
                    await LeaveAbandonedTableAsync(tableId);
                }
                else
                {
                    movedTo = null;

                    // The seat is ours now — draw it before the socket round trip.
                    // Already seated: our existing stack, not the amount just typed.
                    if (seat.AlreadySeated)
                    {
                        if (seat.Seat >= 0 && seat.TableChips > 0)
                            ShowMySeatNow(seat.Seat, seat.TableChips);
                    }
                    else if (joined != null)
                    {
                        ShowMySeatNow(joined.seat, buyIn);
                    }
                }

                if (movedTo == null)
                {
                    // The socket was authenticated as a spectator — close it so the
                    // re-join handshakes fresh as a seated player. JoinTable sees the
                    // socket down and reconnects, then emits join_table (isSpectator:false).
                    if (SocketManager.Instance != null && SocketManager.Instance.IsConnected)
                        SocketManager.Instance.Disconnect();

                    // Already in GameTable — render the seated state in place, no reload.
                    _convertingInPlace = true;
                    JoinTable(tableId, isSpectator: false);
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[TableJoinHandler] Seat conversion failed: " + e.Message);
                if (toastIfClosed || !TakeSeatFlow.IsTableClosed(e))
                    Core.ToastEvents.Show(Auth.AuthManager.IsBuyInFailure(e)
                        ? PlayerError.Text(e)
                        : GameMessages.TakeSeatFailed(PlayerError.Text(e)));
                throw;
            }

            if (movedTo != null)
            {
                Core.ToastEvents.Show(GameMessages.JoiningExistingClubTable);

                // Same path as joining a club table that's already running: buy-in,
                // join, socket. Handles (and toasts) its own failure.
                await TakeSeatAsync(movedTo, buyIn);
            }
        }

        // ── Buy-in authorization (player side) ────────────────────────────

        /// The request we're waiting on the host for; null when none.
        private string _pendingBuyInRequestId;
        private string _pendingBuyInTableId;
        private int _pendingBuyInAmount;

        /// Ids the cancel call needs, from the same join response as the request
        /// id. TableContext is the fallback if the server left them out.
        private string _pendingBuyInClubId;
        private string _pendingBuyInClubTableId;

        /// Last time this device already told the player about a refund (leaving
        /// the table). The matching club:buyin_resolved "cancelled"
        /// follows a moment later — skip it rather than say the same thing twice.
        private static float _refundShownAt = -100f;
        private const float REFUND_TOAST_DEDUPE_SECONDS = 5f;

        public static void NoteRefundShown() => _refundShownAt = Time.realtimeSinceStartup;

        private static bool RefundRecentlyShown =>
            Time.realtimeSinceStartup - _refundShownAt < REFUND_TOAST_DEDUPE_SECONDS;

        /// <summary>
        /// club:buyin_resolved {clubId, playerId, requestId, action, reason,
        /// amountReturned, seatNumber, tableId} — a buy-in request was approved,
        /// rejected, or cancelled (expired / player cancelled / left / dropped,
        /// chips refunded). Broadcast to the whole club, so filtered to our own
        /// playerId. Approval has already seated the player server-side
        /// (seatNumber), so the client only re-joins the socket as a player.
        /// </summary>
        private void OnBuyInResolvedReceived(string json)
        {
            try
            {
                var payload = Newtonsoft.Json.Linq.JObject.Parse(json);

                string playerId  = payload["playerId"]?.ToString();
                string requestId = payload["requestId"]?.ToString();
                string action    = payload["action"]?.ToString();
                string clubId    = payload["clubId"]?.ToString();
                string tableId   = payload["tableId"]?.ToString();
                int    seat      = (int?)payload["seatNumber"] ?? -1;

                // Only ours.
                string myId = Auth.AuthManager.Instance?.Session?.Id;
                if (string.IsNullOrEmpty(playerId) || playerId != myId)
                    return;

                Debug.Log($"[BuyInAuth] resolved ← action={action} request={requestId} seat={seat}");

                if (string.Equals(action, "approved", StringComparison.OrdinalIgnoreCase))
                    OnBuyInApproved(requestId, seat, tableId);
                else if (string.Equals(action, "rejected", StringComparison.OrdinalIgnoreCase))
                    OnBuyInRejected(requestId, clubId, tableId);
                else if (string.Equals(action, "cancelled", StringComparison.OrdinalIgnoreCase))
                    OnBuyInCancelled(requestId, payload["reason"]?.ToString(), clubId, tableId);
            }
            catch (Exception e)
            {
                Debug.LogError($"[BuyInAuth] buyin_resolved parse failed: {e.Message}");
            }
        }

        /// The server drops an unanswered request after 5 minutes. A little past
        /// that, stop waiting locally too: if the resolved event was missed
        /// (reconnect, app in background) the "+" seats would otherwise stay
        /// locked for good.
        private const float PENDING_BUYIN_MAX_SECONDS = 5.5f * 60f;
        private float _pendingBuyInSince;

        /// True while our buy-in request sits with the host.
        public bool IsAwaitingBuyInApproval =>
            !string.IsNullOrEmpty(_pendingBuyInRequestId) && !PendingBuyInExpired;

        private bool PendingBuyInExpired =>
            !string.IsNullOrEmpty(_pendingBuyInRequestId) &&
            Time.realtimeSinceStartup - _pendingBuyInSince > PENDING_BUYIN_MAX_SECONDS;

        /// <summary>
        /// Whether a resolved event is about our pending request. There is only
        /// ever one, and the event is already filtered to our playerId, so a match
        /// on the table is enough when the request id doesn't line up — otherwise a
        /// reject in a different id form showed its toast but left "+" locked.
        /// </summary>
        private bool IsOurPendingRequest(string requestId, string tableId) =>
            IsAwaitingBuyInApproval &&
            (string.IsNullOrEmpty(requestId) ||
             requestId == _pendingBuyInRequestId ||
             (!string.IsNullOrEmpty(tableId) && tableId == _pendingBuyInTableId));

        private void BeginAwaitingBuyInApproval(string tableId, string requestId, int amount,
                                                string clubId, string clubTableId)
        {
            _pendingBuyInTableId = tableId;
            _pendingBuyInRequestId = requestId;
            _pendingBuyInAmount = amount;
            _pendingBuyInClubId = clubId;
            _pendingBuyInClubTableId = clubTableId;
            _pendingBuyInSince = Time.realtimeSinceStartup;

            Debug.Log($"[BuyInAuth] Pending host approval | table={tableId} " +
                      $"request={requestId} amount={amount}");

            // A banner, not a toast: it has to stay up until the host decides.
            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetBuyInPending(true);
        }

        /// <summary>
        /// The host approved our request, which seats us on the server. Seat as a
        /// player the same way an unrestricted buy-in does: drop the spectator
        /// socket and re-join seated.
        /// </summary>
        public void OnBuyInApproved(string requestId, int seat = -1, string eventTableId = null)
        {
            if (!IsOurPendingRequest(requestId, eventTableId))
                return;

            string tableId = _pendingBuyInTableId;
            int amount = _pendingBuyInAmount;
            ClearPendingBuyIn();

            Core.ToastEvents.Show(GameMessages.BuyInAuthAccepted);

            // The seat is ours now — draw it before the socket round trip.
            if (seat >= 0)
                ShowMySeatNow(seat, amount);

            // The server already seated us, so this is just player:join_table
            // {isSpectator:false} on the socket we have — no reconnect. Dropping
            // the socket would also drop the player notification room for a
            // moment, and club events sent in that gap would be lost. If the
            // socket is down, JoinTable reconnects and emits once authenticated.
            _convertingInPlace = true;
            JoinTable(tableId, isSpectator: false);
        }

        /// <summary>
        /// The host rejected our request. The server returns the held buy-in, so
        /// just stay watching and say so.
        /// </summary>
        /// <summary>
        /// The host turned our request down. Always tell the player — the event is
        /// already filtered to our playerId. It used to require this device to
        /// still hold the pending request, so after leaving the table or reopening
        /// the app the rejection was dropped and the player never heard (CP-462).
        /// The chips (amountReturned) are already refunded server-side; we stay
        /// watching as a spectator, which is where a pending request leaves us.
        /// </summary>
        public void OnBuyInRejected(string requestId, string clubId = null, string tableId = null)
        {
            if (IsOurPendingRequest(requestId, tableId))
                ClearPendingBuyIn();

            Debug.Log($"[BuyInAuth] rejected | request={requestId} table={tableId} " +
                      $"stillPending={IsAwaitingBuyInApproval}");

            Core.ToastEvents.Show(GameMessages.BuyInAuthRejected);

            string walletClub = !string.IsNullOrEmpty(clubId) ? clubId
                              : (TableContext.IsClub ? TableContext.ClubId : null);
            if (!string.IsNullOrEmpty(walletClub))
                Auth.ClubWallet.RefreshAsync(walletClub).Forget();
        }

        /// <summary>
        /// The request was withdrawn and its chips refunded — by the server
        /// (expired after 5 min), because we left the table, or because we
        /// dropped off. Never "Host rejected": the host didn't decide anything.
        /// There's no Cancel button (matches the reference game) — the server
        /// times requests out on its own.
        /// </summary>
        public void OnBuyInCancelled(string requestId, string reason, string clubId = null,
                                     string tableId = null)
        {
            if (IsOurPendingRequest(requestId, tableId))
                ClearPendingBuyIn();

            // Cancelled by leaving the table — via /leave or our own /cancel on
            // Exit / Back. Same product call for both: no toast.
            bool muted = (reason == "left_before_approval" || reason == "player_cancelled") &&
                         !LeaveTableHandler.ShowLeftBeforeApprovalToast;
            if (!RefundRecentlyShown && !muted)
                Core.ToastEvents.Show(GameMessages.BuyInAuthCancelled(reason));

            string walletClub = !string.IsNullOrEmpty(clubId) ? clubId
                              : (TableContext.IsClub ? TableContext.ClubId : null);
            if (!string.IsNullOrEmpty(walletClub))
                Auth.ClubWallet.RefreshAsync(walletClub).Forget();
        }

        /// <summary>
        /// Walking away from the table (Exit or Back) while a buy-in request is
        /// still with the host: withdraw it so the host isn't left approving a
        /// player who's gone, and the held chips come back. No confirm — leaving
        /// is the answer. Fire-and-forget; the ids are read now because the
        /// caller clears the table context right after. A failed cancel is only
        /// logged: the server still drops the request on /leave or after 5 min.
        /// </summary>
        public void CancelPendingBuyIn()
        {
            string requestId = IsAwaitingBuyInApproval ? _pendingBuyInRequestId : null;
            string clubId    = !string.IsNullOrEmpty(_pendingBuyInClubId)
                             ? _pendingBuyInClubId : TableContext.ClubId;
            string rowId     = !string.IsNullOrEmpty(_pendingBuyInClubTableId)
                             ? _pendingBuyInClubTableId : TableContext.Info?.ClubTableRowId;

            ClearPendingBuyIn();

            if (string.IsNullOrEmpty(requestId))
                return;

            if (string.IsNullOrEmpty(clubId) || string.IsNullOrEmpty(rowId))
            {
                Debug.LogWarning($"[BuyInAuth] Can't cancel request {requestId}: " +
                                 $"club={clubId} row={rowId}");
                return;
            }

            CancelOnServerAsync(clubId, rowId, requestId).Forget();
        }

        private static async UniTaskVoid CancelOnServerAsync(string clubId, string rowId, string requestId)
        {
            try
            {
                await Auth.AuthManager.Instance.CancelBuyInRequestAsync(clubId, rowId, requestId);
                Debug.Log($"[BuyInAuth] Request {requestId} cancelled on leaving the table");
            }
            catch (Exception e)
            {
                // Already resolved (host answered, or /leave cancelled it first) lands
                // here too — nothing left to do either way.
                Debug.LogWarning($"[BuyInAuth] Cancel request {requestId} failed: {e.Message}");
            }
        }

        /// <summary>Forget the pending request and take the banner down. Public so
        /// leaving the table can drop it too — otherwise the next visit would still
        /// think a request is out.</summary>
        public void ClearPendingBuyIn()
        {
            // Raw field, not IsAwaitingBuyInApproval: an expired request still has
            // its banner up and must take it down.
            bool had = !string.IsNullOrEmpty(_pendingBuyInRequestId);

            _pendingBuyInRequestId = null;
            _pendingBuyInTableId = null;
            _pendingBuyInAmount = 0;
            _pendingBuyInClubId = null;
            _pendingBuyInClubTableId = null;

            if (had && PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetBuyInPending(false);
        }

        /// <summary>
        /// POST /leave on a table we're walking away from before ever joining its
        /// socket (CP-205). One retry; a second failure throws so the caller shows
        /// it rather than leaving the buy-in stranded.
        /// </summary>
        private static async UniTask LeaveAbandonedTableAsync(string tableId)
        {
            try
            {
                await Auth.AuthManager.Instance.LeaveTableAsync(tableId);
            }
            catch (Exception first)
            {
                Debug.LogWarning($"[TableJoinHandler] /leave {tableId} failed, retrying: {first.Message}");
                await UniTask.Delay(1000);
                await Auth.AuthManager.Instance.LeaveTableAsync(tableId);
            }
        }

        /// <summary>
        /// Manual full state re-sync
        /// </summary>
        public void RequestState()
        {
            if (SocketManager.Instance == null)
            {
                Debug.LogError("[StateSync] SocketManager null");
                return;
            }

            if (!SocketManager.Instance.IsConnected)
            {
                Debug.LogError("[StateSync] Socket disconnected");
                OnStateSyncFailed?.Invoke("Socket disconnected");
                return;
            }

            string tableId = SocketManager.Instance.CurrentTableId;

            if (string.IsNullOrEmpty(tableId))
            {
                Debug.LogError("[StateSync] No current table");
                OnStateSyncFailed?.Invoke("No active table");
                return;
            }

            EmitRequestState(tableId);
        }

        #endregion

        #region Authentication

        private void OnSocketAuthenticated(SocketAuthenticatedPayload payload)
        {
            Debug.Log($"[TableJoinHandler] Authenticated: {payload.Username}");

            // subscribe once
            SocketManager.Instance.On(EVENT_STATE_UPDATE, OnStateUpdateReceived);
            SocketManager.Instance.On(EVENT_GAME_ERROR, OnGameErrorReceived);

            // NEW
            SocketManager.Instance.On(EVENT_YOUR_CARDS, ForShownTable(OnYourCardsReceived));
            SocketManager.Instance.On(EVENT_COMMUNITY_CARDS, ForShownTable(OnCommunityCardsReceived));
            SocketManager.Instance.On(EVENT_YOUR_TURN, ForShownTable(OnYourTurnReceived));
            SocketManager.Instance.On(EVENT_TIMER_TICK, ForShownTable(OnTimerTickReceived));
            SocketManager.Instance.On(EVENT_TIMER_START, ForShownTable(OnTimerStartReceived));
            SocketManager.Instance.On(EVENT_PLAYER_ACTED, ForShownTable(OnPlayerActedReceived));
            SocketManager.Instance.On(EVENT_GAME_ROUND_END, ForShownTable(OnRoundEndReceived));
            SocketManager.Instance.On("game:run_it_prompt", ForShownTable(OnRunItPromptReceived));
            SocketManager.Instance.On("game:run_it_waiting", ForShownTable(OnRunItWaitingReceived));
            SocketManager.Instance.On("game:run_it_resolved", ForShownTable(OnRunItResolvedReceived));
            SocketManager.Instance.On("game:multi_runout_start", ForShownTable(OnRunItStartReceived));
            SocketManager.Instance.On("game:multi_runout_board", ForShownTable(OnRunItBoardReceived));

            SocketManager.Instance.On(EVENT_GAME_POT_UPDATE, ForShownTable(OnPotUpdateReceived));
            SocketManager.Instance.On(EVENT_SIDE_POT_RESULTS, ForShownTable(OnSidePotResultsReceived));
            SocketManager.Instance.On(EVENT_PLAYER_BUSTED, ForShownTable(OnPlayerBustedReceived));
            SocketManager.Instance.On(EVENT_GAME_DEALER_MOVED, ForShownTable(OnDealerMovedReceived));
            SocketManager.Instance.On(EVENT_PLAYER_JOINED, ForShownTable(OnPlayerJoinedReceived));
            SocketManager.Instance.On(EVENT_PLAYER_LEFT, ForShownTable(OnPlayerLeftReceived));
            SocketManager.Instance.On(EVENT_PLAYER_DISCONNECTED, ForShownTable(OnPlayerDisconnectedReceived));
            SocketManager.Instance.On(EVENT_PLAYER_RECONNECTED, ForShownTable(OnPlayerReconnectedReceived));
            SocketManager.Instance.On(EVENT_GAME_PAUSED, ForShownTable(OnGamePausedReceived));
            SocketManager.Instance.On(EVENT_GAME_RESUMED, ForShownTable(OnGameResumedReceived));
            SocketManager.Instance.On(EVENT_PLAYER_SITTING_OUT, ForShownTable(OnPlayerSittingOutReceived));
            SocketManager.Instance.On(EVENT_PLAYER_CAME_BACK, ForShownTable(OnPlayerCameBackReceived));
            SocketManager.Instance.On(EVENT_GAME_CHAT, ForShownTable(OnGameChatReceived));
            SocketManager.Instance.On(EVENT_TIME_BANK, ForShownTable(OnTimeBankActivated));
            SocketManager.Instance.On(EVENT_SEAT_AVAILABLE, ForShownTable(OnSeatAvailableReceived));
            SocketManager.Instance.On(EVENT_WAITING_LIST_UPDATED, ForShownTable(OnWaitingListUpdatedReceived));
            SocketManager.Instance.On(EVENT_STAND_UP_ACK, OnStandUpAckReceived);
            SocketManager.Instance.On(EVENT_LEAVE_NEXT_BB_ACK, OnLeaveNextBBAckReceived);
            SocketManager.Instance.On(EVENT_BUYIN_RESOLVED, OnBuyInResolvedReceived);
            SocketManager.Instance.On(EVENT_MOVED_TO_SPECTATOR, OnMovedToSpectatorReceived);
            SocketManager.Instance.On(EVENT_TABLE_CLOSED, OnTableClosedReceived);
            SocketManager.Instance.On(EVENT_STRADDLE_ACK, OnStraddleAckReceived);
            SocketManager.Instance.On(EVENT_JACKPOT_TRIGGERED, ForShownTable(OnJackpotTriggeredReceived));
            SocketManager.Instance.On(EVENT_MANUAL_TOP_UP, ForShownTable(OnManualTopUpReceived));
            // Auto rebuy / withdraw acks. Registered here so the settings stay in
            // step with the server even when no popup is open.
            AutoConfigClient.EnsureListening();

            if (string.IsNullOrEmpty(_pendingTableId))
            {
                // Re-authentication after a reconnect — the original join already
                // happened, so there's no pending join to emit. Pull a fresh
                // snapshot instead: without it the Come Back button, seat badges
                // and sit-out flags stay frozen at whatever they were when the
                // connection dropped, and the player has no way back into play.
                if (SocketManager.Instance != null &&
                    !string.IsNullOrEmpty(SocketManager.Instance.CurrentTableId))
                {
                    Debug.Log("[TableJoinHandler] Re-authenticated at table — requesting fresh state.");
                    RequestState();
                }

                return;
            }

            EmitJoinTable(_pendingTableId);
        }

        #endregion

        #region Join Table

        private void EmitJoinTable(string tableId)
        {
            if (_waitingForConfirmation)
            {
                Debug.LogWarning("[TableJoinHandler] Already waiting");
                return;
            }

            _waitingForConfirmation = true;

            // Fresh table, fresh life — this singleton survives the scene swap, so
            // a bust at the last table would otherwise block the exit at this one.
            _bustedHandled = false;

            var payload = new PlayerJoinTablePayload
            {
                TableId = tableId,
                PlayerId = GetCurrentPlayerId(),
                IsSpectator = _pendingIsSpectator
            };

            // Current role reflects this join (seated player vs observer).
            IsSpectator = _pendingIsSpectator;
            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetSpectatorMode(IsSpectator);

            Debug.Log($"[TableJoinHandler] Emit join_table: {tableId} (spectator: {_pendingIsSpectator})");

            SocketManager.Instance.Emit(EVENT_JOIN_TABLE, payload);

            StopTimeoutCoroutine();
            _timeoutCoroutine = StartCoroutine(JoinTimeoutCoroutine());
        }

        /// <summary>
        /// The server's player list decides whether we're seated, not the role we
        /// asked for. Club entry joins as a spectator unless this device remembers
        /// a held seat, and that record is device-side: seated from another device,
        /// or after the app was killed, it's missing. The server kept us seated and
        /// dealt us in, while the screen showed the Spectator badge and "+" next to
        /// our own action buttons.
        ///
        /// Only spectator → seated. A stand-up still lists us (standingUp) until
        /// moved_to_spectator arrives, so that window is left alone.
        /// </summary>
        private void ReconcileSeatedFromState(GameStateUpdatePayload state)
        {
            if (!IsSpectator || IsStoodUp || _standUpSentToServer || state?.Players == null)
                return;

            string myId = GetCurrentPlayerId();
            GamePlayer me = state.Players.Find(p => p != null && p.Id == myId);

            if (me == null || me.StandingUp)
                return;

            Debug.LogWarning($"[TableJoinHandler] Joined {state.TableId} as spectator but the " +
                             $"server has us seated at seat {me.Seat} — switching to seated.");

            IsSpectator = false;

            if (TableContext.IsClub)
                HeldClubSeat.Remember(state.TableId);

            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.SetSpectatorMode(false);
        }

        private void OnStateUpdateReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] state_update: {json}");

            try
            {
                var state = JsonConvert.DeserializeObject<GameStateUpdatePayload>(json);

                if (state == null)
                {
                    Debug.LogError("[StateUpdate] state null");
                    return;
                }

                if (IsForAnotherTable(state.TableId))
                {
                    Debug.Log($"[StateUpdate] Ignoring state for table {state.TableId} — " +
                              $"showing {(string.IsNullOrEmpty(TableContext.TableId) ? "<unseated club table>" : TableContext.TableId)}.");
                    return;
                }

                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.SetFullState(state);
                }

                if (SocketManager.Instance != null)
                {
                    SocketManager.Instance.SetCurrentTable(state.TableId);
                }
                currentGameState = state;
                _voluntaryStraddleAvailable = state.VoluntaryStraddle && !state.StraddleEnabled;

                // Before the join handling below, so the seat gets remembered and a
                // scene load starts in the right role.
                ReconcileSeatedFromState(state);

                if (_waitingForConfirmation)
                {
                    StopTimeoutCoroutine();
                    _waitingForConfirmation = false;
                    _pendingTableId = null;

                    // Seated and the game is live — now the auto-rebuy rule chosen
                    // at buy-in time can go to the server.
                    AutoConfigClient.FlushPending();

                    if (IsRejoiningHeldSeat)
                        ResolveHeldSeatRejoin(state);

                    // Remember a club seat, so coming back after Back skips the
                    // buy-in popup (buying in again would fail: already seated).
                    if (!IsSpectator && TableContext.IsClub &&
                        state.Players != null &&
                        state.Players.Exists(p => p != null && p.Id == GetCurrentPlayerId()))
                    {
                        HeldClubSeat.Remember(state.TableId);
                    }

                    if (_convertingInPlace)
                    {
                        // Spectator → seated while already in GameTable: don't reload
                        // the scene, just fall through and render the new state in place.
                        _convertingInPlace = false;
                    }
                    else
                    {
                        OnTableJoined?.Invoke(state);

                        if (GameSceneManager.Instance != null)
                            GameSceneManager.Instance.LoadScene(SCENE_GAME_TABLE);
                        else
                            Debug.LogError("[StateUpdate] GameSceneManager.Instance is null");

                        return;
                    }
                }
                RememberMySeatStack(state);

                bool newHand = state.RoundNumber != lastRoundNumber;

                if (newHand)
                {
                    lastRoundNumber = state.RoundNumber;
                    EndHandOver();

                    if (RunIt_MultipleTimesHandler.Instance != null)
                        RunIt_MultipleTimesHandler.Instance.ResetForNewHand();

                    if (PokerTableUI.Instance != null)
                    {
                        PokerTableUI.Instance.ClearAllPlayerActions();
                        PokerTableUI.Instance.EndCardRevealForAllSeats();
                    }

                    if (CommunityCardsUI.Instance != null)
                        CommunityCardsUI.Instance.ClearBoard();
                }
                if (PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.RenderFullTable(state);
                    PokerTableUI.Instance.SetGameStatus(Loc.Get("round_status",
                        ("n", state.RoundNumber), ("state", StreetName(state.GameState))));
                    PokerTableUI.Instance.UpdateDealerButton(state.DealerSeat ?? -1);
                    PokerTableUI.Instance.UpdateBombPot(state.BombPot, state.BombPotAmount);
                    // Set blinds from the state itself (state_update carries them) —
                    // ReapplyBlindIndicators alone keeps stale -1 until a dealer_moved.
                    PokerTableUI.Instance.UpdateBlindIndicators(state.SmallBlindSeat ?? -1, state.BigBlindSeat ?? -1);
                    PokerTableUI.Instance.UpdateStraddleIndicator(state.StraddleSeat ?? -1);
                    RefreshStraddleButton();
                    PokerTableUI.Instance.UpdateAnte(state.Ante);
                    if (!string.IsNullOrEmpty(state.CurrentTurnPlayerId))
                    {
                        if (TurnManager.Instance == null || !TurnManager.Instance.IsMyTurn)
                        {
                            // The table's own turn time, not a fixed 30s — a
                            // 15s table showed opponents a 30s ring that ran
                            // out half-way.
                           /* PokerTableUI.Instance.ShowThinkingAndTimer(
                                state.CurrentTurnPlayerId,
                                TableContext.TurnSeconds,
                                state.RoundNumber
                            );*/
                        }
                    }
                    else
                    {
                        PokerTableUI.Instance.HideAllThinkingAndTimers();
                    }


                    if (state.RoundNumber != lastRoundNumber)
                    {
                        lastRoundNumber = state.RoundNumber;

                        if (PokerTableUI.Instance != null)
                        {
                            PokerTableUI.Instance.ClearAllPlayerActions();

                            // Release the showdown-reveal guard so opponents get
                            // fresh card backs, and drop last hand's highlight.
                            PokerTableUI.Instance.EndCardRevealForAllSeats();
                        }

                        if (CommunityCardsUI.Instance != null)
                            CommunityCardsUI.Instance.ClearBoard();
                    }

                    // First snapshot after a reconnect: rebuild the board from it.
                    // Uses the same call game:community_cards does, so there's no
                    // second rendering path to keep working. Skipped entirely when
                    // there are no cards, which is what made this unsafe before.
                    if (PokerTableUI.Instance.NeedsBoardResync)
                    {
                        PokerTableUI.Instance.ConsumeBoardResync();

                        // With nobody seated the board in this snapshot belongs to the
                        // last hand played here, not to a game we're in — rebuilding
                        // from it deals five cards onto an empty table.
                        if (newHand && CommunityCardsUI.Instance != null && state.Players != null &&
                            state.Players.Count > 0 && state.CommunityCards != null && state.CommunityCards.Count > 0)
                        {
                            CommunityCardsUI.Instance.ShowCommunityCards(state.CommunityCards,
                                state.GameState);
                        }
                    }

                    PokerTableUI.Instance.UpdateMainPot(state.Pot);

                    SyncSitOutLifecycleUI(state);
                    FlushInactivityToasts(state);

                    // A finished hand nobody can follow: put the table back to idle
                    // (only once the result has had its time on screen).
                    TryClearFinishedHand(state);

                    HandHistoryManager.Instance
   .StartNewHand(state);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"state_update failed: {e}");
            }
        }
        /// <summary>
        /// A snapshot for a table other than the one this screen is about.
        ///
        /// Seated at table A and opening table B (the server then refuses B's
        /// buy-in with G023): the socket is still in A's room, so A's state
        /// updates keep arriving — and B's screen drew A's seats and players.
        ///
        /// While joining, only the table being joined counts; otherwise A's
        /// next update would pass as the join confirmation for B. On the
        /// GameTable screen, only the table it shows counts — an unseated club
        /// table (no lobby table yet) shows none. Off the table screen nothing
        /// is drawn, so the seat we still hold keeps its state current.
        /// </summary>
        private bool IsForAnotherTable(string stateTableId)
        {
            if (string.IsNullOrEmpty(stateTableId))
                return false;

            if (_waitingForConfirmation && !string.IsNullOrEmpty(_pendingTableId))
                return stateTableId != _pendingTableId;

            if (PokerTableUI.Instance == null)
                return false;

            // Cold start / no entry screen: nothing says which table this is, so
            // trust the server rather than blank a reconnect.
            if (!TableContext.HasEntry)
                return false;

            return stateTableId != TableContext.TableId;
        }

        /// <summary>
        /// Wraps a table-room event handler (cards, actions, timers, joins/leaves…).
        /// Those payloads mostly carry no tableId, so the guard is the socket's
        /// room: while the table screen shows a different table than the one the
        /// socket is in, the event belongs to that other table and is dropped.
        /// </summary>
        private Action<string> ForShownTable(Action<string> handler)
        {
            // Same wrapper every time for the same handler: registration repeats on
            // every socket authenticate, and SocketManager.On flags a different
            // delegate target for an event as a second owner (logs an error).
            if (_shownTableWrappers.TryGetValue(handler, out Action<string> wrapped))
                return wrapped;

            wrapped = json =>
            {
                if (IsInAnotherTablesRoom())
                    return;

                handler(json);
            };
            _shownTableWrappers[handler] = wrapped;
            return wrapped;
        }

        private readonly Dictionary<Action<string>, Action<string>> _shownTableWrappers =
            new Dictionary<Action<string>, Action<string>>();

        private static bool IsInAnotherTablesRoom()
        {
            if (PokerTableUI.Instance == null || !TableContext.HasEntry)
                return false;

            string room = SocketManager.Instance != null
                ? SocketManager.Instance.CurrentTableId
                : null;

            // No room yet (first snapshot still on its way) — nothing to compare.
            if (string.IsNullOrEmpty(room))
                return false;

            return room != TableContext.TableId;
        }

        /// <summary>
        /// Reconcile the disconnect / sit-out UI against the state snapshot. The
        /// broadcasts (player_disconnected, player_sitting_out, player_came_back)
        /// are best-effort notifications — this is what keeps the table honest if
        /// one is missed, and it's the only path that runs on a fresh join or a
        /// reconnect into an already-running hand.
        /// </summary>
        private void SyncSitOutLifecycleUI(GameStateUpdatePayload state)
        {
            if (state?.Players == null || PokerTableUI.Instance == null)
                return;

            string myId = AuthManager.Instance.Session.Id;
            bool anyoneDisconnected = false;

            foreach (var player in state.Players)
            {
                if (player.Disconnected)
                    anyoneDisconnected = true;

                if (player.Id != myId)
                    continue;

                // My own sit-out state drives the Come Back button. The server is
                // the authority — a missed player_came_back would otherwise leave
                // the button stuck on (or off, which strands me sitting out).
                if (PokerTableUI.Instance.ComeBackButton != null)
                    PokerTableUI.Instance.ComeBackButton.gameObject
                        .SetActive(player.SittingOut);

                // sitOutHandsRemaining is now set for EVERY sit-out, voluntary or
                // drop-caused — the seat is held for 3 hands either way — so it no
                // longer tells the two apart and the label is the same for both.
                PokerTableUI.Instance.SetComeBackLabel();

                if (player.SittingOut && TurnManager.Instance != null)
                    TurnManager.Instance.DisableAllActions();

                // The server confirming our stand-up (or one raised from this
                // player's other device). Only ever turns the flag ON: a snapshot
                // that crossed with our own player:stand_up still says false, and an
                // older server doesn't send the field at all — clearing it from here
                // would cancel a stand-up nobody asked to cancel. It is cleared by
                // the ack, by moved_to_spectator, or by the player.
                if (player.StandingUp)
                    IsStoodUp = true;

                // Leave-after-BB: the server is the authority, both ways — this is
                // what brings the switch back after a reconnect or cold start. Not
                // while our own toggle is unacknowledged, since a snapshot that
                // crossed with it still carries the old value.
                if (player.LeavingNextBB.HasValue && !_leaveNextBBAwaitingAck)
                    ApplyLeaveNextBB(player.LeavingNextBB.Value);
            }

            ExitIfSpectatingAnEmptyTable(state);
        }

        // True once a snapshot has shown at least one seated player. A club table is
        // created before anyone sits at it, so a spectator can legitimately arrive at
        // an empty one — bouncing them on that first snapshot would throw them out of
        // a table that is about to fill.
        private bool _sawSeatedPlayers;

        /// <summary>
        /// Watching a table everyone has left. The player_left handler covers the
        /// case where the last player exits, but a seat can also empty without that
        /// event: busting and sit-out expiry move the player to spectator, they
        /// don't make them leave. Then the only sign is players[] arriving empty.
        /// </summary>
        private void ExitIfSpectatingAnEmptyTable(GameStateUpdatePayload state)
        {
            if (state?.Players == null)
                return;

            if (state.Players.Count > 0)
            {
                _sawSeatedPlayers = true;
                return;
            }

            if (!LEAVE_WHEN_TABLE_EMPTIES || !IsSpectator || !_sawSeatedPlayers)
                return;

            _sawSeatedPlayers = false;

            Debug.Log("[Spectate] Table empty in state_update — leaving.");
            ToastEvents.Show(EMPTY_TABLE_MESSAGE);

            LeaveEmptyTableAsSpectator().Forget();
        }

        // A drop the server detects late — often only when the player reconnects —
        // arrives as player_disconnected and player_reconnected almost together.
        // Announcing immediately gives the observer "lost connection" followed by
        // "reconnected" for something they never saw break, or a lone "reconnected"
        // out of nowhere. Hold the first toast briefly and drop both if the player
        // is already back.
        private const float DISCONNECT_TOAST_DELAY_SECONDS = 2f;

        private readonly Dictionary<string, Coroutine> disconnectToastPending =
            new Dictionary<string, Coroutine>();
        private readonly HashSet<string> disconnectToastShown = new HashSet<string>();

        private void QueueDisconnectToast(string playerId, string username)
        {
            if (string.IsNullOrEmpty(playerId))
                return;

            if (disconnectToastPending.TryGetValue(playerId, out Coroutine existing) && existing != null)
                StopCoroutine(existing);

            disconnectToastPending[playerId] =
                StartCoroutine(DisconnectToastRoutine(playerId, username));
        }

        private IEnumerator DisconnectToastRoutine(string playerId, string username)
        {
            yield return new WaitForSeconds(DISCONNECT_TOAST_DELAY_SECONDS);

            string who = string.IsNullOrEmpty(username) ? Loc.Get("opponent") : username;
            Core.ToastEvents.Show(GameMessages.PlayerLostConnection(who));

            disconnectToastShown.Add(playerId);
            disconnectToastPending.Remove(playerId);
        }

        /// <summary>
        /// Only announce a reconnect if the drop was actually announced. Otherwise
        /// the observer gets "reconnected" for a blip they never saw.
        /// </summary>
        private void ResolveDisconnectToast(string playerId, string username)
        {
            if (string.IsNullOrEmpty(playerId))
                return;

            if (disconnectToastPending.TryGetValue(playerId, out Coroutine pending))
            {
                if (pending != null)
                    StopCoroutine(pending);

                disconnectToastPending.Remove(playerId);
                Debug.Log($"[Disconnect] {username} back before the toast fired — staying silent.");
                return;
            }

            if (!disconnectToastShown.Remove(playerId))
                return;

            string who = string.IsNullOrEmpty(username) ? Loc.Get("opponent") : username;
            Core.ToastEvents.Show(GameMessages.PlayerReconnected(who));
        }

        // Players the server dropped for inactivity, keyed to the name we announce.
        // Held until the seat is actually gone from state_update.players[] — a
        // mid-hand player_left defers the removal, and toasting on the event would
        // announce a removal the player can still see on the table.
        private readonly Dictionary<string, string> removedForInactivityNames =
            new Dictionary<string, string>();

        private void ShowInactivityToast(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                return;

            if (!removedForInactivityNames.TryGetValue(playerId, out string name))
                return;

            removedForInactivityNames.Remove(playerId);
            Core.ToastEvents.Show(GameMessages.RemovedForInactivity(name));
        }

        /// <summary>
        /// Fire any deferred inactivity toasts whose player has now actually left
        /// the snapshot. Called from every state_update.
        /// </summary>
        private void FlushInactivityToasts(GameStateUpdatePayload state)
        {
            if (removedForInactivityNames.Count == 0)
                return;

            var stillSeated = new HashSet<string>();

            if (state?.Players != null)
                foreach (var player in state.Players)
                    stillSeated.Add(player.Id);

            var gone = new List<string>();
            foreach (var id in removedForInactivityNames.Keys)
                if (!stillSeated.Contains(id))
                    gone.Add(id);

            foreach (var id in gone)
                ShowInactivityToast(id);
        }

        private void OnGameErrorReceived(string json)
        {
            try
            {
                var error = JsonConvert.DeserializeObject<GameErrorPayload>(json);

                // A005 — reconnect token invalid or grace period expired. The seat is
                // forfeit, so ReconnectHandler has to see it even though it arrives
                // on the shared error channel.
                if (error?.Code == "A005" && ReconnectHandler.Instance != null)
                {
                    ReconnectHandler.Instance.NotifyReconnectRejected();
                    return;
                }

                if (_waitingForConfirmation)
                {
                    HandleJoinFailure(error?.Message ?? Loc.Get("join_table_failed"));
                    return;
                }

                // A "Not your turn" (G001) race while standing up is expected and
                // harmless — the hand can end between our action and the server
                // seeing it. Don't surface it to the player.
                if (IsStoodUp && error?.Code == "G001")
                {
                    Debug.Log("[StandUp] Ignored 'Not your turn' during auto-fold");
                    return;
                }

                // Gameplay error — show toast, don't alter join state
                Core.ToastEvents.Show(GameMessages.ForGameError(error?.Code, error?.Message));

                // Not your turn: our idea of whose turn it is drifted from the
                // server's, and the tap already locked the buttons. Pull a fresh
                // snapshot so the table (and our turn, if it is ours) catches up.
                if (error?.Code == "G001" &&
                    SocketManager.Instance != null &&
                    !string.IsNullOrEmpty(SocketManager.Instance.CurrentTableId))
                {
                    EmitRequestState(SocketManager.Instance.CurrentTableId);
                }
            }
            catch
            {
                if (_waitingForConfirmation)
                    HandleJoinFailure(GameMessages.TableUnreachable);
            }
        }

        #endregion

        #region YOUR CARDS (PRIVATE)

        /// <summary>
        /// SERVER → CLIENT
        /// game:your_cards
        ///
        /// texas_holdem = 2
        /// plo4 = 4
        /// plo6 = 6
        /// </summary>
        private void OnYourCardsReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] your_cards: {json}");


            try
            {
                var payload =
                    JsonConvert.DeserializeObject<YourCardsPayload>(json);

                if (string.IsNullOrEmpty(payload.Variant))
                {
                    payload.Variant = GameStateManager.Instance.CurrentState?.Variant;

                    if (string.IsNullOrEmpty(payload.Variant))
                        payload.Variant = "texas_holdem";
                }
                if (payload == null || payload.Cards == null)
                {
                    Debug.LogError("[YourCards] Invalid payload");
                    return;
                }

                if (!ValidateCardCount(payload.Variant, payload.Cards.Count))
                {
                    Debug.LogError(
                        $"[YourCards] Invalid card count. Variant: {payload.Variant}, Count: {payload.Cards.Count}"
                    );
                    return;
                }

                // Store cards only for local player
                GameStateManager.Instance.SetYourCards(
                    payload.Cards,
                    payload.Variant
                );

                // We're in this hand from the moment our cards arrive — the state
                // update that says PRE_FLOP can land after them (PLO deals 4–6
                // cards, so the gap is visible). Exit checks this too.
                DealtIntoCurrentHand = true;

                GameAudio.Play(SoundId.CardDeal);

                if (PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.ShowMyPrivateCards(payload.Cards);
                }
                else
                {
                    Debug.LogWarning("[YourCards] PlayerCardHandUI not found");
                }

                // encrypted save for reconnect restore
                SaveEncryptedCards(payload);



                Debug.Log(
                    $"[YourCards] Applied successfully ({payload.Cards.Count} cards)"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[YourCards] Parse failed: {e.Message}");
            }
        }

        private bool ValidateCardCount(string variant, int count)
        {
            if (string.IsNullOrEmpty(variant))
            {
                variant = GameStateManager.Instance.CurrentState?.Variant;

                if (string.IsNullOrEmpty(variant))
                    variant = "texas_holdem";
            }

            switch (variant)
            {
                case "texas_holdem":
                    return count == 2;

                case "omaha":
                case "plo4":
                    return count == 4;

                case "plo6":
                case "omaha_six":
                    return count == 6;

                default:
                    Debug.LogWarning($"Unknown variant: {variant}");
                    return false;
            }
        }

        private void SaveEncryptedCards(YourCardsPayload payload)
        {
            string json = JsonConvert.SerializeObject(payload);

            // basic example encryption
            string encrypted =
                Convert.ToBase64String(
                    System.Text.Encoding.UTF8.GetBytes(json)
                );

            PlayerPrefs.SetString("PLAYER_PRIVATE_CARDS", encrypted);
            PlayerPrefs.Save();

            Debug.Log("[YourCards] Encrypted cards saved");
        }


        #endregion

        #region COMMUNITY CARD

        private void OnCommunityCardsReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] community_cards received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<CommunityCardsPayload>(json);



                if (payload == null || payload.Cards == null)
                {
                    Debug.LogError("Community cards payload null");
                    return;
                }

                GameStateManager.Instance.AppendCommunityCards(
                 payload.Cards,
                payload.Street
                );

                GameAudio.Play(SoundId.CardFlip);

                CommunityCardsUI.Instance.ShowCommunityCards(
                    payload.Cards,
                    payload.Street
                );

                // PLO only: highlight best 2 hole cards after flop/turn/river
                string variant = GameStateManager.Instance.Variant
                              ?? GameStateManager.Instance.CurrentState?.Variant;
                bool isPLO = variant == "omaha" || variant == "omaha_six" || variant == "plo4" || variant == "plo6";

                if (isPLO)
                {
                    List<string> allCommunity = GameStateManager.Instance.CommunityCards
                        .Distinct().ToList();
                    List<string> holeCards = GameStateManager.Instance.YourCards;
                    string localId = GetCurrentPlayerId();

                    if (holeCards != null && holeCards.Count > 0 && allCommunity != null && allCommunity.Count >= 3)
                    {
                        List<string> bestHole = PLOHandEvaluator.GetBestHoleCards(holeCards, allCommunity);
                        Debug.Log($"[PLO] hole={string.Join(",", holeCards)} community={string.Join(",", allCommunity)} best={string.Join(",", bestHole)}");

                        if (PokerTableUI.Instance != null)
                            PokerTableUI.Instance.HighlightLocalPlayerBestCards(localId, holeCards, bestHole);
                    }
                }

                Debug.Log(
                    $"Community cards updated | Street: {payload.Street}"
                );

                if (payload.Cards.Count == 3)
                {
                    HandHistoryManager.Instance.SetStreet("FLOP");
                    HandHistoryManager.Instance.AddBoardCards(payload.Cards);
                }
                else if (payload.Cards.Count == 4)
                {
                    HandHistoryManager.Instance.SetStreet("TURN");

                    HandHistoryManager.Instance.AddBoardCards(
                        new List<string> { payload.Cards[3] });
                }
                else if (payload.Cards.Count == 5)
                {
                    HandHistoryManager.Instance.SetStreet("RIVER");

                    HandHistoryManager.Instance.AddBoardCards(
                        new List<string> { payload.Cards[4] });
                }

                HandHistoryManager.Instance.AddBoardCards(payload.Cards);
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"Community cards parse failed: {e.Message}"
                );
            }
        }

        #endregion

        #region YOUR TURN


        private void OnYourTurnReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] your_turn received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<YourTurnPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("your_turn payload null");
                    return;
                }
                string myId = AuthManager.Instance.Session.Id;

                if (GameStateManager.Instance.IsPlayerSittingOut(myId))
                {
                    Fold();
                    return;
                }
                // Standing up is NOT sitting out: the player keeps playing the hand
                // they're already in and leaves at round_end. Auto-folding here ended
                // heads-up hands instantly, which read as an immediate exit.

                GameAudio.Play(SoundId.YourTurn);

                if (TurnManager.Instance != null)
                {
                    TurnManager.Instance.StartYourTurn(payload);
                }


                Debug.Log(
                    $"[YourTurn] actions={string.Join(",", payload.ValidActions)} " +
                    $"canCheck={payload.CanCheck} callAmount={payload.CallAmount} " +
                    $"minRaise={payload.MinimumRaise} chips={payload.YourChips} gameState={payload.GameState}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"your_turn parse failed: {e.Message}"
                );
            }
        }

        #endregion

       

        #region   TIMER TICK

        private void OnTimerTickReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] timer_tick received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<TimerTickPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("timer_tick payload null");
                    return;
                }

                if (TurnManager.Instance != null)
                {
                    //TurnManager.Instance.ApplyTimerTick(
                   // payload.RemainingMs,
                   // payload.ServerTime
                    // );
                }

                Debug.Log(
                    $"Timer Sync | Remaining: {payload.RemainingMs}ms"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"timer_tick parse failed: {e.Message}"
                );
            }
        }
        #endregion

        #region TIMER START

        private void OnTimerStartReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] timer_start received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<TimerStartPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[TableJoinHandler] timer_start payload null.");
                    return;
                }

                if (TurnManager.Instance != null)
                {
                    TurnManager.Instance.StartPlayerTimer(
                        payload.PlayerId,
                        payload.DurationMs,
                        payload.TurnEndsAt,
                        payload.ServerTime
                    );
                }

                Debug.Log(
                    $"Timer Started | Player: {payload.PlayerId} | " +
                    $"Duration: {payload.DurationMs}ms | " +
                    $"TurnEndsAt: {payload.TurnEndsAt}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[TableJoinHandler] timer_start parse failed: {e}");
            }
        }

        #endregion

        #region PLAYER ACTED

        private void OnPlayerActedReceived(string json)
        {
            Debug.Log($"[TableJoinHandler] player_acted received: {json}");

            try
            {
                var payload = JsonConvert.DeserializeObject<PlayerActedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[PlayerActed] payload null");
                    return;
                }

                // The server omits playerId on the auto-actions it generates for
                // disconnected seats, e.g. {"action":"check","amount":0,"pot":20}.
                // It only ever auto-acts for the player whose turn it is, so fall
                // back to that — otherwise the action can't be attributed at all and
                // the gesture plays on nobody.
                if (string.IsNullOrEmpty(payload.PlayerId) &&
                    GameStateManager.Instance != null &&
                    !string.IsNullOrEmpty(GameStateManager.Instance.CurrentTurnPlayerId))
                {
                    payload.PlayerId = GameStateManager.Instance.CurrentTurnPlayerId;
                    Debug.LogWarning(
                        $"[PlayerActed] No playerId in payload — attributing to current turn: {payload.PlayerId}");
                }

                GamePlayer player = null;

                if (GameStateManager.Instance != null)
                {
                    player = GameStateManager.Instance.ApplyPlayerAction(payload);
                }

                if (player != null && PokerTableUI.Instance != null)
                {
                    //PokerTableUI.Instance.UpdateSeatAction(player.Seat, payload.Action);


                    // PokerTableUI.Instance.UpdateSeatChips(player.Seat, payload.UpdatedChips);


                    if (payload.Pot > 0)
                        PokerTableUI.Instance.UpdateMainPot(payload.Pot);

                    Debug.Log($"[PlayerActed123] UI updated → {player.Username}: {player.Chips}");
                    // Debug.Log($"[PlayerActed123] UI updated → {player.Username}: {payload.UpdatedChips}");
                    Debug.Log(
         $"[PlayerActed123] {player.Username} | StateChips: {player.Chips} | PayloadChips: {payload.UpdatedChips}"

     );
                    PokerTableUI.Instance.UpdateSeatChips(player.Seat, player.Chips);
                }
                else
                {
                    Debug.LogWarning("[PlayerActed] Player not found after action");
                }
                // Both of these fire even when the seat wasn't found above — an action
                // can land while the table scene is tearing down, or for a player the
                // server auto-acted for after we'd already pruned them. Unguarded,
                // that NREs and gets misreported as a parse failure.
                if (PlayerActionUI.Instance != null)
                    PlayerActionUI.Instance.HandlePlayerAction(payload);

                GameAudio.Play(ActionSound(payload.Action));

                RequestState();

                if (HandHistoryManager.Instance != null)
                    HandHistoryManager.Instance.AddAction(payload);
            }
            catch (Exception e)
            {
                // Not only parsing — this catch covers the whole handler, so log the
                // type and stack or the next occurrence is just as opaque.
                Debug.LogError($"[PlayerActed] handler failed: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
            }
        }

        private static SoundId ActionSound(string action)
        {
            switch (action)
            {
                case "fold":   return SoundId.Fold;
                case "check":  return SoundId.Check;
                case "call":   return SoundId.Call;
                case "bet":
                case "raise":  return SoundId.Raise;
                case "all_in":
                case "allin":  return SoundId.AllIn;
                default:       return SoundId.None;
            }
        }

        #endregion

        #region  GAME ROUND END

        private void ForwardRunItEvent<T>(string json, Action<RunIt_MultipleTimesHandler, T> apply) where T : class
        {
            try
            {
                var payload = JsonConvert.DeserializeObject<T>(json);
                if (payload == null) return;
                if (RunIt_MultipleTimesHandler.Instance == null)
                {
                    Debug.LogWarning("[RunIt] Add RunIt_MultipleTimesHandler to an active object in the table scene.");
                    return;
                }
                apply(RunIt_MultipleTimesHandler.Instance, payload);
            }
            catch (Exception e) { Debug.LogError($"[RunIt] Event failed: {e}"); }
        }

        private void OnRunItPromptReceived(string json) =>
            ForwardRunItEvent<RunItPromptPayload>(json, (ui, payload) => ui.OnPrompt(payload));

        private void OnRunItWaitingReceived(string json) =>
            ForwardRunItEvent<RunItWaitingPayload>(json, (ui, payload) => ui.OnWaiting(payload));

        private void OnRunItResolvedReceived(string json) =>
            ForwardRunItEvent<RunItResolvedPayload>(json, (ui, payload) => ui.OnResolved(payload));

        private void OnRunItStartReceived(string json) =>
            ForwardRunItEvent<RunItStartPayload>(json, (ui, payload) => ui.OnRunoutStart(payload));

        private void OnRunItBoardReceived(string json) =>
            ForwardRunItEvent<RunItBoardPayload>(json, (ui, payload) => ui.OnRunoutBoard(payload));

        private void OnRoundEndReceived(string json)
        {
            Debug.Log($"[RoundEnd] Received: {json}");

            try
            {

                var payload =
                    JsonConvert.DeserializeObject<RoundEndPayload>(json);

                // Drop a round_end for a hand we've already moved past. Nothing
                // orders these against state_update, and on reconnect the server can
                // deliver a late round_end for the previous hand — which then
                // overwrites "Round 26:PRE_FLOP" with "Round 25 Finished" and shows
                // that hand's winner over the live one.
                if (payload != null && GameStateManager.Instance != null &&
                    payload.roundNumber > 0 &&
                    payload.roundNumber < GameStateManager.Instance.RoundNumber)
                {
                    Debug.LogWarning(
                        $"[RoundEnd] Ignoring stale round {payload.roundNumber} " +
                        $"(current is {GameStateManager.Instance.RoundNumber}).");
                    return;
                }

                if (payload == null) return;
                bool runoutHandled = payload.multiRunout && RunIt_MultipleTimesHandler.Instance != null &&
                                     RunIt_MultipleTimesHandler.Instance.HandleRoundEnd(payload);

                if (payload.communityCards == null || payload.communityCards.Count == 0)
                {
                    var jObj = Newtonsoft.Json.Linq.JObject.Parse(json);

                    payload.communityCards = jObj["communityCards"]?
                        .ToObject<List<string>>() ?? new List<string>();
                }

                Debug.Log("Community Cards Count: " + payload.communityCards.Count);
                Debug.Log("Community Cards: " + string.Join(", ", payload.communityCards));
                if (payload == null)
                {
                    Debug.LogError("[RoundEnd] Payload NULL");
                    return;
                }
                if (payload.winner != null && PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.LockWinnerChipText(payload.winner.id);
                }

                //------------------------------------------------------
                // STEP 1 : Final board sync
                //------------------------------------------------------
                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.UpdateCommunityCards(
                        payload.communityCards
                    );
                }
                HandHistoryManager.Instance
   .CompleteHand(
       payload,
       currentGameState);
                //------------------------------------------------------
                // STEP 2 : Pot → Winner animation
                //------------------------------------------------------
                GameAudio.Play(SoundId.PotWin);
                if (payload.winner != null && payload.winner.id == GetCurrentPlayerId())
                    GameAudio.Play(SoundId.HandWon);

                if (PokerTableUI.Instance != null)
                {
                    if (payload.updatedChipBalances != null &&
                        payload.updatedChipBalances.Count > 1)
                    {
                        PokerTableUI.Instance.AnimateSplitPotToWinners(
                            payload.updatedChipBalances,
                            payload.potWon
                        );
                    }
                    else
                    {
                        PokerTableUI.Instance.AnimatePotToWinner(
                            payload.winner.id,
                            payload.potWon

                        );
                    }
                }

                //------------------------------------------------------
                // STEP 3 : Showdown reveal
                //------------------------------------------------------
                if (payload.showdown)
                {
                    if (PokerTableUI.Instance != null)
                    {


                        if (payload.hand != null)
                        {
                            PokerTableUI.Instance.ShowHandRank(
                                payload.winner.id,
                                payload.hand.name
                            );
                        }
                    }
                }

                //------------------------------------------------------
                // STEP 4 : Final chip sync
                //------------------------------------------------------
                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.ApplyRoundEndBalances(
                        payload.updatedChipBalances
                    );
                }



                //------------------------------------------------------
                // STEP 5 : Clear action labels
                //------------------------------------------------------
                if (PlayerActionUI.Instance != null)
                {
                    PlayerActionUI.Instance.ClearAllActionLabels();
                }

                if (payload.winner != null &&
     payload.updatedChipBalances != null &&
     payload.updatedChipBalances.ContainsKey(payload.winner.id))
                {
                    int finalWinnerChips = payload.updatedChipBalances[payload.winner.id];
                    StartCoroutine(
                       PokerTableUI.Instance.PlayPotToWinnerAndUpdateChips(
                           payload.winner.id,
                           finalWinnerChips
                       ));

                    StartCoroutine(AnimateWinnerChipsAfterCoinMove(payload.winner.id, finalWinnerChips));
                }
                //------------------------------------------------------
                // STEP 6 : Prepare next round
                //------------------------------------------------------
                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.ResetForNextRound(
                        payload.roundNumber
                    );
                }
                if (PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.ResetCardsForNewRound();
                }


                if (PokerTableUI.Instance != null)
                {
                    // Deliberately NOT writing the round text here. Two writers with
                    // no ordering guarantee meant a late round_end could overwrite a
                    // newer state_update and leave the previous round on screen.
                    // state_update carries roundNumber + gameState and is the only
                    // authority now.

                    if (payload.winner != null && !runoutHandled)
                        PokerTableUI.Instance.ShowWinner(payload.winner.username, payload.potWon, payload.hand?.name);

                    if (payload.showdown && payload.showdownCards != null && payload.winner != null)
                    {
                        // Reveal only the winner's cards — losing opponents stay hidden.
                        PokerTableUI.Instance.ShowWinnerShowdownCards(
                            payload.showdownCards, payload.winner.id);
                    }

                    if (payload.showdown && !runoutHandled)
                    {
                        StartCoroutine(HighlightWinnerCardsDelayed(payload, json));
                    }
                    // Debug.Log("ShowWinnerCards  : "+ string.Join(", ", payload.winner.holeCards));

                }

                // Persistent tables run continuously — no game-over after N rounds.
                // if (payload.roundNumber >= 4)
                // {
                //     StartCoroutine(ShowGameOverDelayed(3.5f));
                // }

                // Stand Up pending → the hand has finished, now leave + spectate
                // (CLUB-1010). Held back so the player sees the hand they stayed for:
                // the showdown reveal, the winner panel and their own payout all land
                // in the seconds right after round_end, and leaving on the same frame
                // wipes the screen before any of it is readable.
                if (IsStoodUp)
                    StartCoroutine(StandUpAfterResult());

                DealtIntoCurrentHand = false;
                MarkHandOver(runoutHandled ? HAND_RESULT_HOLD_RUNOUT : HAND_RESULT_HOLD);

                Debug.Log(
                    $"[RoundEnd] Completed → Winner: " +
                    $"{payload.winner.username}, Pot: {payload.potWon}"
                );
            }
            catch (System.Exception e)
            {
                Debug.LogError(
                    $"[RoundEnd] Parse Failed: {e.Message}"
                );
            }
        }
        private IEnumerator AnimateWinnerChipsAfterCoinMove(string winnerId, int finalChips)
        {
            yield return new WaitForSeconds(0.5f);

            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.AnimateWinnerChipText(winnerId, finalChips);
        }


        /// <summary>
        /// Leave once the hand's result has been shown. The winner panel hides itself
        /// after 3s, so this waits a shade longer — the player asked to leave AFTER
        /// this hand, and the result is the part of it they stayed for.
        /// </summary>
        private IEnumerator StandUpAfterResult()
        {
            yield return new WaitForSeconds(STAND_UP_RESULT_DELAY);

            // The server is resolving this one — it releases the seat, returns the
            // chips and tells us with game:moved_to_spectator. Leaving here as well
            // would settle the stack twice.
            if (_standUpSentToServer)
                yield break;

            // Still standing up? A come-back or a re-join in the meantime clears it.
            if (IsStoodUp)
                ExecuteStandUp().Forget();
        }

        private const float STAND_UP_RESULT_DELAY = 3.5f;

        #region FINISHED HAND, NO NEXT HAND

        // How long a finished hand's result stays up before an idle table is
        // cleared. Past the winner panel (3s) and STAND_UP_RESULT_DELAY. Run-it-
        // multiple-times plays its boards out one after another, so it gets longer.
        private const float HAND_RESULT_HOLD = 4f;
        private const float HAND_RESULT_HOLD_RUNOUT = 10f;

        /// <summary>
        /// True from our game:your_cards until that hand's round_end (or a new
        /// table). Covers the deal before the state update says the hand started.
        /// </summary>
        public bool DealtIntoCurrentHand
        {
            get => _dealtIntoCurrentHand &&
                   Time.realtimeSinceStartup - _dealtAt < DEALT_GAP_SECONDS;
            private set
            {
                _dealtIntoCurrentHand = value;
                if (value) _dealtAt = Time.realtimeSinceStartup;
            }
        }

        // Only bridges the gap until the state update says the hand started —
        // after that the state covers it. Capped so a lost round_end can never
        // lock the player at the table.
        private const float DEALT_GAP_SECONDS = 10f;
        private bool _dealtIntoCurrentHand;
        private float _dealtAt;

        // Set by round_end, cleared when the next hand starts.
        private bool _handOver;
        private float _handResultUntil;
        private Coroutine _handOverRoutine;

        // The finished hand has been cleared off the table. Stops the delayed
        // winner highlight (0.6s after round_end) from painting it back on when
        // the opponent leaves faster than that.
        private bool _finishedHandCleared;

        // How long the finished hand stays after the opponent's seat is removed.
        private const float OPPONENT_LEFT_CLEAR_DELAY = 2f;
        private bool _opponentLeftDelayStarted;

        private void MarkHandOver(float hold)
        {
            _handOver = true;
            _finishedHandCleared = false;
            _opponentLeftDelayStarted = false;
            _handResultUntil = Time.time + hold;

            if (_handOverRoutine != null)
                StopCoroutine(_handOverRoutine);
            _handOverRoutine = StartCoroutine(ClearFinishedHandAfter(hold));
        }

        private void EndHandOver()
        {
            _handOver = false;
            _finishedHandCleared = false;
            _opponentLeftDelayStarted = false;

            if (_handOverRoutine != null)
                StopCoroutine(_handOverRoutine);
            _handOverRoutine = null;
        }

        // Covers the case where the last state_update arrived before the hold ran
        // out and nothing else comes after it.
        private IEnumerator ClearFinishedHandAfter(float hold)
        {
            yield return new WaitForSeconds(hold);
            _handOverRoutine = null;
            TryClearFinishedHand(currentGameState);
        }

        /// <summary>
        /// After round_end the finished hand stays on screen until the next deal
        /// replaces it. When no next deal can happen — heads-up and one player
        /// stood up or ran out of chips — the board highlight, the winner's
        /// highlighted cards and "Round N: SHOWDOWN" stayed up indefinitely.
        /// Once the result has had its time, clear them.
        ///
        /// Re-run on every state_update while the hand is over, so a later
        /// snapshot that re-stamps card backs or the status line is undone too.
        /// </summary>
        private void TryClearFinishedHand(GameStateUpdatePayload state)
        {
            if (!_handOver)
                return;

            // The opponent has actually left the seat (game:player_left, then a
            // snapshot with one player). Clear OPPONENT_LEFT_CLEAR_DELAY after
            // that, rather than waiting out the rest of the result hold. Only for
            // a seated player: someone who just stood up themselves is a
            // spectator now and keeps the full hold to read the hand they stayed for.
            bool opponentGone = !IsSpectator && state?.Players != null && state.Players.Count < 2;

            if (opponentGone && !_opponentLeftDelayStarted)
            {
                _opponentLeftDelayStarted = true;
                _handResultUntil = Time.time + OPPONENT_LEFT_CLEAR_DELAY;

                if (_handOverRoutine != null)
                    StopCoroutine(_handOverRoutine);
                _handOverRoutine = StartCoroutine(ClearFinishedHandAfter(OPPONENT_LEFT_CLEAR_DELAY));
                return;
            }

            if (Time.time < _handResultUntil)
                return;

            if (!IsTableIdle(state))
                return;

            _finishedHandCleared = true;

            if (CommunityCardsUI.Instance != null)
                CommunityCardsUI.Instance.ClearBoard();

            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.ClearFinishedHand();
        }

        /// <summary>
        /// No hand can be dealt: the server says it's waiting, or fewer than two
        /// seated players can play the next one.
        ///
        /// A player still flagged standingUp is on their way out, but their seat
        /// hasn't been removed yet — not idle until it is. Clearing then took the
        /// board away first and the leaving player a moment later; the seat has
        /// to go first, then the board (OPPONENT_LEFT_CLEAR_DELAY after).
        /// </summary>
        private static bool IsTableIdle(GameStateUpdatePayload state)
        {
            if (state == null)
                return false;

            if (state.Players != null && state.Players.Any(p => p != null && p.StandingUp))
                return false;

            if (string.Equals(state.GameState, "waiting", StringComparison.OrdinalIgnoreCase))
                return true;

            if (state.Players == null)
                return true;

            int canPlay = state.Players.Count(p =>
                p != null && !p.SittingOut && p.Chips > 0);

            return canPlay < 2;
        }

        #endregion

        private IEnumerator HighlightWinnerCardsDelayed(RoundEndPayload payload, string json)
        {
            yield return new WaitForSeconds(0.6f);

            // The table was already cleared (opponent left within the delay).
            if (_finishedHandCleared)
                yield break;

            if (payload == null ||
                payload.winner == null ||
                payload.showdownCards == null ||
                payload.communityCards == null)
                yield break;

            ShowdownCardData winnerData = payload.showdownCards.Find(
                x => x.playerId == payload.winner.id
            );

            if (winnerData == null || winnerData.holeCards == null)
                yield break;

            if (payload.communityCards == null || payload.communityCards.Count == 0)
            {
                var jObj = Newtonsoft.Json.Linq.JObject.Parse(json);

                payload.communityCards = jObj["communityCards"]?
                    .ToObject<List<string>>() ?? new List<string>();
            }
            Debug.Log("Community Cards1: " + string.Join(", ", payload.communityCards));
            Debug.Log("Hole Cards1: " + string.Join(", ", winnerData.holeCards));
            string roundVariant = GameStateManager.Instance.Variant
                               ?? GameStateManager.Instance.CurrentState?.Variant;
            bool roundIsPLO = roundVariant == "omaha" || roundVariant == "omaha_six" || roundVariant == "plo4" || roundVariant == "plo6";

            // Prefer the server's answer. It sends the full five-card hand, which is
            // the convention every poker client follows — the pair AND its kickers,
            // since kickers are what decide a split. The local calculators are the
            // fallback: PokerBestHandHighlighter filters down to ImportantRanks, so
            // One Pair highlighted only the two aces and dropped K/Q/10.
            List<string> highlightCards =
                winnerData.bestHandCards != null && winnerData.bestHandCards.Count > 0
                    ? winnerData.bestHandCards
                    : (roundIsPLO
                        ? PLOHandEvaluator.GetBestFiveCards(winnerData.holeCards, payload.communityCards)
                        : PokerBestHandHighlighter.GetHighlightCards(winnerData.holeCards, payload.communityCards));


            PokerTableUI.Instance.ShowHandName(payload.hand.name);
            Debug.Log("Highlight Cards: " + string.Join(", ", highlightCards));

            if (PokerTableUI.Instance != null)
            {
                PokerTableUI.Instance.HighlightWinnerCards(
                    payload.winner.id,
                    highlightCards,
                    payload.showdownCards
                );
            }

            if (CommunityCardsUI.Instance != null)
            {
                CommunityCardsUI.Instance.HighlightCommunityCards(highlightCards);
            }
        }

        #endregion





        #region DEALER MOVED

        private void OnDealerMovedReceived(string json)
        {
            Debug.Log($"[DealerMoved] Received: {json}");
            GameStateManager.Instance?.MarkHandStarting();   // next hand starting now

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<DealerMovedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[DealerMoved] Payload NULL");
                    return;
                }

                //------------------------------------------------------
                // STEP 1 : Game State Sync
                //------------------------------------------------------
                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.UpdateDealerState(
                        payload.dealerSeat,
                        payload.smallBlindSeat,
                        payload.bigBlindSeat
                    );
                }

                //------------------------------------------------------
                // STEP 2 : Dealer Button Animation
                //------------------------------------------------------
                if (PokerTableUI.Instance != null)
                {
                    // Animate dealer token to new seat
                    GameAudio.Play(SoundId.DealerButton);
                    PokerTableUI.Instance.MoveDealerButton(
                        payload.dealerSeat
                    );

                    //--------------------------------------------------
                    // STEP 3 : Small Blind + Big Blind Indicators
                    //--------------------------------------------------
                    PokerTableUI.Instance.UpdateBlindIndicators(
                        payload.smallBlindSeat,
                        payload.bigBlindSeat
                    );
                    PokerTableUI.Instance.UpdateStraddleIndicator(payload.straddleSeat ?? -1);
                    //--------------------------------------------------
                    // STEP 4 : Heads-Up Special Handling
                    // dealer = SB in heads-up
                    //--------------------------------------------------
                    PokerTableUI.Instance.HandlePreFlopFirstActor(
                        payload.preFlopFirstActorSeat
                    );
                }

                //------------------------------------------------------
                // STEP 5 : Debug Logs
                //------------------------------------------------------
                Debug.Log(
                    $"[DealerMoved] Completed | " +
                    $"Dealer: {payload.dealerSeat} | " +
                    $"SB: {payload.smallBlindSeat} | " +
                    $"BB: {payload.bigBlindSeat} | " +
                    $"First Actor: {payload.preFlopFirstActorSeat}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[DealerMoved] Parse Failed: {e.Message}"
                );
            }
        }

        #endregion

        #region POT UPDATE

        private void OnPotUpdateReceived(string json)
        {
            Debug.Log($"[PotUpdate] Received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<PotUpdatePayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[PotUpdate] Payload NULL");
                    return;
                }

                //------------------------------------------------------
                // STEP 1 : Main Pot + Side Pot GameState Sync
                //------------------------------------------------------
                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.UpdatePotState(
                        payload.pot,
                        payload.sidePots
                    );
                }

                //------------------------------------------------------
                // STEP 2 : Real-time Chip Movement Animation
                // Player bet positions → Center Pot
                //------------------------------------------------------
                if (PokerTableUI.Instance != null)
                {
                    GameAudio.Play(SoundId.ChipsToPot);
                    PokerTableUI.Instance.AnimateChipsToPot();

                    //--------------------------------------------------
                    // STEP 3 : Main Pot Total Display
                    //--------------------------------------------------
                    PokerTableUI.Instance.UpdateMainPot(
                        payload.pot
                    );

                    //--------------------------------------------------
                    // STEP 4 : Side Pots Display Separately
                    // Example:
                    // Side Pot 1 → 300
                    // Side Pot 2 → 40
                    //--------------------------------------------------
                    if (payload.sidePots != null &&
                        payload.sidePots.Count > 0)
                    {
                        PokerTableUI.Instance.ShowSidePots(
                            payload.sidePots
                        );
                    }
                    else
                    {
                        PokerTableUI.Instance.HideSidePots();
                    }

                    //--------------------------------------------------
                    // STEP 5 : Rake Amount Display
                    // Show only when applicable
                    //--------------------------------------------------
                    /* if (payload.rake > 0)
                     {
                        PokerTableUI.Instance.ShowRake(
                             payload.rake
                         );
                     }
                     else
                     {
                         PokerTableUI.Instance.HideRake();
                     }*/
                }

                //------------------------------------------------------
                // STEP 6 : Debug Logs
                //------------------------------------------------------
                Debug.Log(
                    $"[PotUpdate] Completed | " +
                    $"Main Pot: {payload.pot} | " +
                    $"Side Pots: {(payload.sidePots != null ? payload.sidePots.Count : 0)} | "// +
                //    $"Rake: {payload.rake}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[PotUpdate] Parse Failed: {e.Message}"
                );
            }
        }

        #endregion

        #region SIDE POT RESULTS

        // game:side_pot_results — showdown breakdown: who won which side pot.
        // Display only; the chip counts themselves arrive via state_update.
        private void OnSidePotResultsReceived(string json)
        {
            Debug.Log($"[SidePotResults] Received: {json}");

            try
            {
                var payload = JsonConvert.DeserializeObject<SidePotResultsPayload>(json);

                if (payload == null || payload.sidePots == null || payload.sidePots.Count == 0)
                {
                    Debug.LogWarning("[SidePotResults] Empty payload — nothing to show.");
                    return;
                }

                // Ordered so a split pot's winners land under one heading.
                var ordered = payload.sidePots
                    .Where(p => p != null)
                    .OrderBy(p => p.potIndex)
                    .ToList();

                if (PokerTableUI.Instance != null)
                    PokerTableUI.Instance.ShowSidePotResults(ordered);

                Debug.Log($"[SidePotResults] Shown | Pots: {ordered.Count}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[SidePotResults] Parse Failed: {e.Message}");
            }
        }

        #endregion

        #region PLAYER BUSTED

        // Guards against a duplicate game:player_busted (or a moved_to_spectator with
        // reason busted) running the spectator switch twice.
        private bool _bustedHandled;

        // game:player_busted — out of chips. The server already freed the seat; we
        // stay on the table as a spectator on the same connection — no disconnect,
        // no leave. Playing again is a fresh buy-in from an empty seat. For anyone
        // else it's just a notice; state_update removes their seat.
        private void OnPlayerBustedReceived(string json)
        {
            Debug.Log($"[Busted] Received: {json}");

            try
            {
                var payload = JsonConvert.DeserializeObject<PlayerBustedPayload>(json);

                if (payload == null || string.IsNullOrEmpty(payload.playerId))
                {
                    Debug.LogWarning("[Busted] Payload missing playerId — ignoring.");
                    return;
                }

                bool isMe = payload.playerId == GetCurrentPlayerId();

                if (!isMe)
                {
                    ToastEvents.Show(!string.IsNullOrEmpty(payload.message)
                        ? payload.message
                        : Loc.Get("eliminated_player", ("name", payload.username)));

                    Debug.Log($"[Busted] {payload.username} eliminated — staying at table.");
                    return;
                }

                // moved_to_spectator may have got here first and already switched us.
                if (_bustedHandled || IsSpectator)
                {
                    Debug.Log("[Busted] Already spectating — ignoring duplicate.");
                    return;
                }

                _bustedHandled = true;
                GameAudio.Play(SoundId.Busted);

                // Drop our seat now rather than waiting for the next state_update.
                if (GameStateManager.Instance != null)
                    GameStateManager.Instance.RemovePlayer(payload.playerId);

                // Shows the server's message, or "Out of chips — buy in again".
                EnterSpectatorAfterSeatLost("busted", payload.message);
            }
            catch (Exception e)
            {
                Debug.LogError($"[Busted] Parse Failed: {e.Message}");
            }
        }

        #endregion

        #region PLAYER JOINED

        private void OnPlayerJoinedReceived(string json)
        {
            Debug.Log($"[PlayerJoined] Received: {json}");

            try
            {
                var payload = JsonConvert.DeserializeObject<PlayerJoinedPayload>(json);

                if (payload == null || string.IsNullOrEmpty(payload.PlayerId))
                {
                    Debug.LogWarning("[PlayerJoined] Invalid payload");
                    return;
                }

                if (payload.IsSpectator)
                {
                    Debug.Log($"[PlayerJoined] Spectator joined: {payload.PlayerId}");
                    return;
                }

                GameAudio.Play(SoundId.PlayerJoin);

                // ❌ REMOVE THIS LINE
                GameStateManager.Instance.RefreshPlayerSeats();

                // ❌ DO NOT TOUCH UI HERE

                Debug.Log($"[PlayerJoined] Notification only → waiting for state_update");
            }
            catch (Exception e)
            {
                Debug.LogError($"[PlayerJoined] Parse Failed: {e.Message}");
            }
        }

        #endregion

        #region PLAYER LEFT

        private void OnPlayerLeftReceived(string json)
        {
            Debug.Log($"[PlayerLeft] Received: {json}");
            GameStateManager.Instance?.CancelHandStarting();  // may not have 2 any more

            try
            {
                //--------------------------------------------------
                // JSON Parse
                //--------------------------------------------------
                var payload =
                    JsonConvert.DeserializeObject<PlayerLeftPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[PlayerLeft] Payload NULL");
                    return;
                }

                // A sitting-out player being dropped is the inactivity removal at the
                // end of the 3-hand sit-out window, not a voluntary leave — say so.
                // Only while they still hold a seat: once sit-out expiry has moved
                // them to spectator their sit-out flag can linger here, and their
                // later exit as a spectator is not a removal.
                bool removedForInactivity =
                    GameStateManager.Instance != null &&
                    GameStateManager.Instance.GetPlayerById(payload.playerId) != null &&
                    GameStateManager.Instance.IsPlayerSittingOut(payload.playerId);

                if (removedForInactivity && payload.playerId != AuthManager.Instance.Session.Id)
                {
                    removedForInactivityNames[payload.playerId] =
                        string.IsNullOrEmpty(payload.username) ? Loc.Get("opponent") : payload.username;
                }

                // player_left means gone — remove the seat now. This used to be
                // deferred while a hand was in progress, on the theory that the
                // server kept the player in state until round end and would re-add
                // them. In practice the server sends this once it has genuinely
                // dropped them, and the deferral left seats stuck on the table.
                // If the server disagrees, the next state_update puts them back.
                ShowInactivityToast(payload.playerId);

                if (payload.playerId != GetCurrentPlayerId())
                    GameAudio.Play(SoundId.PlayerLeave);

                //--------------------------------------------------
                // STEP 1 : Find Seat Before Remove
                //--------------------------------------------------
                int seat = -1;

                if (GameStateManager.Instance != null)
                {
                    // first find player's seat
                    seat = GameStateManager.Instance.GetPlayerSeat(
                        payload.playerId
                    );

                    // remove player from state
                    GameStateManager.Instance.RemovePlayer(
                        payload.playerId
                    );
                }

                //--------------------------------------------------
                // STEP 2 : UI Leave Animation
                //--------------------------------------------------
                if (PokerTableUI.Instance != null)
                {
                    if (seat >= 0)
                    {
                        // animate player panel leaving
                        PokerTableUI.Instance.ShowPlayerLeaveAnimation(
                            seat
                        );
                    }

                    // total player count update
                    PokerTableUI.Instance.UpdatePlayerCount();

                    // empty seat available indicator
                    PokerTableUI.Instance.RefreshSeatAvailability();

                    // Heads-up opponent gone → no hand can run. Clear the reconnect
                    // countdown and go back to waiting instead of leaving the overlay
                    // up until the next state_update.
                    if (GameStateManager.Instance != null &&
                        GameStateManager.Instance.SeatedPlayerCount < 2)
                    {
                        PokerTableUI.Instance.SetWaitingForPlayers(true);
                    }
                }

                // Spectating and the table just emptied: there is nothing left to
                // watch and no seat to take from here, so watching an empty felt is a
                // dead end. Same rule stand-up applies when it releases the seat.
                if (LEAVE_WHEN_TABLE_EMPTIES &&
                    IsSpectator &&
                    GameStateManager.Instance != null &&
                    GameStateManager.Instance.SeatedPlayerCount == 0)
                {
                    // Say why the screen is about to change — an unexplained bounce
                    // back to the lobby reads as a crash or a kick.
                    Debug.Log("[Spectate] Table empty — leaving.");
                    ToastEvents.Show(EMPTY_TABLE_MESSAGE);

                    LeaveEmptyTableAsSpectator().Forget();
                    return;
                }

                //--------------------------------------------------
                // STEP 3 : Debug
                //--------------------------------------------------
                Debug.Log(
                    $"[PlayerLeft] Completed → " +
                    $"Player: {payload.username} | " +
                    $"Seat: {seat} | " +
                    $"Chips Returned: {payload.chipsReturned}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[PlayerLeft] Parse Failed: {e.Message}"
                );
            }
        }

        #endregion

        #region PLAYER DISCONNECTED

        private void OnPlayerDisconnectedReceived(string json)
        {
            Debug.Log($"[PlayerDisconnected] Received: {json}");
            GameStateManager.Instance?.CancelHandStarting();

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<PlayerDisconnectedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[PlayerDisconnected] Payload NULL");
                    return;
                }

                // My own drop is handled by ReconnectHandler (I can't see this
                // broadcast about myself anyway) — this is always someone else.
                string myId = AuthManager.Instance.Session.Id;
                if (payload.playerId == myId)
                    return;

                int seat = -1;
                bool headsUp = false;

                if (GameStateManager.Instance != null)
                {
                    seat = GameStateManager.Instance.GetPlayerSeat(payload.playerId);
                    headsUp = GameStateManager.Instance.IsHeadsUp;
                    GameStateManager.Instance.SetPlayerDisconnected(payload.playerId, true);
                }

                // Nothing on the seat for a mid-hand drop. They are still in the
                // hand — cards live, chips in the pot, and they can win it while the
                // server acts for them. The seat greys only once the server actually
                // deals them out (sittingOut), which Bind() picks up from the
                // snapshot. No overlay either: it only got in the way of the action
                // buttons when the turn moved on.
                //
                // PokerTableUI.ShowDisconnectedIndicator stays available if a subtler
                // connection icon is wanted here later.

                // Connection toasts disabled — the greyed seat already says it, and a
                // late-detected drop produced "lost connection" and "reconnected"
                // back to back for an outage nobody saw.
                // QueueDisconnectToast(payload.playerId, payload.username);

                Debug.Log(
                    $"[PlayerDisconnected] Completed → " +
                    $"{payload.username} | Seat: {seat} | " +
                    $"HeadsUp: {headsUp}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[PlayerDisconnected] Parse Failed: {e.Message}"
                );
            }
        }

        #endregion


        #region PLAYER RECONNECTED

        private void OnPlayerReconnectedReceived(string json)
        {
            Debug.Log($"[PlayerReconnected] Received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<PlayerReconnectedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[PlayerReconnected] Payload NULL");
                    return;
                }

                int seat = -1;

                if (GameStateManager.Instance != null)
                {
                    seat = GameStateManager.Instance.GetPlayerSeat(
                        payload.playerId
                    );
                    GameStateManager.Instance.SetPlayerDisconnected(payload.playerId, false);
                }

                if (PokerTableUI.Instance != null && seat >= 0)
                {
                    // Reconnecting restores the CONNECTION, not the seat's playing
                    // state — the server keeps them sitting out until player:come_back.
                    // Clearing the badge here un-greyed them for a moment, then the
                    // next state_update greyed them again. Re-derive instead of
                    // assuming they're back in play.
                    bool stillSittingOut =
                        GameStateManager.Instance != null &&
                        GameStateManager.Instance.IsPlayerSittingOut(payload.playerId);

                    if (stillSittingOut)
                    {
                        PokerTableUI.Instance.ShowSittingOutState(
                            seat,
                            GameStateManager.Instance.GetSitOutHandsRemaining(payload.playerId));
                    }
                    else
                    {
                        PokerTableUI.Instance.HideDisconnectedIndicator(seat);
                    }
                }

                Debug.Log(
                    $"[PlayerReconnected] Completed → " +
                    $"{payload.username} | Seat: {seat}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError(
                    $"[PlayerReconnected] Parse Failed: {e.Message}"
                );
            }
        }

        #endregion

        #region GAME PAUSE

        private void OnGamePausedReceived(string json)
        {
            Debug.Log($"[GamePaused] Received: {json}");
            GameStateManager.Instance?.CancelHandStarting();  // no hand while paused

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<GamePausedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[GamePaused] Payload NULL");
                    return;
                }

                //--------------------------------------------------
                // STEP 1 : Disable player actions
                //--------------------------------------------------
                if (TurnManager.Instance != null)
                {
                    TurnManager.Instance.DisableAllActions();
                }

                //--------------------------------------------------
                // STEP 2 : Show Pause Overlay
                // "waiting_for_players" is handled by the count-based
                // waitingForPlayersOverlay in RenderFullTable — don't also flash the
                // pause overlay for it (avoids the duplicate "Waiting for players…").
                //--------------------------------------------------
                if (PokerTableUI.Instance != null)
                {
                    if (payload.reason == "waiting_for_players")
                        PokerTableUI.Instance.HidePauseOverlay();
                    else
                        PokerTableUI.Instance.ShowPauseOverlay(
                            payload.reason,
                            payload.countdownSeconds
                        );
                }

                Debug.Log(
                    $"[GamePaused] Reason: {payload.reason} | Countdown: {payload.countdownSeconds}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[GamePaused] Parse Failed: {e.Message}");
            }
        }

        #endregion


        #region GAME RESUME

        private void OnGameResumedReceived(string json)
        {
            Debug.Log($"[GameResumed] Received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<GameResumedPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[GameResumed] Payload NULL");
                    return;
                }

                //--------------------------------------------------
                // STEP 1 : Enable player actions — only if it's actually our turn.
                // Resume fires for every seat (e.g. the 2nd player sitting down in a
                // lobby game); enabling for all of them let the others tap and get
                // "Not your turn". Our real turn arrives via game:your_turn.
                //--------------------------------------------------
                if (TurnManager.Instance != null && TurnManager.Instance.IsMyTurn)
                {
                    TurnManager.Instance.EnableAllActions();
                }

                //--------------------------------------------------
                // STEP 2 : Hide Pause Overlay
                //--------------------------------------------------
                if (PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.HidePauseOverlay();
                }

                Debug.Log(
                    $"[GameResumed] Player Count: {payload.playerCount}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameResumed] Parse Failed: {e.Message}");
            }
        }

        #endregion


        #region  TIME BANK
        private void OnTimeBankActivated(string json)
        {
            Debug.Log($"[TimeBank] server confirm: {json}");

            GameAudio.Play(SoundId.TimeBank);

            var ui = FindObjectOfType<TimeBankButtonHandler>();
            if (ui != null)
            {
                ui.OnTimeBankConfirmed();
            }
        }

        #endregion

        #region PLAYER SITTING OUT

        private void OnPlayerSittingOutReceived(string json)
        {
            Debug.Log($"[SittingOut] Received: {json}");
            GameStateManager.Instance?.CancelHandStarting();

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<PlayerSittingOut_CameBackPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[SittingOut] Payload NULL");
                    return;
                }

                int seat = -1;
                int handsRemaining = -1;

                if (GameStateManager.Instance != null)
                {
                    GameStateManager.Instance.SetPlayerSitOut(payload.playerId, true);

                    // This is a broadcast about ANY player — only show MY comeback
                    // button when it's me who sat out.
                    if (payload.playerId == Auth.AuthManager.Instance.Session.Id)
                        PokerTableUI.Instance.ComeBackButton.gameObject.SetActive(true);

                    seat = GameStateManager.Instance.GetPlayerSeat(
                        payload.playerId
                    );

                    handsRemaining = GameStateManager.Instance
                        .GetSitOutHandsRemaining(payload.playerId);

                    // Sit-out supersedes the reconnect countdown — the server now
                    // plays this seat, so it's no longer "waiting to reconnect".
                    GameStateManager.Instance.SetPlayerDisconnected(payload.playerId, false);
                }

                if (PokerTableUI.Instance != null && seat >= 0)
                {
                    PokerTableUI.Instance.ShowSittingOutState(
                        seat,
                        handsRemaining > 0 ? handsRemaining : (int?)null
                    );

                    // A disconnected player who is now sitting out is played by the
                    // server (auto check/fold) — the sit-out badge takes over.
                    PokerTableUI.Instance.HideDisconnectedIndicator(seat);
                }

                Debug.Log(
                    $"[SittingOut] Completed → {payload.username} | Seat: {seat} | " +
                    $"HandsRemaining: {handsRemaining}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[SittingOut] Parse Error: {e.Message}");
            }
        }

        #endregion

        #region MOVED TO SPECTATOR

        /// <summary>
        /// table:stand_up_ack — the server has the flag. Nothing to do but keep this
        /// client's copy honest if the server refused (ok:false) or ended up with a
        /// different value than we asked for.
        /// </summary>
        private void OnStandUpAckReceived(string json)
        {
            try
            {
                var ack = JsonConvert.DeserializeObject<StandUpAckPayload>(json);

                if (ack == null)
                    return;

                Debug.Log($"[StandUp] ack ok={ack.Ok} enabled={ack.Enabled}");

                if (!ack.Ok)
                {
                    // Refused — we are not standing up after all. Say so rather than
                    // leaving the drawer offering a Cancel for something that isn't
                    // happening.
                    IsStoodUp = false;
                    _standUpSentToServer = false;
                    ToastEvents.Show(GameMessages.StandUpCancelled);
                    return;
                }

                IsStoodUp = ack.Enabled;
                _standUpSentToServer = ack.Enabled;
            }
            catch (Exception e)
            {
                Debug.LogError($"[StandUp] ack parse failed: {e.Message}");
            }
        }

        /// <summary>
        /// table:manual_top_up — a top-up landed on a stack. Sent to the whole table;
        /// the stack itself arrives with state_update, so this only tells the player
        /// whose top-up it was and re-reads the balance that paid for it.
        /// </summary>
        private void OnManualTopUpReceived(string json)
        {
            try
            {
                var payload = Newtonsoft.Json.Linq.JObject.Parse(json);

                string playerId = payload["playerId"]?.ToString();
                string myId     = AuthManager.Instance?.Session?.Id;

                if (string.IsNullOrEmpty(playerId) || playerId != myId)
                    return;

                int amount = (int?)payload["amount"] ?? 0;
                if (amount > 0)
                    ToastEvents.Show(GameMessages.TopUpAdded(amount));

                TopUpPanel.RefreshBalanceFromServerAsync().Forget();
            }
            catch (Exception e)
            {
                Debug.LogError($"[TopUp] manual_top_up parse failed: {e.Message}");
            }
        }

        /// <summary>
        /// game:moved_to_spectator — the server released our seat. One handler for
        /// every cause: stood_up (hand ended on a stand-up flag), sit_out_expired
        /// (the 3-hand sit-out limit, which a dropped connection also runs on) and
        /// busted.
        ///
        /// The chips are already back in the wallet or club balance and the stack is
        /// gone, so there is nothing to settle here — this turns the screen into the
        /// spectator view and says why. Taking a seat again is a fresh buy-in.
        /// </summary>
        private void OnMovedToSpectatorReceived(string json)
        {
            Debug.Log($"[Spectator] moved_to_spectator ← {json}");

            try
            {
                var payload = JsonConvert.DeserializeObject<MovedToSpectatorPayload>(json);

                // Sent only to the player it happened to, but the id is in the
                // payload — don't act on someone else's if that ever changes.
                string myId = Auth.AuthManager.Instance.Session.Id;

                if (payload != null &&
                    !string.IsNullOrEmpty(payload.PlayerId) &&
                    payload.PlayerId != myId)
                    return;

                // game:player_busted already switched us to spectator.
                if (payload?.Reason == "busted" && (_bustedHandled || IsSpectator))
                    return;

                if (payload?.Reason == "busted")
                    _bustedHandled = true;

                EnterSpectatorAfterSeatLost(payload?.Reason, payload?.Message);
            }
            catch (Exception e)
            {
                Debug.LogError($"[Spectator] moved_to_spectator parse failed: {e.Message}");
            }
        }

        /// <summary>
        /// Our seat is gone and the server already settled it. Drop the seated-player
        /// UI, become an observer in place — the socket stays in the room, so no
        /// re-join — and explain which of the three causes it was.
        ///
        /// Nobody left to watch is the exception: leave the table entirely, same as
        /// a stand-up at an emptying table.
        /// </summary>
        private void EnterSpectatorAfterSeatLost(string reason, string serverMessage)
        {
            IsStoodUp = false;
            _standUpSentToServer = false;
            IsSpectator = true;
            _leaveNextBBAwaitingAck = false;
            ApplyLeaveNextBB(false);   // done (left_after_bb) or moot — no seat

            if (TurnManager.Instance != null)
                TurnManager.Instance.DisableAllActions();

            if (PokerTableUI.Instance != null)
            {
                PokerTableUI.Instance.SetSpectatorMode(true);

                // No seat, so neither of these has anything to act on.
                if (PokerTableUI.Instance.ComeBackButton != null)
                    PokerTableUI.Instance.ComeBackButton.gameObject.SetActive(false);
            }

            // The stack came back to whichever balance funded it. The header reads
            // from the wallet/club wallet, so refresh the club one — the global
            // wallet is refreshed by its own balance calls.
            if (TableContext.IsClub && !string.IsNullOrEmpty(TableContext.ClubId))
                Auth.ClubWallet.RefreshAsync(TableContext.ClubId).Forget();

            // Our own text for the reasons we know — it's localized, the server's
            // message is English only. Unknown reasons fall back to the server's.
            string local = MessageForSpectatorReason(reason);
            ToastEvents.Show(local ?? (!string.IsNullOrEmpty(serverMessage)
                ? serverMessage
                : GameMessages.MovedToSpectator));

            Debug.Log($"[Spectator] Seat released by server | reason={reason}");

            // Watching an empty table is watching nothing.
            if (LEAVE_WHEN_TABLE_EMPTIES && CountOtherPlayers() == 0)
            {
                Debug.Log("[Spectator] Table empty — leaving.");
                LeaveEmptyTableAsSpectator().Forget();
                return;
            }

            // Out of chips mid-session: put the buy-in in front of the player
            // instead of leaving them to find a "+" seat.
            if (reason == "busted")
                OfferBuyInAfterBustAsync(TableContext.TableId).Forget();
        }

        // Let the bust toast and the hand result be seen first.
        private const int BUST_BUYIN_DELAY_MS = 1500;
        // The seat can only be taken between hands. Waiting longer than this for the
        // current one to end, the moment has passed — "+" is still there.
        private const float BUST_BUYIN_MAX_WAIT_SECONDS = 120f;

        /// <summary>
        /// After busting: open the buy-in popup once, between hands. Always asks
        /// for the amount (alwaysAsk) — the stack before the final hand isn't
        /// something to re-buy without asking. Skipped if by then the player has
        /// left, sat down, or a request/claim is already under way.
        /// </summary>
        private async UniTaskVoid OfferBuyInAfterBustAsync(string tableId)
        {
            if (string.IsNullOrEmpty(tableId))
                return;

            var ct = this.GetCancellationTokenOnDestroy();

            if (await UniTask.Delay(BUST_BUYIN_DELAY_MS, cancellationToken: ct)
                             .SuppressCancellationThrow())
                return;

            float deadline = Time.realtimeSinceStartup + BUST_BUYIN_MAX_WAIT_SECONDS;
            while (TakeSeatFlow.IsHandRunning() && Time.realtimeSinceStartup < deadline)
            {
                if (await UniTask.Delay(500, cancellationToken: ct).SuppressCancellationThrow())
                    return;
            }

            bool stillWatchingHere = this != null &&
                                     IsSpectator &&
                                     TableContext.TableId == tableId &&
                                     !IsAwaitingBuyInApproval &&
                                     !TakeSeatFlow.IsInFlight &&
                                     !TakeSeatFlow.IsHandRunning();
            if (!stillWatchingHere)
            {
                Debug.Log("[Busted] Buy-in offer skipped — no longer applicable.");
                return;
            }

            Debug.Log("[Busted] Offering buy-in.");
            await TakeSeatFlow.ClaimSeatAsync(tableId, alwaysAsk: true);
        }

        /// Localized text per documented reason; null for one we don't know, so
        /// the caller can use the server's message instead.
        private static string MessageForSpectatorReason(string reason)
        {
            switch (reason)
            {
                case "stood_up": return GameMessages.StoodUpToSpectator;
                case "sit_out_expired": return GameMessages.SitOutExpired;
                case "busted": return GameMessages.BustedToSpectator;
                case "left_after_bb": return GameMessages.LeftAfterBigBlind;
                default: return null;
            }
        }

        /// Display name for a server game state (PRE_FLOP, FLOP…). Unknown states
        /// show as sent rather than as a missing key.
        private static string StreetName(string gameState)
        {
            if (string.IsNullOrEmpty(gameState)) return "";
            string key = "street." + gameState.ToLowerInvariant();
            return Loc.Has(key) ? Loc.Get(key) : gameState;
        }

        #endregion

        #region PLAYER CAME BACK

        private void OnPlayerCameBackReceived(string json)
        {
            var payload =
                JsonConvert.DeserializeObject<PlayerSittingOut_CameBackPayload>(json);

            if (payload == null)
                return;

            GameStateManager.Instance.SetPlayerSitOut(
                payload.playerId,
                false
            );
            GameStateManager.Instance.SetPlayerDisconnected(payload.playerId, false);

            // Broadcast about ANY player — another player's comeback must not
            // hide MY button (it left the local player stuck sitting out with
            // no way to return).
            if (payload.playerId == Auth.AuthManager.Instance.Session.Id)
                PokerTableUI.Instance.ComeBackButton.gameObject.SetActive(false);

            // Clear the seat badges now rather than waiting for the next
            // state_update, which only arrives when the next street resolves.
            int seat = GameStateManager.Instance.GetPlayerSeat(payload.playerId);

            if (PokerTableUI.Instance != null && seat >= 0)
            {
                PokerTableUI.Instance.HideSittingOutState(seat);
                PokerTableUI.Instance.HideDisconnectedIndicator(seat);
            }

            Debug.Log($"[CameBack] {payload.username} back in play | Seat: {seat}");
        }

        #endregion

        #region GAME CHAT

        private void OnGameChatReceived(string json)
        {
            Debug.Log($"[GameChat] Received: {json}");

            try
            {
                var payload =
                    JsonConvert.DeserializeObject<GameChatPayload>(json);

                if (payload == null)
                {
                    Debug.LogError("[GameChat] Payload NULL");
                    return;
                }

                if (ChatHandler.Instance != null)
                {
                    ChatHandler.Instance.AppendChatMessage(payload);
                }

                if (payload.senderId != GetCurrentPlayerId())
                    GameAudio.Play(SoundId.ChatMessage);

                Debug.Log(
                    $"[GameChat] {payload.username}: {payload.text}"
                );
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameChat] Parse Error: {e.Message}");
            }
        }

        #endregion

        #region Request State

        private void EmitRequestState(string tableId)
        {
            var payload = new RequestStatePayload
            {
                TableId = tableId
            };

            Debug.Log($"[StateSync] Request state: {tableId}");

            SocketManager.Instance.Emit(EVENT_REQUEST_STATE, payload);
        }

        #endregion



        //   CLINT TO SERVER

        #region PLAYER ACTION

        public void Fold() => SendPlayerAction("fold");

        public void Check() => SendPlayerAction("check");

        public void Call() => SendPlayerAction("call");

        public void AllIn() => SendPlayerAction("all_in");

        public void Raise(int amount)
        {
            SendPlayerAction("raise", amount);
        }


        private void SendPlayerAction(string type, int amount = 0)
        {
            if (!SocketManager.Instance.IsConnected)
                return;

            var payload = new Dictionary<string, object>
         {
          { "tableId", SocketManager.Instance.CurrentTableId },
          { "type", type }
          };

            if (type == "raise")
            {
                payload.Add("amount", amount);
            }

            SocketManager.Instance.Emit("player:action", payload);

            Debug.Log($"[Action] {type} emitted");
        }


        #endregion


        #region JACKPOT TRIGGERED
        private void OnJackpotTriggeredReceived(string json)
        {
            ShowJackpotInformationAsync(json).Forget();
        }

        private async UniTask ShowJackpotInformationAsync(string json)
        {
            try
            {
                var payload = JsonConvert.DeserializeObject<JackpotTriggeredPayload>(json);

                if (payload == null)
                    return;

                await UniTask.SwitchToMainThread();

                if (this == null || SocketManager.Instance == null)
                    return;

                if (string.IsNullOrWhiteSpace(payload.TableId) ||
                    payload.TableId != SocketManager.Instance.CurrentTableId)
                {
                    return;
                }

                if (Jackpotinformation.Instance == null)
                {
                    Debug.LogWarning(
                        "[Jackpot] Add Jackpotinformation to an active " +
                        "GameObject in the table scene.");
                    return;
                }

                GameAudio.Play(SoundId.Jackpot);
                Jackpotinformation.Instance.ShowInformation(payload);
            }
            catch (Exception e)
            {
                await UniTask.SwitchToMainThread();

                Debug.LogError(
                    "[Jackpot] Failed to display payout information: " +
                    e.Message);
            }
        }

        #endregion

        public void ToggleVoluntaryStraddle()
        {
            if (!_voluntaryStraddleAvailable || _straddleAckPending)
                return;

            if (SocketManager.Instance == null ||
                !SocketManager.Instance.IsConnected ||
                string.IsNullOrEmpty(SocketManager.Instance.CurrentTableId))
            {
                Debug.LogWarning("[Straddle] Socket or table unavailable");
                return;
            }

            bool requestedEnabled = !_voluntaryStraddleEnabled;

            _straddleAckPending = true;
            RefreshStraddleButton();

            SocketManager.Instance.Emit(
                EVENT_PLAYER_STRADDLE,
                new
                {
                    tableId = SocketManager.Instance.CurrentTableId,
                    enabled = requestedEnabled
                }
            );
        }

        private void OnStraddleAckReceived(string json)
        {
            try
            {
                var ack = JsonConvert.DeserializeObject<StraddleAckPayload>(json);
                if (ack == null || !_straddleAckPending)
                    return;

                _straddleAckPending = false;

                if (ack.Ok)
                {
                    _voluntaryStraddleEnabled = ack.Enabled;
                    Debug.Log($"[Straddle] Next hand enabled: {ack.Enabled}");
                }
                else
                {
                    Debug.LogWarning("[Straddle] Server rejected toggle: " + json);
                }

                RefreshStraddleButton();
            }
            catch (Exception e)
            {
                _straddleAckPending = false;
                RefreshStraddleButton();
                Debug.LogError("[Straddle] Ack parse failed: " + e);
            }
        }

        private void RefreshStraddleButton()
        {
            if (PokerTableUI.Instance == null)
                return;

            bool visible = _voluntaryStraddleAvailable && !IsSpectator;

            PokerTableUI.Instance.SetVoluntaryStraddleButton(
                visible,
                _voluntaryStraddleEnabled,
                _straddleAckPending
            );
        }




        #region Timeout

        private IEnumerator JoinTimeoutCoroutine()
        {
            yield return new WaitForSeconds(JOIN_TIMEOUT_SECONDS);

            if (_waitingForConfirmation)
            {
                HandleJoinFailure(
                    "Could not connect to the table. Please try again."
                );
            }
        }

        private void StopTimeoutCoroutine()
        {
            if (_timeoutCoroutine == null)
                return;

            StopCoroutine(_timeoutCoroutine);
            _timeoutCoroutine = null;
        }

        private IEnumerator ShowGameOverDelayed(float delay)
        {
            yield return new WaitForSeconds(delay);
            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.ShowGameOver();
        }

        #endregion

        #region Failure

        private void HandleJoinFailure(string message)
        {
            StopTimeoutCoroutine();

            _waitingForConfirmation = false;
            _pendingTableId = null;

            SocketManager.Instance.ClearCurrentTable();

            // A refused held-seat rejoin isn't a failure to report — the seat is
            // gone, so offer the buy-in instead.
            if (IsRejoiningHeldSeat)
            {
                _convertingInPlace = false;
                HeldSeatGone(message);
                return;
            }

            OnJoinFailed?.Invoke(message);

            Debug.LogWarning($"[TableJoinHandler] Failed: {message}");
        }

        #endregion

        #region Helpers

        private string GetCurrentPlayerId()
        {
            var mgr = Auth.AuthManager.Instance;

            return mgr != null
                ? mgr.Session.Id ?? string.Empty
                : string.Empty;
        }

        #endregion
    }
}