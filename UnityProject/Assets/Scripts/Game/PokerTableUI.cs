using System.Collections;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using ClubPoker.Core;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;

namespace ClubPoker.Game
{
    public class PokerTableUI : MonoBehaviour
    {
        public static PokerTableUI Instance { get; private set; }
        public Button PlusButton;
        public Text Hand_Name;
        public GameObject HandNameTextBG;
        public TextMeshProUGUI Variant_Name;
        [Header("Main Pot UI")]
        public TextMeshProUGUI mainPotText;
        public GameObject mainPotBG;

        public TextMeshProUGUI AnteText;

        [Header("Bomb Pot")]
        public GameObject BombPotBanner;
        public TextMeshProUGUI BombPotAmountText;

        private bool _isBombPotHand;

        [Header("Rake UI")]
        public Text rakeText;
        public GameObject rakePanel;

        [Header("Side Pot UI")]
        public Transform sidePotContainer;
        public GameObject sidePotLabelPrefab;

        [Header("Side Pot Results Popup")]
        public GameObject sidePotResultsPanel;         // small popup, inactive by default
        public TextMeshProUGUI sidePotResultsHeading;  // optional, defaults to "SIDE POTS"
        public Transform sidePotResultsContainer;      // rows parent (VerticalLayoutGroup)
        public GameObject sidePotResultRowPrefab;      // one row: username + amount
        public float sidePotResultsDuration = 4f;

        [Header("Dealer Button UI")]
        public RectTransform dealerButtonToken;

        [Header("Blind Indicators")]
        public RectTransform smallBlindIndicator;
        public RectTransform bigBlindIndicator;

        [Header("Player Count UI")]
        public Text playerCountText;

        [Header("Player Seat Prefab")]
        public PlayerProfile playerSeatPrefab;

        [Header("2 Player Slots")]
        public List<Transform> slots2Player = new List<Transform>();

        [Header("3 Player Slots")]
        public List<Transform> slots3Player = new List<Transform>();

        [Header("4 Player Slots")]
        public List<Transform> slots4Player = new List<Transform>();

        [Header("5 Player Slots")]
        public List<Transform> slots5Player = new List<Transform>();

        [Header("6 Player Slots")]
        public List<Transform> slots6Player = new List<Transform>();

        [Header("7 Player Slots")]
        public List<Transform> slots7Player = new List<Transform>();

        [Header("8 Player Slots")]
        public List<Transform> slots8Player = new List<Transform>();

        [Header("9 Player Slots")]
        public List<Transform> slots9Player = new List<Transform>();

        [Header("Join / Leave Animation")]
        public float joinLeaveAnimationDuration = 0.25f;

        [Header("Pause Overlay")]
        public GameObject pauseOverlay;
        public Text pauseReasonText;
        public Text pauseCountdownText;

        [Header("Waiting for Players Overlay")]
        public GameObject waitingForPlayersOverlay;

        [Header("Spectator")]
        public GameObject spectatorLabel;   // "Spectator" badge shown while watching

        [Header("Buy-in Authorization")]
        [Tooltip("Shown while our buy-in request waits for the host. Keep it clear " +
                 "of the seats and don't let it block taps.")]
        public GameObject buyInPendingBanner;
        [Tooltip("Optional — text inside the banner, filled from localization.")]
        public TextMeshProUGUI buyInPendingText;

        [Header("Empty Seats")]
        // Drawn into every slot of the current layout, so a 9-max table with two
        // players shows nine seats, not two. Shows "+" to someone without a seat
        // and "OPEN" to someone who already has one.
        public EmptySeatView emptySeatPrefab;

        private Coroutine pauseCountdownRoutine;

        private readonly List<GameObject> spawnedSidePots = new List<GameObject>();
        private readonly List<GameObject> spawnedSidePotResultRows = new List<GameObject>();
        private Coroutine sidePotResultsRoutine;
        private readonly List<PlayerProfile> spawnedSeats = new List<PlayerProfile>();
        private readonly Dictionary<int, PlayerProfile> seatViews = new Dictionary<int, PlayerProfile>();
        // Keyed by absolute seat number, same as seatViews — never by an index into
        // players[], which shifts as people come and go.
        private readonly Dictionary<int, EmptySeatView> emptySeatViews = new Dictionary<int, EmptySeatView>();
        private List<Transform> currentSlots = new List<Transform>();

        // game:state_update omits maxPlayers; fetched from the table detail on
        // entry so the seat layout uses the real table size (absolute seats fit).
        private int _tableMaxPlayers;
        private int _lastRenderedMaxPlayers = -1;

        private List<string> pendingMyCards;
        private bool tableRendered;

        // True while the "waiting for another player" overlay is up. Suppresses pot
        // display, which is meaningless with no hand in progress.
        private bool _waitingForPlayers;

        [Header("Game Status Text")]
        public TextMeshProUGUI gameStatusText;

        [Header("Winner UI")]
        public GameObject winnerPanel;
        public TextMeshProUGUI winnerText;
        private Coroutine runItWinnerHideRoutine;
        private bool runItOwnsWinnerPanel;

        [Header("PLOTooltip")]
        public GameObject PLOTooltipPanel;
        public TextMeshProUGUI PLOTooltipTitle;
        public TextMeshProUGUI PLOTooltipText;

        private string activeThinkingPlayerId;
        private string currentTimerPlayerId;
        private int currentTimerRound = -1;

        public Button ComeBackButton;
        // Label swaps to "I'm back" when the server sat us out after a drop, and
        // stays "Come Back" for an ordinary voluntary sit-out.
        public TextMeshProUGUI ComeBackButtonLabel;

        [Header("Reconnecting Overlay")]
        // Full-screen overlay shown while the socket is down. The per-seat
        // "Reconnecting 60s" keeps counting behind it.
        public GameObject reconnectingOverlay;        // The spinner inside it drives itself — put a UISpinner component on the
        // image and it starts and stops with the overlay.
        [Header("Voluntary Straddle")]
        public Button StraddleNextHandButton;
        public TextMeshProUGUI StraddleNextHandLabel;

        private int _lastStraddleSeat = -1;
        public bool Is_Sperator;
        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            ChipDisplayFormatter.SetBigBlind(0m);
        }
        private void OnEnable()
        {
            ChipDisplayFormatter.Changed += RefreshPotChipDisplays;
            RefreshPotChipDisplays();
            // GameEvents.OnPlayerThinking += ShowPlayerThinking;

            // My own drop reaches me through the socket state machine, never through
            // a server broadcast — I'm offline when it happens.
            SocketManager.OnCountdownTick += OnReconnectCountdownTick;

            TakeSeatFlow.OnInFlightChanged += OnTakeSeatInFlightChanged;

            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.OnStateChanged += OnSocketStateChanged;
                SocketManager.Instance.OnReconnectFailed += OnSocketReconnectFailed;
                SocketManager.Instance.OnRateLimited += OnSocketRateLimited;
            }

            if (NetworkMonitor.Instance != null)
            {
                NetworkMonitor.Instance.OnCameOnline += OnNetworkCameOnline;
                NetworkMonitor.Instance.OnWentOffline += OnNetworkWentOffline;
            }
        }

        private void Start()
        {
            // A new visit: a stack from an earlier one isn't an amount to buy in
            // with unasked.
            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.ForgetSeatStack();

            // Reflect current role on entry (Watch & Wait sets it before this scene loads).
            if (TableJoinHandler.Instance != null)
                SetSpectatorMode(TableJoinHandler.Instance.IsSpectator);

            // A request can outlive a scene load (re-entering the same table).
            SetBuyInPending(TableJoinHandler.Instance != null &&
                            TableJoinHandler.Instance.IsAwaitingBuyInApproval);

            // Show the variant straight away from the entry metadata; the first
            // state_update may not render (size unknown / empty table).
            UpdateVariantLabel(null);

            InitTable().Forget();


            ComeBackButton.onClick.AddListener(ComeBackButtonOnTap);

            if (StraddleNextHandButton != null)
            {
                StraddleNextHandButton.onClick.AddListener(OnStraddleNextHandClicked);
                StraddleNextHandButton.gameObject.SetActive(false);
            }

            PlusButton.onClick.AddListener(PlusButtonOnTap);

        }



        public void UpdateBombPot(bool isBombPotHand, int amount)
        {
            _isBombPotHand = isBombPotHand;

            if (BombPotBanner != null)
                BombPotBanner.SetActive(isBombPotHand);

            if (BombPotAmountText != null)
            {
                BombPotAmountText.gameObject.SetActive(isBombPotHand);
                BombPotAmountText.text = isBombPotHand
                    ? $"<color=#8CCCF9>Bomb Pot</color> <color=#FFFFFF>{amount}</color>"
                    : "";
            }

            ReapplyBlindIndicators();
        }
        private void OnStraddleNextHandClicked()
        {
            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.ToggleVoluntaryStraddle();
        }

        public void UpdateStraddleIndicator(int straddleSeat)
        {
            _lastStraddleSeat = straddleSeat;

            foreach (var pair in seatViews)
            {
                PlayerProfile profile = pair.Value;
                if (profile == null)
                    continue;

                if (straddleSeat >= 0 && profile.seatIndex == straddleSeat)
                    profile.ShowStraddle();
                else
                    profile.HideStraddle();
            }
        }

        public void SetVoluntaryStraddleButton(
            bool visible,
            bool enabled,
            bool waitingForAck)
        {
            if (StraddleNextHandButton == null)
                return;

            StraddleNextHandButton.gameObject.SetActive(visible);
            StraddleNextHandButton.interactable = visible && !waitingForAck;

            if (StraddleNextHandLabel != null)
            {
                StraddleNextHandLabel.text = waitingForAck
                    ? Loc.Get("updating")
                    : enabled
                        ? Loc.Get("straddle_next_hand_on")
                        : Loc.Get("straddle_next_hand_off");
            }
        }
        // game:state_update omits maxPlayers, so pull the real table size from the
        // detail endpoint FIRST (so the seat layout is right from the first render),
        // then request a full state — the join-confirmation state_update is consumed
        // for scene loading in TableJoinHandler, so we re-request to render everyone.


        void ComeBackButtonOnTap()
        {
            // Tapping while still offline used to do nothing at all — no emit, no
            // feedback — so the player kept pressing a dead button.
            if (SocketManager.Instance == null || !SocketManager.Instance.IsConnected)
            {
                ToastEvents.Show(GameMessages.StillReconnecting);
                return;
            }

            var payload = new Dictionary<string, object>
           {
            { "tableId", SocketManager.Instance.CurrentTableId }
            };

            SocketManager.Instance.Emit("player:come_back", payload);

            // Clear the local sit-out flag so the next your_turn isn't
            // auto-folded while the server confirmation is in flight.
            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.NotifyComeBackRequested();
        }

        private async UniTaskVoid InitTable()
        {
            await FetchTableMaxPlayers();

            await UniTask.Delay(500);

            if (StateSyncHandler.Instance != null)
                StateSyncHandler.Instance.RequestState();
        }

        /// <summary>
        /// Re-read the table size and re-sync. Needed when the table wasn't known at
        /// Start — a club table is entered before any join (the buy-in popup opens
        /// first), so the size fetch below finds nothing and RenderFullTable's
        /// size guard would then drop every state update: no seats, no waiting
        /// overlay, no status. Called once the seat is taken.
        /// </summary>
        public void RefreshTableSize() => InitTable().Forget();

        // One recovery fetch at a time — state updates arrive several a second and
        // each one would otherwise start its own.
        private bool _sizeFetchInFlight;

        /// <summary>Fetch the size after a state update was dropped for want of it,
        /// then re-sync so that state is rendered rather than waited for.</summary>
        private async UniTaskVoid RecoverTableSize()
        {
            _sizeFetchInFlight = true;

            try
            {
                await FetchTableMaxPlayers();

                if (_tableMaxPlayers > 0 && StateSyncHandler.Instance != null)
                    StateSyncHandler.Instance.RequestState();
            }
            finally
            {
                _sizeFetchInFlight = false;
            }
        }

        private async UniTask FetchTableMaxPlayers()
        {
            // TableContext is the table on screen. The socket's current table can be
            // a different one we're still seated at, so it's only the fallback.
            string tableId = TableContext.HasEntry
                ? TableContext.TableId
                : SocketManager.Instance?.CurrentTableId;

            if (string.IsNullOrEmpty(tableId))
                return;

            var detail = await Auth.AuthManager.Instance.GetTableDetailAsync(tableId);
            if (this != null && detail != null) SetBigBlindSize(detail.BigBlind);
            if (detail != null && detail.MaxPlayers > 0)
                _tableMaxPlayers = detail.MaxPlayers;
        }

        private void OnDisable()
        {
            ChipDisplayFormatter.Changed -= RefreshPotChipDisplays;
            //  GameEvents.OnPlayerThinking -= ShowPlayerThinking;

            SocketManager.OnCountdownTick -= OnReconnectCountdownTick;

            TakeSeatFlow.OnInFlightChanged -= OnTakeSeatInFlightChanged;

            if (SocketManager.Instance != null)
            {
                SocketManager.Instance.OnStateChanged -= OnSocketStateChanged;
                SocketManager.Instance.OnReconnectFailed -= OnSocketReconnectFailed;
                SocketManager.Instance.OnRateLimited -= OnSocketRateLimited;
            }

            if (NetworkMonitor.Instance != null)
            {
                NetworkMonitor.Instance.OnCameOnline -= OnNetworkCameOnline;
                NetworkMonitor.Instance.OnWentOffline -= OnNetworkWentOffline;
            }
        }

        // ------------------------------------------------------
        // MY OWN RECONNECT (socket state machine, not socket events)
        // ------------------------------------------------------

        // Last value from OnCountdownTick. The reconnect loop flips to Connecting on
        // every attempt, and without this that state change would wipe the countdown
        // text back to a bare "Reconnecting...".
        private int _reconnectSecondsRemaining;

        private void OnSocketStateChanged(SocketConnectionState state)
        {
            switch (state)
            {
                case SocketConnectionState.Reconnecting:
                    _sawReconnect = true;
                    _awaitingStateAfterReconnect = false;
                    ShowMyReconnecting(_reconnectSecondsRemaining);
                    SetReconnectNowVisible(false);
                    SetReconnectingOverlay(true);

                    // Deliberately NOT clearing turn timers here.
                    //
                    // Clearing them meant that reconnecting during an OPPONENT's turn
                    // left their bar gone: no your_turn is sent (it isn't our turn),
                    // so nothing restored it until the next state_update — and if one
                    // didn't arrive, never. An opponent's bar drifting by a second is
                    // cosmetic; losing it entirely is not.
                    //
                    // Our own bar is safe: your_turn carries turnEndsAt and forces a
                    // restart with the true remaining time.
                    break;

                case SocketConnectionState.Connected:
                    _reconnectSecondsRemaining = 0;
                    HideMyReconnecting();
                    SetReconnectNowVisible(false);
                    SetReconnectingOverlay(false);

                    HardResetForReconnect();

                    if (_sawReconnect)
                    {
                        _sawReconnect = false;
                        WaitForStateAfterReconnect().Forget();
                    }
                    break;

                case SocketConnectionState.Disconnected:
                    _awaitingStateAfterReconnect = false;

                    // Auto-retry gave up, but the server may still be holding the
                    // seat. Keep the overlay up — OnSocketReconnectFailed decides
                    // whether to wait for the network or exit.
                    ShowMyReconnecting(0);
                    SetReconnectNowVisible(true);
                    SetReconnectingOverlay(true);
                    break;
            }
        }

        // Socket exhausted its 12 retries while the network was still down.
        private bool _socketGaveUp;

        private void SetReconnectNowVisible(bool socketGaveUp)
        {
            _socketGaveUp = socketGaveUp;
        }

        /// <summary>
        /// Reconnecting isn't a decision the player should have to make, so retry
        /// automatically the moment the network is back — no button. Getting out of
        /// sit-out afterwards IS a decision, and that's what ComeBackButton is for.
        /// </summary>
        // NetworkMonitor sees the drop long before the socket's ping timeout does,
        // so it starts the reconnect (and therefore the overlay) straight away.
        private void OnNetworkWentOffline()
        {
            if (SocketManager.Instance != null)
                SocketManager.Instance.NotifyNetworkLost();
        }

        private void OnNetworkCameOnline()
        {
            if (!_socketGaveUp || _exitingConnectionLost || SocketManager.Instance == null)
                return;

            if (SocketManager.Instance.IsConnected)
            {
                _socketGaveUp = false;
                return;
            }

            Debug.Log("[PokerTableUI] Network back — reconnecting automatically.");
            _socketGaveUp = false;
            ToastEvents.Show(GameMessages.Reconnecting);
            SocketManager.Instance.RetryReconnectNow();
        }

        // Coroutines don't run while the screen is locked and a network that never
        // dropped never fires OnCameOnline, so unlocking is its own retry trigger.
        private void OnApplicationPause(bool paused)
        {
            if (paused || _exitingConnectionLost || SocketManager.Instance == null)
                return;

            if (SocketManager.Instance.State != SocketConnectionState.Disconnected ||
                string.IsNullOrEmpty(SocketManager.Instance.CurrentTableId))
                return;

            // Offline: OnNetworkCameOnline retries once the network is back.
            if (NetworkMonitor.Instance != null && !NetworkMonitor.Instance.IsOnline)
                return;

            Debug.Log("[PokerTableUI] Resumed with the socket down — reconnecting.");
            SocketManager.Instance.RetryReconnectNow();
        }

        private void OnSocketReconnectFailed()
        {
            // Offline is worth waiting out: the seat may still be held and
            // OnNetworkCameOnline retries. With a network and no connection, nothing
            // else would ever clear the overlay.
            if (NetworkMonitor.Instance != null && !NetworkMonitor.Instance.IsOnline)
                return;

            Debug.LogWarning("[PokerTableUI] Connection lost: socket gave up reconnecting while online.");
            ExitConnectionLost().Forget();
        }

        // Socket back, table gone: a closed table sends no game:state_update for the
        // request made on re-auth, so the screen would sit frozen. Any snapshot
        // arriving (RenderFullTable) clears this.
        private const int STATE_AFTER_RECONNECT_TIMEOUT_MS = 10000;
        private bool _sawReconnect;
        private bool _awaitingStateAfterReconnect;
        private int _stateWaitId;

        private async UniTaskVoid WaitForStateAfterReconnect()
        {
            _awaitingStateAfterReconnect = true;
            int waitId = ++_stateWaitId;

            await UniTask.Delay(STATE_AFTER_RECONNECT_TIMEOUT_MS);

            if (this == null || waitId != _stateWaitId || !_awaitingStateAfterReconnect)
                return;

            Debug.LogWarning("[PokerTableUI] No game:state_update after reconnect — leaving the table.");
            ExitConnectionLost().Forget();
        }

        private bool _exitingConnectionLost;

        // Long enough to read the toast before the screen changes.
        private const int CONNECTION_LOST_EXIT_DELAY_MS = 1500;

        /// <summary>
        /// Leaves the screen, not the seat: no /leave is sent, so if the server is
        /// still holding it, re-entering the table resumes.
        /// </summary>
        private async UniTaskVoid ExitConnectionLost(string message = null)
        {
            if (_exitingConnectionLost)
                return;

            _exitingConnectionLost = true;
            _awaitingStateAfterReconnect = false;

            ToastEvents.Show(message ?? GameMessages.ConnectionLost);

            if (ReconnectHandler.Instance != null)
                ReconnectHandler.Instance.ClearReconnectState();

            if (SocketManager.Instance != null)
                SocketManager.Instance.Disconnect();

            await UniTask.Delay(CONNECTION_LOST_EXIT_DELAY_MS);

            if (this == null)
                return;

            if (GameStateManager.Instance != null)
                GameStateManager.Instance.Clear();

            TableExitRouter.GoBackAndClear();
        }

        /// <summary>
        /// The server is refusing logins for a while, so no reconnect can work —
        /// the overlay would sit there with nothing to wait for. Leave the screen
        /// (not the seat) and say why; the player can come back once it lifts.
        /// Only while the table actually needs the socket: a rate limit hit on
        /// some unrelated connect while seated and connected changes nothing here.
        /// </summary>
        private void OnSocketRateLimited()
        {
            if (SocketManager.Instance != null && SocketManager.Instance.IsConnected)
                return;

            Debug.LogWarning("[PokerTableUI] Connection lost: socket login rate-limited.");
            // Plain "Connection lost": the player didn't try to log in, so a "too many
            // login attempts" message is wrong here. SocketManager reconnects by
            // itself once the server's block lifts.
            ExitConnectionLost().Forget();
        }

        private void SetReconnectingOverlay(bool visible)
        {
            if (reconnectingOverlay != null)
                reconnectingOverlay.SetActive(visible);
        }

        /// <summary>
        /// One label for every sit-out. It used to read "I'm back" or "Come Back"
        /// depending on sitOutHandsRemaining, on the basis that only a server-forced
        /// sit-out after a drop carried a count. The server sends the count for
        /// voluntary sit-outs too now, so it no longer tells the two apart — and the
        /// distinction was never worth a second wording.
        ///
        /// The hands left are deliberately NOT on the button: the seat already
        /// carries a timer, and a second number next to it competes with it for the
        /// same glance.
        /// </summary>
        public void SetComeBackLabel()
        {
            if (ComeBackButtonLabel != null)
                ComeBackButtonLabel.text = Loc.Get("im_back");
        }

        private void OnReconnectCountdownTick(int secondsRemaining)
        {
            _reconnectSecondsRemaining = secondsRemaining;
            ShowMyReconnecting(secondsRemaining);
        }

        // My own drop is communicated by the full-screen reconnecting overlay alone
        // — no per-seat badge and no countdown, matching the reference game. The
        // seconds were a guess anyway: the client's 60s window bears no relation to
        // how long the server actually holds the seat.
        //
        // PlayerProfile.ShowReconnecting/HideReconnecting are left intact so the
        // badge can be switched back on by restoring these two calls.
        private void ShowMyReconnecting(int secondsRemaining)
        {
            // PlayerProfile mySeat = GetMySeatView();
            // if (mySeat != null) mySeat.ShowReconnecting(secondsRemaining);
        }

        private void HideMyReconnecting()
        {
            // PlayerProfile mySeat = GetMySeatView();
            // if (mySeat != null) mySeat.HideReconnecting();
        }

        private PlayerProfile GetMySeatView()
        {
            if (GameStateManager.Instance == null || Auth.AuthManager.Instance == null)
                return null;

            string myId = Auth.AuthManager.Instance.Session?.Id;
            if (string.IsNullOrEmpty(myId))
                return null;

            int seat = GameStateManager.Instance.GetPlayerSeat(myId);
            if (seat < 0)
                return null;

            return seatViews.TryGetValue(seat, out PlayerProfile view) ? view : null;
        }
        // ------------------------------------------------------
        // FULL TABLE RENDER
        // ------------------------------------------------------
        // Logs every write: the round display kept showing a stale value and there
        // was no way to see which call produced it.
        public void SetGameStatus(string text)
        {
            if (gameStatusText != null)
                gameStatusText.text = text;
        }

        // Toggle the "Spectator" badge when watching vs seated.
        public void SetSpectatorMode(bool isSpectator)
        {
            if (spectatorLabel != null)
                spectatorLabel.SetActive(isSpectator);

            Is_Sperator = isSpectator;
            // The role decides "+" vs OPEN, and it can change with no state_update
            // of its own — standing up, or being moved to spectator. Without this
            // the seats keep the old marker until the next snapshot lands.
            SyncEmptySeats();
        }

        /// <summary>
        /// "Waiting for host approval" — stays up for as long as the request is
        /// pending (a toast was gone before the host even saw it). The Spectator
        /// badge hides meanwhile: the banner already says we're not seated, and
        /// two labels about the same state is one too many.
        /// </summary>
        public void SetBuyInPending(bool pending)
        {
            if (buyInPendingBanner != null)
            {
                buyInPendingBanner.SetActive(pending);

                if (pending && buyInPendingText != null)
                    buyInPendingText.text = GameMessages.BuyInAuthWaiting;
            }

            if (spectatorLabel != null && TableJoinHandler.Instance != null)
                spectatorLabel.SetActive(!pending && TableJoinHandler.Instance.IsSpectator);


            Is_Sperator = TableJoinHandler.Instance.IsSpectator;
            // Empty seats show "+" to a spectator — tapping one while waiting would
            // only be refused, so let the seats redraw for the new state.
            SyncEmptySeats();
        }

        public void ShowGameOver()
        {
            if (winnerPanel == null || winnerText == null) return;
            winnerText.text = $"<color=#FF4444>{Loc.Get("game_over")}</color>";
            winnerPanel.SetActive(true);

            if (SocketManager.Instance != null)
                SocketManager.Instance.Disconnect();

            if (UnityBotRunner.Instance != null)
                UnityBotRunner.Instance.StopBots();
        }

        public void ShowWinner(string username, int potWon, string handName = null)
        {
            if (winnerPanel == null || winnerText == null) return;

            runItOwnsWinnerPanel = false;
            if (runItWinnerHideRoutine != null) StopCoroutine(runItWinnerHideRoutine);
            string hand = !string.IsNullOrEmpty(handName) ? $"  <color=#AAAAAA>({handName})</color>" : "";
            winnerText.text = $"<color=#8CCCF9>{Loc.Get("winner")}</color>  <color=#FFD700>{username}</color>  <color=#FFFFFF>{potWon}</color>{hand}";
            winnerPanel.SetActive(true);

            runItWinnerHideRoutine = StartCoroutine(HideWinnerAfterDelay(3f));
        }

        public void ShowRunItStatus(string message)
        {
            if (winnerPanel == null || winnerText == null) return;
            if (runItWinnerHideRoutine != null) StopCoroutine(runItWinnerHideRoutine);
            runItWinnerHideRoutine = null;
            runItOwnsWinnerPanel = true;
            winnerText.text = message;
            winnerPanel.SetActive(true);
        }

        public void ShowRunItBoardResult(int runNumber, int runCount, string winner, string handName)
        {
            ShowRunItStatus($"{Loc.Get("board")} {runNumber}/{runCount}  {winner ?? ""}  {handName ?? ""}");
        }

        public void ClearRunItStatus()
        {
            if (!runItOwnsWinnerPanel) return;
            runItOwnsWinnerPanel = false;
            if (winnerPanel != null) winnerPanel.SetActive(false);
        }

        private IEnumerator HideWinnerAfterDelay(float delay)
        {
            yield return new WaitForSeconds(delay);
            if (winnerPanel != null)
                winnerPanel.SetActive(false);
        }
        public void RenderFullTable(GameStateUpdatePayload state)
        {
            if (state == null || state.Players == null)
                return;

            _awaitingStateAfterReconnect = false;

            // Before the early returns below — they used to skip the label, leaving
            // it blank at an empty table or while the table size was still unknown.
            UpdateVariantLabel(state);

            // Nobody is seated, yet the snapshot still carries a finished hand:
            // gameState ROUND_END, a round number, a full board. That's the LAST
            // hand played at this table, replayed to whoever asks for state before
            // a new one starts — a club table that has been used before hands it to
            // every arrival. Rendering it puts five dead cards on an empty felt.
            //
            // No players means no game, so show the table as what it is: empty and
            // waiting. The next real state_update (once someone sits) renders
            // normally.
            if (state.Players.Count == 0)
            {
                ClearSeatPrefabs();
                _lastRenderedMaxPlayers = -1;

                if (CommunityCardsUI.Instance != null)
                    CommunityCardsUI.Instance.ClearBoard();

                UpdateMainPot(0);
                SetWaitingForPlayers(true);

                // The seats still get drawn. A spectator at a table everyone has
                // left is exactly who needs the "+" — returning before this used to
                // leave them on a bare felt with no way to sit down.
                //
                // Only a real table size will do: GetMaxPlayersFromState falls back
                // to the player count, which is zero here, and would lay out a
                // two-seat table for a 9-max one.
                int emptyTableSize = state.MaxPlayer > 0 ? state.MaxPlayer : _tableMaxPlayers;

                if (emptyTableSize > 0)
                {
                    currentSlots = GetSlotsByMaxPlayers(emptyTableSize);
                    BuildEmptySeats();
                    SyncEmptySeats();
                }

                tableRendered = false;
                return;
            }

            // Don't render with a guessed (count-based) layout before the real table
            // size is known — otherwise a wrong-size layout flashes, then rebuilds when
            // maxPlayers (from the detail fetch) arrives. Wait for the real size.
            if (state.MaxPlayer <= 0 && _tableMaxPlayers <= 0)
            {
                // Dropping state updates forever is the worse failure: an entry path
                // where the table wasn't known at Start (club buy-in) would show an
                // empty felt with no seats and no overlay. Go and get the size.
                if (!_sizeFetchInFlight)
                    RecoverTableSize().Forget();

                return;
            }

            int maxPlayers = GetMaxPlayersFromState(state);

            // Seats are absolute, and the server doesn't reuse low seat numbers when
            // someone leaves — so a two-handed table can legitimately be sitting in
            // seats 0 and 5. A layout too small for the highest occupied seat used to
            // drop that player silently: no profile on the felt, while their actions
            // and the pot kept updating. Grow to fit instead.
            maxPlayers = Mathf.Max(maxPlayers, HighestSeat(state) + 1);

            // If the layout size changed (e.g. the real maxPlayers arrived after a
            // count-based first render), clear and rebuild so seats re-parent to the
            // new slot-set instead of overlapping the old positions.
            if (maxPlayers != _lastRenderedMaxPlayers)
            {
                ClearSeatPrefabs();
                _lastRenderedMaxPlayers = maxPlayers;
            }

            currentSlots = GetSlotsByMaxPlayers(maxPlayers);
            BuildEmptySeats();

            string myPlayerId = Auth.AuthManager.Instance.Session.Id;
            int holeCount = HoleCardCount(state.Variant);

            foreach (var player in state.Players)
            {
                int seat = player.Seat;

                if (seat < 0 || seat >= currentSlots.Count)
                {
                    // Shouldn't happen now the layout grows to the highest seat — if
                    // it does, the slot lists in the inspector are short for this
                    // table size, and a player is missing from the felt.
                    Debug.LogError($"[PokerTableUI] No slot for seat {seat} " +
                                   $"({player.Username}) in a {currentSlots.Count}-slot " +
                                   "layout — player not rendered.");
                    continue;
                }

                PlayerProfile view;

                if (seatViews.TryGetValue(seat, out view))
                {
                    view.Bind(player); // update only
                }
                else
                {
                    view = Instantiate(playerSeatPrefab, currentSlots[seat]);

                    view.transform.localPosition = Vector3.zero;
                    view.transform.localRotation = Quaternion.identity;
                    view.transform.localScale = Vector3.one;

                    view.Bind(player);

                    spawnedSeats.Add(view);
                    seatViews[seat] = view;
                }

                // Show card backs for OTHER players that have been dealt in — driven
                // by cardsDealt so spectators (no your_cards) still see opponents'
                // holdings. The local player's own cards come via game:your_cards.
                if (player.Id != myPlayerId && player.CardsDealt && holeCount > 0)
                    view.ShowCardBacks(holeCount);
            }

            // Remove views for seats no longer present (player left or changed seat)
            // so departed players don't linger and the same name can't show twice.
            var incomingSeats = new HashSet<int>();
            foreach (var player in state.Players)
                incomingSeats.Add(player.Seat);

            var staleSeats = new List<int>();
            foreach (var seat in seatViews.Keys)
                if (!incomingSeats.Contains(seat))
                    staleSeats.Add(seat);

            foreach (var seat in staleSeats)
            {
                if (seatViews[seat] != null)
                {
                    // A seat that was mid-reconnect and has now vanished from
                    // players[] means the server gave up on them. Show "Disconnected"
                    // for a beat so the drop reads as a drop, then remove — otherwise
                    // they'd blink out mid-countdown with no explanation.
                    spawnedSeats.Remove(seatViews[seat]);

                    if (seatViews[seat].IsShowingDisconnected)
                        StartCoroutine(RemoveDisconnectedSeat(seatViews[seat]));
                    else
                        Destroy(seatViews[seat].gameObject);
                }
                seatViews.Remove(seat);
            }

            // After the prune, so a seat freed by this very update turns into "+"
            // (or OPEN) in the same frame the player card leaves it.
            SyncEmptySeats();

            tableRendered = true;

            // Show the "waiting for another player" overlay until enough players are
            // seated to start a hand. Count-based, not gameState — you can be alone at
            // ROUND_END too. Hide the round status while waiting so stale "Round N:STATE"
            // doesn't show before the game starts.
            bool waitingForPlayers = state.Players.Count < 2;

            if (waitingForPlayersOverlay != null)
                waitingForPlayersOverlay.SetActive(waitingForPlayers && SHOW_WAITING_OVERLAY);

            if (gameStatusText != null)
                gameStatusText.gameObject.SetActive(!waitingForPlayers);

            // Remembered because UpdateMainPot is called AFTER RenderFullTable in the
            // state_update handler — hiding the pot here alone was undone a moment
            // later by the pot update.
            _waitingForPlayers = waitingForPlayers;

            // No hand in progress means no pot. UpdateMainPot only hides on a zero
            // amount, so a pot left over from the last hand kept showing behind the
            // waiting overlay.
            if (waitingForPlayers)
            {
                if (mainPotBG != null) mainPotBG.SetActive(false);
                if (mainPotText != null) mainPotText.text = "";
                HideSidePots();
                HideSidePotResults();

                // The hand cannot continue with fewer than two players, so any turn
                // in progress is over. The action buttons used to stay up after the
                // opponent left — pressing one sent an action for a hand the server
                // had already ended, and came back an error.
                if (TurnManager.Instance != null)
                    TurnManager.Instance.EndTurn();

                HideAllThinkingAndTimers();
            }

            // Keep the spectator badge in sync with the current role every render —
            // covers join, spectator→seat conversion, stand-up, and game start.
            if (TableJoinHandler.Instance != null)
                SetSpectatorMode(TableJoinHandler.Instance.IsSpectator);

            UpdatePlayerCountUI(state.Players.Count, maxPlayers);
            UpdateStraddleIndicator(_lastStraddleSeat);
            if (pendingMyCards != null && pendingMyCards.Count > 0)
            {
                ShowMyPrivateCards(pendingMyCards);
            }
        }

        /// <summary>
        /// Partial state_updates can omit variant; writing that straight to the label
        /// blanked it mid-game. Fall back to the last known variant, then the table
        /// metadata from the entry screen, and never overwrite with an empty value.
        /// </summary>
        private void UpdateVariantLabel(GameStateUpdatePayload state)
        {
            if (Variant_Name == null)
                return;

            string variant = state?.Variant;

            if (string.IsNullOrEmpty(variant) && GameStateManager.Instance != null)
                variant = GameStateManager.Instance.Variant
                       ?? GameStateManager.Instance.CurrentState?.Variant;

            if (string.IsNullOrEmpty(variant))
                variant = TableContext.Info?.Variant;

            if (string.IsNullOrEmpty(variant))
                return;

            Variant_Name.text = VariantUtils.ToDisplayName(variant);
        }

        private int HoleCardCount(string variant)
        {
            switch (variant)
            {
                case "texas_holdem": return 2;
                case "omaha":
                case "plo4": return 4;
                case "plo6":
                case "omaha_six": return 6;
                default: return 2;
            }
        }

        /// <summary>Highest seat index actually occupied, -1 when nobody is.</summary>
        private static int HighestSeat(GameStateUpdatePayload state)
        {
            int highest = -1;

            if (state.Players == null)
                return highest;

            foreach (var player in state.Players)
                if (player != null && player.Seat > highest)
                    highest = player.Seat;

            return highest;
        }

        private int GetMaxPlayersFromState(GameStateUpdatePayload state)
        {
            if (state.MaxPlayer > 0)
                return state.MaxPlayer;

            // Real table size from the detail fetch — keeps absolute seats in range.
            if (_tableMaxPlayers > 0)
                return _tableMaxPlayers;

            int count = state.Players != null ? state.Players.Count : 4;

            if (count <= 2) return 2;
            if (count == 3) return 3;
            if (count == 4) return 4;
            if (count == 5) return 5;
            if (count <= 6) return 6;
            if (count <= 7) return 7;
            if (count <= 8) return 8;

            return 9;
        }

        private List<Transform> GetSlotsByMaxPlayers(int maxPlayers)
        {
            switch (maxPlayers)
            {
                case 2: return slots2Player;
                case 3: return slots3Player;
                case 4: return slots4Player;
                case 5: return slots5Player;
                case 6: return slots6Player;
                case 7: return slots7Player;
                case 8: return slots8Player;
                case 9: return slots9Player;
                default:
                    Debug.LogWarning($"[PokerTableUI] Unsupported maxPlayers {maxPlayers}, fallback 4");
                    return slots4Player;
            }
        }

        private void ClearSeatPrefabs()
        {
            foreach (var seat in spawnedSeats)
            {
                if (seat != null)
                    Destroy(seat.gameObject);
            }

            spawnedSeats.Clear();
            seatViews.Clear();

            ClearEmptySeats();
        }

        /// <summary>
        /// One marker per slot of the current layout, built with it and kept for as
        /// long as it lasts. They're toggled, never respawned: creating and
        /// destroying them per state_update would churn every frame of a hand, and
        /// a tap could land on an object being destroyed.
        /// </summary>
        private void BuildEmptySeats()
        {
            if (emptySeatPrefab == null || currentSlots == null)
                return;

            // Already built for this layout. Count is the check, since the slot set
            // is swapped wholesale when the table size changes.
            if (emptySeatViews.Count == currentSlots.Count)
                return;

            ClearEmptySeats();

            for (int seat = 0; seat < currentSlots.Count; seat++)
            {
                if (currentSlots[seat] == null)
                    continue;

                EmptySeatView view = Instantiate(emptySeatPrefab, currentSlots[seat]);

                view.transform.localPosition = Vector3.zero;
                view.transform.localRotation = Quaternion.identity;
                view.transform.localScale = Vector3.one;

                // Behind the player card, which shares this slot — an occupied seat
                // must never have a marker drawn over it.
                view.transform.SetAsFirstSibling();

                view.Init(seat, OnEmptySeatTapped);
                emptySeatViews[seat] = view;
            }
        }

        /// <summary>
        /// Which marker each empty seat shows. The split is by viewer, not by seat:
        /// a seated player can't take a second seat, so every empty seat reads as
        /// "this table has room" — only someone with no seat gets the "+".
        /// </summary>
        private void SyncEmptySeats()
        {
            if (emptySeatViews.Count == 0)
                return;

            bool canSit = TableJoinHandler.Instance != null
                       && TableJoinHandler.Instance.IsSpectator;

            // A buy-in request already with the host counts as claiming: "+" stays
            // visible but can't start a second request.
            bool claiming = TakeSeatFlow.IsInFlight ||
                            (TableJoinHandler.Instance != null &&
                             TableJoinHandler.Instance.IsAwaitingBuyInApproval);

            foreach (var pair in emptySeatViews)
            {
                if (pair.Value == null)
                    continue;

                bool occupied = seatViews.ContainsKey(pair.Key);

                pair.Value.SetState(occupied ? EmptySeatState.Hidden
                                    : canSit ? EmptySeatState.Plus
                                                  : EmptySeatState.Open);

                pair.Value.SetInteractable(!claiming);
            }
        }

        /// <summary>
        /// Every seat at the table is taken — no "+" anywhere. False while the
        /// seats haven't been drawn yet (size unknown), so nothing that depends on
        /// "full" shows before the table does.
        /// </summary>
        public bool IsTableFull
        {
            get
            {
                if (emptySeatViews.Count == 0)
                    return false;

                foreach (var pair in emptySeatViews)
                {
                    if (!seatViews.ContainsKey(pair.Key))
                        return false;
                }

                return true;
            }
        }

        private void ClearEmptySeats()
        {
            foreach (var pair in emptySeatViews)
            {
                if (pair.Value != null)
                    Destroy(pair.Value.gameObject);
            }

            emptySeatViews.Clear();
        }

        /// <summary>
        /// The tapped seat number goes no further than this log. /join takes a
        /// buy-in and nothing else, so the server picks the seat — the player lands
        /// wherever it puts them, and the next state_update draws that.
        /// </summary>
        /// <summary>Raised when "+" is tapped on a club table that has no engine table
        /// yet — only the club buy-in can create it, so TableMenuController reopens
        /// that instead of the plain take-seat flow.</summary>
        public static event System.Action ClubBuyInRequested;

        /// <summary>Open the club buy-in without a "+" tap: the table being watched
        /// closed and the seat has to be bought at a fresh one.</summary>
        public static void RequestClubBuyIn() => ClubBuyInRequested?.Invoke();

        /// <summary>
        /// A club table nobody has started: draw its empty seats from the row's size
        /// (there's no state_update to draw them from) so the "+" is there to buy in
        /// with. False if the size isn't known — nothing could be drawn.
        /// </summary>
        public bool ShowEmptyTableForBuyIn(int maxPlayers)
        {
            if (maxPlayers <= 0 || emptySeatPrefab == null)
                return false;

            _tableMaxPlayers = maxPlayers;
            currentSlots = GetSlotsByMaxPlayers(maxPlayers);
            if (currentSlots == null)
                return false;

            // A table that closed while we watched leaves its players, board and pot
            // on screen, and no further state arrives to remove them.
            ClearSeatPrefabs();
            _lastRenderedMaxPlayers = -1;

            if (CommunityCardsUI.Instance != null)
                CommunityCardsUI.Instance.ClearBoard();

            UpdateMainPot(0);

            BuildEmptySeats();
            SyncEmptySeats();
            SetWaitingForPlayers(true);
            return true;
        }

        private void OnEmptySeatTapped(int seat)
        {
            string tableId = SocketManager.Instance != null
                ? SocketManager.Instance.CurrentTableId
                : null;

            // The join to a closed club table failed, so the socket has no table.
            // Claim with the one on screen; the claim re-checks the club row.
            if (string.IsNullOrEmpty(tableId) && TableContext.IsClub && ClubSeatFlow.Row == null)
                tableId = TableContext.TableId;

            // No table behind this club row yet: the club buy-in creates it.
            if (string.IsNullOrEmpty(tableId) && TableContext.IsClub && ClubSeatFlow.Row != null)
            {
                Debug.Log($"[EmptySeat] '+' tapped on seat {seat} — club table not started, opening club buy-in");
                ClubBuyInRequested?.Invoke();
                return;
            }

            Debug.Log($"[EmptySeat] '+' tapped on seat {seat} — claiming (server picks the seat)");

            TakeSeatFlow.ClaimSeatAsync(tableId).Forget();
        }

        // Grey the "+" out while a claim runs, and restore it if the claim fails.
        private void OnTakeSeatInFlightChanged(bool inFlight)
        {
            foreach (var pair in emptySeatViews)
            {
                if (pair.Value != null)
                    pair.Value.SetInteractable(!inFlight);
            }
        }

        private void UpdatePlayerCountUI(int current, int max)
        {
            if (playerCountText != null)
                playerCountText.text = Loc.Get("players_count", ("count", $"{current}/{max}"));
        }


        // One running join/leave animation per seat. StopCoroutine(nameof(...)) never
        // stopped anything here — the coroutines are started from an IEnumerator, so
        // they can only be stopped through the handle StartCoroutine returns.
        private readonly Dictionary<int, Coroutine> seatAnimations = new Dictionary<int, Coroutine>();

        private void StopSeatAnimation(int seat)
        {
            if (seatAnimations.TryGetValue(seat, out Coroutine running) && running != null)
                StopCoroutine(running);

            seatAnimations.Remove(seat);
        }

        public void ShowPlayerJoinAnimation(int seat)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view) && view != null)
            {
                view.gameObject.SetActive(true);
                StopSeatAnimation(seat);
                seatAnimations[seat] = StartCoroutine(AnimateJoin(view.gameObject, seat));
                Debug.Log($"[PokerTableUI] Player Join Animation -> Seat {seat}");
            }
        }

        private IEnumerator AnimateJoin(GameObject target, int seat)
        {
            if (target == null)
            {
                seatAnimations.Remove(seat);
                yield break;
            }

            float timer = 0f;
            target.transform.localScale = Vector3.zero;

            while (timer < joinLeaveAnimationDuration)
            {
                timer += Time.deltaTime;
                float t = timer / joinLeaveAnimationDuration;
                target.transform.localScale = Vector3.Lerp(Vector3.zero, Vector3.one, t);
                yield return null;

                // The seat can be destroyed mid-animation (leave table, quit, scene
                // unload) — the coroutine keeps running for one more frame after that.
                if (target == null)
                {
                    seatAnimations.Remove(seat);
                    yield break;
                }
            }

            target.transform.localScale = Vector3.one;
            seatAnimations.Remove(seat);
        }

        public void ShowPlayerLeaveAnimation(int seat)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view) && view != null)
            {
                StopSeatAnimation(seat);
                seatAnimations[seat] = StartCoroutine(AnimateLeave(view.gameObject, seat));
                Debug.Log($"[PokerTableUI] Player Leave Animation -> Seat {seat}");
            }
        }

        private IEnumerator AnimateLeave(GameObject target, int seat)
        {
            if (target == null)
            {
                seatAnimations.Remove(seat);
                yield break;
            }

            float timer = 0f;
            Vector3 startScale = target.transform.localScale;

            while (timer < joinLeaveAnimationDuration)
            {
                timer += Time.deltaTime;
                float t = timer / joinLeaveAnimationDuration;
                target.transform.localScale = Vector3.Lerp(startScale, Vector3.zero, t);
                yield return null;

                // Same as AnimateJoin: the seat may be gone before the fade finishes.
                if (target == null)
                {
                    seatViews.Remove(seat);
                    spawnedSeats.RemoveAll(x => x == null);
                    seatAnimations.Remove(seat);
                    yield break;
                }
            }

            seatAnimations.Remove(seat);
            seatViews.Remove(seat);
            spawnedSeats.RemoveAll(x => x == null || x.gameObject == target);

            Destroy(target);

            UpdatePlayerCount();
            RefreshSeatAvailability();

            Debug.Log($"[PokerTableUI] Player removed from Seat {seat}");
        }

        // How long the departed seat holds on "Disconnected" before it's destroyed.
        private const float DISCONNECTED_REMOVE_DELAY = 1.5f;

        private IEnumerator RemoveDisconnectedSeat(PlayerProfile view)
        {
            if (view == null)
                yield break;

            view.MarkDisconnectedAndRemove();

            yield return new WaitForSeconds(DISCONNECTED_REMOVE_DELAY);

            if (view != null)
                Destroy(view.gameObject);

            UpdatePlayerCount();
            RefreshSeatAvailability();
        }

        /// <summary>
        /// Hide everything that describes a game in progress — the waiting overlay
        /// and the round status line. Used before the player has joined at all (club
        /// tables open on a buy-in popup with no socket join behind it), where both
        /// would otherwise sit there showing whatever the scene was saved with.
        ///
        /// Not the same as SetWaitingForPlayers(false), which *shows* the status line
        /// on the grounds that a game is running.
        /// </summary>
        public void HideGameStatus()
        {
            if (waitingForPlayersOverlay != null)
                waitingForPlayersOverlay.SetActive(false);

            if (gameStatusText != null)
                gameStatusText.gameObject.SetActive(false);
        }

        public void SetWaitingForPlayers(bool waiting)
        {
            if (waitingForPlayersOverlay != null)
                waitingForPlayersOverlay.SetActive(waiting && SHOW_WAITING_OVERLAY);

            if (gameStatusText != null)
                gameStatusText.gameObject.SetActive(!waiting);
        }

        // "Waiting for players" overlay switched off everywhere — seated, after a
        // stand-up, spectating. Testers found it noise: the seats (and "+") already
        // show the table is short. Flip to bring it back.
        private const bool SHOW_WAITING_OVERLAY = false;

        public void UpdatePlayerCount()
        {
            if (playerCountText != null)
                playerCountText.text = Loc.Get("players_count", ("count", seatViews.Count));

            Debug.Log($"[PokerTableUI] Player Count Updated -> {seatViews.Count}");
        }

        public void RefreshSeatAvailability()
        {
            Debug.Log("[PokerTableUI] Seat availability refreshed by prefab system");
        }

        // ------------------------------------------------------
        // PLAYER PREFAB STATE UPDATE
        // ------------------------------------------------------

        public void UpdateSeatAction(int seat, string action)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.UpdateAction(action);
        }

        public void UpdateSeatChips(int seat, int chips)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.UpdateChips(chips);
        }

        public void ShowDisconnectedIndicator(int seat)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.ShowDisconnected();
        }

        public void HideDisconnectedIndicator(int seat)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.HideDisconnected();
        }

        public void ShowSittingOutState(int seat, int? handsRemaining = null)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.ShowSittingOut(handsRemaining);
        }

        public void HideSittingOutState(int seat)
        {
            if (seatViews.TryGetValue(seat, out PlayerProfile view))
                view.HideSittingOut();
        }

        // ------------------------------------------------------
        // POT UPDATE
        // ------------------------------------------------------

        public void AnimateChipsToPot()
        {
            Debug.Log("[PokerTableUI] Chip animation -> Player -> Pot");
        }

        private int displayedMainPotChips;
        private readonly List<int> displayedSidePotChips = new List<int>();

        public void SetBigBlindSize(decimal bigBlind)
        {
            ChipDisplayFormatter.SetBigBlind(bigBlind);
        }

        private void RefreshPotChipDisplays()
        {
            // Refresh visible labels without reopening a hidden/finished hand's pot.
            if (mainPotText != null && !string.IsNullOrEmpty(mainPotText.text))
                mainPotText.text = $"<color=#8CCCF9>{Loc.Get("pot")}</color> <color=#FFFFFF>{ChipDisplayFormatter.Format(displayedMainPotChips)}</color>";
            for (int i = 0; i < spawnedSidePots.Count && i < displayedSidePotChips.Count; i++)
            {
                if (spawnedSidePots[i] == null) continue;
                var label = spawnedSidePots[i].GetComponent<Text>();
                if (label != null) label.text = Loc.Get("side_pot_n", ("n", i + 1), ("amount", ChipDisplayFormatter.Format(displayedSidePotChips[i])));
            }
        }

        public void UpdateMainPot(int potAmount)
        {
            displayedMainPotChips = potAmount;
            // No hand running — the server can still report a stale pot from the
            // previous one, and showing it under "Waiting for another player" is
            // just wrong.
            bool hasPot = potAmount > 0 && !_waitingForPlayers;
            if (mainPotBG != null) mainPotBG.SetActive(hasPot);
            if (mainPotText != null)
                mainPotText.text = hasPot ? $"<color=#8CCCF9>{Loc.Get("pot")}</color> <color=#FFFFFF>{ChipDisplayFormatter.Format(potAmount)}</color>" : "";

            Debug.Log($"[PokerTableUI] Main Pot Updated -> {potAmount}");
        }

        public void UpdateAnte(int anteamount)
        {
            if (anteamount != 0)
            {
                AnteText.gameObject.SetActive(true);
                AnteText.text = $"<color=#8CCCF9>{Loc.Get("ante")}</color> <color=#FFFFFF>{anteamount}</color>";
            }
            else
            {
                AnteText.gameObject.SetActive(false);
            }

        }

        public void ShowSidePots(List<SidePots> sidePots)
        {
            HideSidePots();

            if (sidePots == null || sidePots.Count == 0)
                return;

            for (int i = 0; i < sidePots.Count; i++)
            {
                displayedSidePotChips.Add(sidePots[i].amount);
                GameObject obj = Instantiate(sidePotLabelPrefab, sidePotContainer);
                Text txt = obj.GetComponent<Text>();

                if (txt != null)
                    txt.text = Loc.Get("side_pot_n", ("n", i + 1), ("amount", ChipDisplayFormatter.Format(sidePots[i].amount)));

                spawnedSidePots.Add(obj);
            }

            Debug.Log($"[PokerTableUI] Side Pots Shown -> {sidePots.Count}");
        }

        // game:side_pot_results — showdown breakdown of who took which side pot.
        // One row per winner; a split pot's second winner drops the pot label so
        // "Side Pot 1" isn't printed twice in a row.
        public void ShowSidePotResults(List<SidePotResultEntry> results)
        {
            if (sidePotResultsPanel == null || sidePotResultsContainer == null ||
                sidePotResultRowPrefab == null)
            {
                Debug.LogWarning("[PokerTableUI] Side pot results UI not wired — skipping.");
                return;
            }

            ClearSidePotResultRows();

            if (results == null || results.Count == 0)
            {
                HideSidePotResults();
                return;
            }

            if (sidePotResultsHeading != null)
                sidePotResultsHeading.text = Loc.Get("side_pots_heading");

            int lastPotIndex = int.MinValue;

            foreach (var entry in results)
            {
                if (entry == null) continue;

                bool firstOfPot = entry.potIndex != lastPotIndex;
                lastPotIndex = entry.potIndex;

                SpawnWinnerRow(entry.potIndex, entry.username, entry.amount, firstOfPot);
            }

            sidePotResultsPanel.SetActive(true);

            if (sidePotResultsRoutine != null)
                StopCoroutine(sidePotResultsRoutine);
            sidePotResultsRoutine = StartCoroutine(
                HideSidePotResultsAfterDelay(sidePotResultsDuration));

            Debug.Log($"[PokerTableUI] Side Pot Results Shown -> {results.Count}");
        }

        private void SpawnWinnerRow(int potIndex, string username, int amount, bool showPotLabel)
        {
            GameObject row = Instantiate(sidePotResultRowPrefab, sidePotResultsContainer);
            row.SetActive(true);
            spawnedSidePotResultRows.Add(row);

            var view = row.GetComponent<SidePotResultRowScript>();

            if (view == null)
            {
                Debug.LogError("[PokerTableUI] Side pot result row prefab is missing SidePotResultRowScript.");
                return;
            }

            view.Setup(potIndex, username, amount, showPotLabel);
        }

        private IEnumerator HideSidePotResultsAfterDelay(float delay)
        {
            yield return new WaitForSeconds(delay);
            sidePotResultsRoutine = null;
            HideSidePotResults();
        }

        public void HideSidePotResults()
        {
            if (sidePotResultsRoutine != null)
            {
                StopCoroutine(sidePotResultsRoutine);
                sidePotResultsRoutine = null;
            }

            ClearSidePotResultRows();

            if (sidePotResultsPanel != null)
                sidePotResultsPanel.SetActive(false);
        }

        private void ClearSidePotResultRows()
        {
            foreach (var row in spawnedSidePotResultRows)
            {
                if (row != null)
                    Destroy(row);
            }

            spawnedSidePotResultRows.Clear();
        }

        public void HideSidePots()
        {
            foreach (var item in spawnedSidePots)
            {
                if (item != null)
                    Destroy(item);
            }

            spawnedSidePots.Clear();
            displayedSidePotChips.Clear();
        }

        public void ShowRake(int rake)
        {
            if (rakePanel != null)
                rakePanel.SetActive(true);

            if (rakeText != null)
                rakeText.text = Loc.Get("rake_value", ("amount", rake));
        }

        public void HideRake()
        {
            if (rakePanel != null)
                rakePanel.SetActive(false);
        }

        // ------------------------------------------------------
        // DEALER / BLINDS
        // ------------------------------------------------------

        public void MoveDealerButton(int dealerSeat)
        {
            if (dealerButtonToken == null)
                return;

            Transform slot = GetSlotTransform(dealerSeat);

            if (slot == null)
            {
                Debug.LogWarning($"[PokerTableUI] Dealer slot missing: {dealerSeat}");
                return;
            }

            dealerButtonToken.position = slot.position;
            Debug.Log($"[PokerTableUI] Dealer Button moved -> Seat {dealerSeat}");
        }
        private int _lastSmallBlindSeat = -1;
        private int _lastBigBlindSeat = -1;

        public void UpdateBlindIndicators(int smallBlindSeat, int bigBlindSeat)
        {
            _lastSmallBlindSeat = smallBlindSeat;
            _lastBigBlindSeat = bigBlindSeat;

            ReapplyBlindIndicators();
        }

        public void ReapplyBlindIndicators()
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;
                if (profile == null)
                    continue;

                profile.HideSmallBlind();
                profile.HideBigBlind();

                if (_isBombPotHand)
                    continue;

                if (profile.seatIndex == _lastSmallBlindSeat)
                    profile.ShowSmallBlind();

                if (profile.seatIndex == _lastBigBlindSeat)
                    profile.ShowBigBlind();
            }
        }

        public void HandlePreFlopFirstActor(int firstActorSeat)
        {
            Debug.Log($"[PokerTableUI] PreFlop First Actor -> Seat {firstActorSeat}");
        }

        private Transform GetSlotTransform(int seat)
        {
            if (currentSlots != null && seat >= 0 && seat < currentSlots.Count)
                return currentSlots[seat];

            return null;
        }

        // ------------------------------------------------------
        // ROUND END
        // ------------------------------------------------------

        public void AnimatePotToWinner(string playerId, int potAmount)
        {
            Debug.Log($"[PokerTableUI] Pot -> Winner | Player: {playerId}, Amount: {potAmount}");

        }

        public void AnimateSplitPotToWinners(Dictionary<string, int> winners, int totalPot)
        {
            Debug.Log($"[PokerTableUI] Split Pot | Total: {totalPot}");
        }



        public void ShowHandRank(string playerId, string handRank)
        {
            Debug.Log($"[PokerTableUI] Hand Rank | {playerId} -> {handRank}");
        }

        public void UpdateAllPlayerChips(Dictionary<string, int> balances)
        {
            if (balances == null)
                return;

            Debug.Log("[PokerTableUI] Updating player chips");

            foreach (var item in balances)
            {
                Debug.Log($"Player: {item.Key} -> Chips: {item.Value}");
            }
        }

        // ------------------------------------------------------
        // PAUSE
        // ------------------------------------------------------

        public void ShowPauseOverlay(string reason, int countdownSeconds, string countdownLabel = null)
        {
            countdownLabel ??= Loc.Get("resuming_in");   // default params must be constant

            if (pauseOverlay != null)
                pauseOverlay.SetActive(true);

            if (pauseReasonText != null)
                pauseReasonText.text = GetReadableReason(reason);

            if (pauseCountdownRoutine != null)
                StopCoroutine(pauseCountdownRoutine);

            pauseCountdownRoutine = StartCoroutine(PauseCountdown(countdownSeconds, countdownLabel));
        }

        public void HidePauseOverlay()
        {
            if (pauseOverlay != null)
                pauseOverlay.SetActive(false);

            if (pauseCountdownRoutine != null)
            {
                StopCoroutine(pauseCountdownRoutine);
                pauseCountdownRoutine = null;
            }
        }

        private IEnumerator PauseCountdown(int seconds, string label)
        {
            // No countdown supplied (open-ended pause, e.g. min_players) — leave the
            // overlay up until an explicit resume clears it.
            if (seconds <= 0)
            {
                if (pauseCountdownText != null)
                    pauseCountdownText.text = "";
                yield break;
            }

            int remaining = seconds;

            while (remaining >= 0)
            {
                if (pauseCountdownText != null)
                    pauseCountdownText.text = $"{label} {remaining}s";

                yield return new WaitForSeconds(1f);
                remaining--;
            }

            // Countdown spent — drop the overlay so a stale "0s" doesn't sit on
            // top of the table while play resumes with auto actions.
            HidePauseOverlay();
        }

        private string GetReadableReason(string reason)
        {
            switch (reason)
            {
                case "waiting_for_players":
                    return Loc.Get("pause_waiting_players");
                case "min_players":
                    return Loc.Get("pause_min_players");
                case "chip_conservation":
                    return Loc.Get("pause_chip_conservation");
                case "admin":
                    return Loc.Get("pause_admin");
                default:
                    return Loc.Get("game_paused");
            }
        }



        private bool hasShownCards = false;

        public void ShowMyPrivateCards(List<string> cards)
        {
            if (cards == null || cards.Count == 0)
                return;

            pendingMyCards = new List<string>(cards);


            if (!tableRendered || seatViews.Count == 0)
            {
                Debug.Log("[PokerTableUI] Cards saved, waiting for player seats render");
                return;
            }

            string myPlayerId = Auth.AuthManager.Instance.Session.Id;

            foreach (var pair in seatViews)
            {
                PlayerProfile view = pair.Value;

                if (view == null)
                    continue;

                if (view.CurrentPlayerId == myPlayerId)
                    view.ShowPrivateCards(cards);
                else
                    view.ShowCardBacks(cards.Count);
            }
        }


        public void ResetCardsForNewRound()
        {
            // Do NOT hide cards at round-end. The finished hand stays on screen:
            //   - local player  → own cards face-up
            //   - winner (if opponent) → flipped face-up
            //   - losing opponents → card backs (face-down, still shown)
            // The next hand refreshes every seat: opponents get fresh card backs
            // (ShowCardBacks when cardsDealt) and the local player gets new cards
            // via game:your_cards, which clears the previous winner reveal.
            pendingMyCards = null;

            // Clear last round's best-hand highlight. This runs before the current
            // round's HighlightWinnerCardsDelayed (0.6s delay), so the new highlight
            // still shows; it's the previous round's highlight being cleared here.
            foreach (var pair in seatViews)
            {
                if (pair.Value != null)
                    pair.Value.ClearPrivateCardHighlights();
            }
        }


        public void ShowPlayerThinking(string playerId)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == playerId)
                    profile.ShowThinking();
                else
                    profile.HideThinking();
            }
        }

        public void HideAllThinking()
        {
            foreach (var seat in seatViews)
            {
                if (seat.Value != null)
                    seat.Value.HideThinking();
            }
        }



        public void UpdateDealerButton(int dealerSeat)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;


                if (profile.seatIndex == dealerSeat)
                    profile.ShowDealer();
                else
                    profile.HideDealer();
            }
        }


        /// <param name="force">
        /// Restart the bar even if this player/round is already showing one.
        /// game:your_turn must force: on reconnect a state_update arrives first and
        /// starts a bar with a guessed 30s, and without this the dedupe guard would
        /// then swallow your_turn's real remaining time.
        /// </param>
        public void ShowThinkingAndTimer(string playerId, float durationSeconds, int roundNumber,
                                         float totalSeconds = 0f, bool force = false)
        {

            if (!force && currentTimerPlayerId == playerId && currentTimerRound == roundNumber)
                return;

            currentTimerPlayerId = playerId;
            currentTimerRound = roundNumber;


            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == playerId)
                {
                    profile.ShowThinking();
                    profile.StartTimer(durationSeconds, totalSeconds);
                }
                else
                {
                    profile.HideThinking();
                    profile.StopTimer();
                }
            }
        }

        /// <summary>
        /// Clear every seat's action label. Used on reconnect: the labels still show
        /// whatever each player did before we dropped, and state_update won't
        /// overwrite them because it reports lastAction as null.
        /// </summary>
        /// <summary>
        /// Throw away everything we can't verify and rebuild from the next snapshot.
        ///
        /// Whole hands can finish while we're offline: the board changes, a winner is
        /// paid, the round advances. Every incremental event that would have driven
        /// those transitions was missed, so patching on top of what's on screen keeps
        /// stale cards, a stale round number and a stale winner panel. Nothing here is
        /// authoritative — state_update and your_cards rebuild all of it.
        /// </summary>
        // Set on reconnect, consumed by the first state_update that follows. The
        // board is normally built by game:community_cards, which we missed while
        // offline — that one snapshot is the only chance to catch up. Strictly
        // one-shot: syncing on every snapshot instantiated cards before the game had
        // started and threw.
        public bool NeedsBoardResync { get; private set; }

        public void ConsumeBoardResync() => NeedsBoardResync = false;

        public void HardResetForReconnect()
        {
            Debug.Log("[PokerTableUI] Reconnected — rebuilding table from scratch.");

            NeedsBoardResync = true;

            // Not clearing action labels either. state_update reports lastAction as
            // null, so nothing puts them back — clearing meant an opponent's "check"
            // or "call" vanished on reconnect and stayed gone until their next
            // action. A label that's one action stale beats no label at all, and the
            // next player_acted overwrites it anyway.

            // ClearMyTurnState, not EndTurn: EndTurn resets the shared turn-timer
            // state, which would wipe an opponent's running bar and make the next
            // state_update restart it at a guessed 30s.
            if (TurnManager.Instance != null)
                TurnManager.Instance.ClearMyTurnState();

            if (winnerPanel != null)
                winnerPanel.SetActive(false);

            // Not clearing the board: nothing repopulates it from a snapshot, so
            // wiping it here leaves an empty board until the next street. A stale
            // board is the lesser problem, and state_update already clears it when
            // the round number changes.
            if (CommunityCardsUI.Instance != null)
                CommunityCardsUI.Instance.ClearHighlights();

            if (HandNameTextBG != null)
                HandNameTextBG.SetActive(false);

            // Deliberately NOT destroying the seats here. Tearing them down left the
            // table empty whenever the rebuilding state_update was delayed or blocked
            // by the maxPlayers guard, and clearing tableRendered stopped your_cards
            // from displaying at all. Bind() refreshes every seat from the snapshot
            // anyway, and RenderFullTable's prune drops anyone who has left.
        }

        /// <summary>
        /// New hand — let seats show card backs again. Without this the guard that
        /// protects a showdown reveal from being overwritten never lifts, and the
        /// winner's cards (and highlight) carry into the next hand.
        /// </summary>
        public void EndCardRevealForAllSeats()
        {
            foreach (var seat in seatViews)
            {
                if (seat.Value != null)
                {
                    seat.Value.EndCardReveal();
                    seat.Value.ClearPrivateCardHighlights();
                }
            }
        }

        /// <summary>
        /// The last hand is over and no next hand can start (e.g. heads-up and one
        /// player stood up). Normally the finished hand stays on screen until the
        /// next deal replaces it — with no next deal it stayed forever: winner's
        /// best-hand highlight, revealed cards, hand name and "Round N: SHOWDOWN".
        /// Puts the seats back to an idle table. The board is cleared by the caller.
        /// </summary>
        public void ClearFinishedHand()
        {
            foreach (var seat in seatViews)
            {
                if (seat.Value != null)
                    seat.Value.HidePrivateCards();
            }

            pendingMyCards = null;
            ClearAllActionLabels();

            if (winnerPanel != null)
                winnerPanel.SetActive(false);

            if (HandNameTextBG != null)
                HandNameTextBG.SetActive(false);

            UpdateMainPot(0);
            SetWaitingForPlayers(true);
        }

        public void ClearAllActionLabels()
        {
            foreach (var seat in seatViews)
            {
                if (seat.Value != null)
                    seat.Value.ClearActionLabel();
            }
        }

        public void HideAllThinkingAndTimers()
        {
            foreach (var seat in seatViews)
            {
                if (seat.Value != null)
                {
                    seat.Value.HideThinking();
                    seat.Value.StopTimer();
                }
            }
        }

        public void ResetTurnTimer()
        {

            currentTimerPlayerId = "";
            currentTimerRound = -1;
            HideAllThinkingAndTimers();
        }


        public void ClearAllPlayerActions()
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;
                if (mainPotText != null) mainPotText.text = "";
                if (mainPotBG != null) mainPotBG.SetActive(false);
                profile.UpdateAction("");
            }
        }


        public void PlayCoinToPot(string playerId, int amount)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == playerId)
                {
                    RectTransform from = profile.transform as RectTransform;

                    if (CoinTransactionAnimation.Instance != null)
                        CoinTransactionAnimation.Instance.PlayToPot(from, amount);

                    return;
                }
            }
        }

        public void PlayPotToWinner(string winnerPlayerId)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == winnerPlayerId)
                {
                    RectTransform winner = profile.transform as RectTransform;

                    if (CoinTransactionAnimation.Instance != null)
                        CoinTransactionAnimation.Instance.MovePotToWinner(winner);

                    return;
                }
            }
        }


        public void AnimateWinnerChips(string winnerPlayerId, int finalChips)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == winnerPlayerId)
                {
                    //  profile.AnimateChipsTo(finalChips, 0.8f);
                    return;
                }
            }
        }

        public IEnumerator PlayPotToWinnerAndUpdateChips(string winnerPlayerId, int finalChips)
        {
            PlayPotToWinner(winnerPlayerId);

            if (CoinTransactionAnimation.Instance != null)
            {
                yield return new WaitForSeconds(
                    CoinTransactionAnimation.Instance.moveToWinnerDuration + 0.9f
                );
            }
            else
            {
                yield return new WaitForSeconds(1f);
            }

            AnimateWinnerChips(winnerPlayerId, finalChips);
        }

        public void LockWinnerChipText(string winnerId)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile != null && profile.CurrentPlayerId == winnerId)
                {
                    profile.LockChipTextForWinAnimation();
                    return;
                }
            }
        }

        public void AnimateWinnerChipText(string winnerId, int finalChips)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile != null && profile.CurrentPlayerId == winnerId)
                {
                    profile.AnimateWinnerChips(finalChips, 0.9f);
                    return;
                }
            }
        }

        // Reveal ONLY the winner's hole cards at showdown.
        // Losing opponents keep their cards hidden. The local player's cards are
        // always visible, so if the local player is the winner we skip the reveal —
        // ShowWinnerCardsForSeconds resets to the card back after its duration, which
        // would wrongly hide our own hand.
        public void ShowWinnerShowdownCards(List<ShowdownCardData> showdownCards, string winnerId)
        {
            if (showdownCards == null || string.IsNullOrEmpty(winnerId))
                return;

            string myPlayerId = Auth.AuthManager.Instance.Session.Id;
            if (winnerId == myPlayerId)
                return;

            ShowdownCardData winnerData = showdownCards.Find(
                d => d != null && d.playerId == winnerId);

            if (winnerData == null || winnerData.holeCards == null || winnerData.holeCards.Count == 0)
                return;

            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;
                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == winnerId)
                {
                    profile.RevealCardsPersistent(winnerData.holeCards);
                    break;
                }
            }
        }

        public void ShowAllShowdownCards(List<ShowdownCardData> showdownCards)
        {
            if (showdownCards == null || showdownCards.Count == 0)
                return;

            foreach (var data in showdownCards)
            {
                if (data == null || data.holeCards == null || data.holeCards.Count == 0)
                    continue;

                foreach (var seat in seatViews)
                {
                    PlayerProfile profile = seat.Value;

                    if (profile == null)
                        continue;

                    if (profile.CurrentPlayerId == data.playerId)
                    {
                        profile.ShowWinnerCardsForSeconds(data.holeCards, 3f);
                        break;
                    }
                }
            }
        }


        public void HighlightWinnerCards(
    string winnerPlayerId,
    List<string> highlightCards,
    List<ShowdownCardData> showdownCards)
        {
            if (highlightCards == null || highlightCards.Count == 0)
                return;

            if (showdownCards == null)
                return;

            ShowdownCardData winnerData = showdownCards.Find(
                x => x.playerId == winnerPlayerId
            );

            if (winnerData == null)
                return;

            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;

                if (profile == null)
                    continue;

                if (profile.CurrentPlayerId == winnerPlayerId)
                {
                    profile.HighlightPrivateCards(
                        winnerData.holeCards,
                        highlightCards
                    );

                    break;
                }
            }
        }





        public void HighlightLocalPlayerBestCards(string localPlayerId, List<string> holeCards, List<string> bestHoleCards)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;
                if (profile == null) continue;

                if (profile.CurrentPlayerId == localPlayerId)
                {
                    profile.HighlightPrivateCards(holeCards, bestHoleCards);
                    break;
                }
            }
        }

        public void ClearLocalPlayerHighlight(string localPlayerId)
        {
            foreach (var seat in seatViews)
            {
                PlayerProfile profile = seat.Value;
                if (profile == null) continue;

                if (profile.CurrentPlayerId == localPlayerId)
                {
                    profile.ClearPrivateCardHighlights();
                    break;
                }
            }
        }

        private Coroutine handNameRoutine;

        public void ShowHandName(string handName)
        {
            if (handNameRoutine != null)
                StopCoroutine(handNameRoutine);

            handNameRoutine = StartCoroutine(ShowHandNameForSeconds(handName));
        }

        private IEnumerator ShowHandNameForSeconds(string handName)
        {

            Hand_Name.text = handName;
            HandNameTextBG.gameObject.SetActive(true);

            yield return new WaitForSeconds(2f);

            HandNameTextBG.gameObject.SetActive(false);
        }

        public void ShowPLOTooltip(string variant)
        {
            if (PLOTooltipPanel == null) return;

            if (PLOTooltipTitle != null)
                PLOTooltipTitle.text = Loc.Get("variant_rules", ("variant", VariantUtils.ToDisplayName(variant)));

            if (PLOTooltipText != null)
            {
                PLOTooltipText.text = (variant == "omaha_six" || variant == "plo6")
                    ? Loc.Get("plo_rules", ("cards", 6))
                    : Loc.Get("plo_rules", ("cards", 4));
            }

            PLOTooltipPanel.SetActive(true);
        }

        public void HidePLOTooltip()
        {
            if (PLOTooltipPanel != null)
                PLOTooltipPanel.SetActive(false);
        }

        public void ShowPlayerChatMessage(string playerId, string message)
        {
            if (string.IsNullOrEmpty(playerId))
                return;

            if (string.IsNullOrWhiteSpace(message))
                return;

            foreach (PlayerProfile player in spawnedSeats)
            {
                if (player == null)
                    continue;

                if (string.Equals(
                    player.CurrentPlayerId,
                    playerId,
                    System.StringComparison.OrdinalIgnoreCase))
                {
                    if (Is_Sperator)
                        return;
                    player.ShowChatMessage(message);
                    return;
                }
            }

            Debug.LogWarning(
                "[PokerTableUI] Player seat not found for chat: " + playerId);
        }
        void PlusButtonOnTap()
        {
            EmitSitOut();
            TableExitRouter.GoBack();
        }

        private void EmitSitOut()
        {
            if (SocketManager.Instance == null || !SocketManager.Instance.IsConnected)
                return;

            var payload = new Dictionary<string, object>
           {
            { "tableId", SocketManager.Instance.CurrentTableId }
            };

            SocketManager.Instance.Emit("player:sit_out", payload);

            // Apply locally right away: auto-fold flag, fold if it's my turn,
            // hide action buttons — don't wait for the server broadcast.
            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.NotifySitOutRequested();
        }


    }
}