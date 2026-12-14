using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Core;
using Cysharp.Threading.Tasks;

namespace ClubPoker.Game
{
    /// <summary>
    /// In-game hamburger menu — a side drawer that slides in from the left with a
    /// dimmed backdrop. The hamburger button opens it; each option performs its
    /// action and closes. Tapping the dimmer closes it.
    ///
    /// The option list is not the same everywhere: a club table offers the full
    /// set, a lobby table only a subset. Which rows show is driven by
    /// <see cref="TableContext.Origin"/> — see <see cref="ApplyContext"/>.
    /// </summary>
    public class TableMenuController : MonoBehaviour
    {
        /// <summary>One menu row and the contexts it belongs to. Row is the whole
        /// line (icon + label + button), so hiding it collapses the layout instead
        /// of leaving a gap.</summary>
        [Serializable]
        public class MenuItem
        {
            public string     Id;              // label only, for readability in the inspector
            public GameObject Row;
            public bool       ShowInLobby = true;
            public bool       ShowInClub  = true;
        }

        /// <summary>A titled block of rows. The header hides itself when every row
        /// in the block is hidden, so a lobby table shows no empty sections.</summary>
        [Serializable]
        public class MenuGroup
        {
            public string         Name;
            public List<MenuItem> Items = new List<MenuItem>();
        }

        [Header("Toggle")]
        [SerializeField] private Button hamburgerButton;
        [SerializeField] private RectTransform drawerPanel; // the sliding drawer (left-anchored)
        [SerializeField] private GameObject dimmer;         // full-screen backdrop
        [SerializeField] private Button dimmerButton;
        // closes on tap-outside

        [Header("Options")]
        [SerializeField] private Button standUpButton;
        [SerializeField] private Button exitButton;
        [SerializeField] private Button BacktoHomeButton;
        [SerializeField] private Button TopUpButton;
        [Tooltip("Leave after playing the next big blind. A switch row like Sit Out " +
                 "(same \"On-Off\" child and sprites); shown at lobby and club tables.")]
        [SerializeField] private Button LeaveNextBB_Button;


        [Header("Options — club only")]
        [SerializeField] private Button withdrawButton;
        [SerializeField] private Button autoRebuyButton;
        [SerializeField] private Button sitOutButton;
        [Tooltip("Sit Out row's switch sprites — the row's \"On-Off\" child shows On " +
                 "while sitting out, Off otherwise.")]
        [SerializeField] private Sprite sitOutOnSprite;
        [SerializeField] private Sprite sitOutOffSprite;
        [SerializeField] private Button CashierButton;
       // [SerializeField] private Button InsuranceButton;

        [Header("Options — table")]
        [SerializeField] private Button themeButton;
        [SerializeField] private Button tableSettingsButton;

        [Header("Options — host only")]
        [Tooltip("Shown only to the club table's creator (TableContext.IsHost).")]
        [SerializeField] private Button hostPrivilegeButton;

        [Header("Visibility")]
        // Grouped rows, ticked per context in the inspector. Leave empty to fall
        // back to the built-in matrix below, which drives the buttons directly.
        [SerializeField] private List<MenuGroup> groups = new List<MenuGroup>();

        [Header("Slide")]
        [SerializeField] private float slideDuration = 0.25f;

        private float _openX;       // anchoredPosition.x when open
        private float _closedX;     // off-screen to the left
        private bool _isOpen;
        private bool _initialized;

        // The Stand Up row doubles as the cancel control while a stand-up is
        // pending; it goes back to Loc "stand_up" afterwards (see the refresh).

        private static string LABEL_CANCEL_STAND_UP => Loc.Get("cancel_standing_up");

        [Header("Panels to open")]
        [SerializeField] private GameObject WithdrawPanel;
        [SerializeField] private GameObject AutoRebuyPanel;
        [SerializeField] private GameObject ThemePanel;
        [SerializeField] private GameObject TableSettingsPanel;
        [SerializeField] private GameObject TopUpPanel;
        [SerializeField] private GameObject CashierPanel;
        [SerializeField] private GameObject InsurancePanel;
        [SerializeField] private GameObject HostPrivilegePanel;

        [Header("Club seat")]
        [Tooltip("Opened on arrival at a club table, where the player lands as an " +
                 "observer and buys the seat here rather than on the club screen.")]
        [SerializeField] private ClubBuyInPanel clubBuyInPanel;


        // Put this controller on an ALWAYS-ACTIVE object (not the drawer itself),
        // so Start runs even though the drawer/dimmer start disabled in the inspector.
        private void Start()
        {
            PokerTableUI.ClubBuyInRequested -= ReopenClubBuyIn;
            PokerTableUI.ClubBuyInRequested += ReopenClubBuyIn;

            if (hamburgerButton != null) hamburgerButton.onClick.AddListener(Open);
            if (dimmerButton != null)    dimmerButton.onClick.AddListener(Close);

            if (standUpButton != null)
            {
                standUpButton.onClick.AddListener(OnStandUp);
            }
            if (exitButton != null)    exitButton.onClick.AddListener(OnExit);
            BacktoHomeButton.onClick.AddListener(BacktoHomeButtonOnTap);
            TopUpButton.onClick.AddListener(TopUpButtonOnTap);
            if (CashierButton != null)   CashierButton.onClick.AddListener(CashierButtonOnTap);
           // InsuranceButton.onClick.AddListener(InsuranceButtonOnTap);

            if (withdrawButton != null)      withdrawButton.onClick.AddListener(WithdrawButtonOnTap);
            if (autoRebuyButton != null)     autoRebuyButton.onClick.AddListener(AutoRebuyButtonOnTap);
            if (sitOutButton != null)        sitOutButton.onClick.AddListener(SitOutButtonOnTap);
            _sitOutSwitch = ResolveSwitch(sitOutButton, SitOutButtonOnTap);

            if (LeaveNextBB_Button != null)  LeaveNextBB_Button.onClick.AddListener(LeaveNextBBButtonOnTap);
            _leaveNextBBSwitch = ResolveSwitch(LeaveNextBB_Button, LeaveNextBBButtonOnTap);

            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.OnLeaveNextBBChanged += RefreshLeaveNextBBToggle;
            if (themeButton != null)         themeButton.onClick.AddListener(ThemeButtonOnTap);
            if (tableSettingsButton != null) tableSettingsButton.onClick.AddListener(TableSettingsButtonOnTap);
            if (hostPrivilegeButton != null) hostPrivilegeButton.onClick.AddListener(HostPrivilegeButtonOnTap);

            // A cold-start reconnect drops us straight into the table with no entry
            // screen having run — pull the origin back off disk before the first Open.
            TableContext.Restore();

            // Sit-out can change while the drawer is open (server expiry, come back
            // from the seat button) — keep the toggle in step.
            if (GameStateManager.Instance != null)
                GameStateManager.Instance.OnStateUpdated += RefreshSitOutToggle;

            EnterClubTableWatching().Forget();
            // Don't measure the drawer here — it may be inactive (rect not laid out).
            // Positions are captured lazily on the first Open, once it's active.
        }

        /// <summary>
        /// Arriving at a club table with no seat: watch it, no buy-in popup — the
        /// "+" seats open the buy-in (matches the reference game). A seat we still
        /// hold (Back keeps it) is rejoined first; if the server has let it go, we
        /// watch instead.
        ///
        /// One frame late so the table screen's own Start has run — before this,
        /// the popup's close (much later) was the only caller of the watch path.
        /// </summary>
        private async UniTaskVoid EnterClubTableWatching()
        {
            if (!TableContext.PendingClubBuyIn)
                return;

            await UniTask.Yield();

            if (this == null || !TableContext.PendingClubBuyIn)
                return;

            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.HideGameStatus();

            string tableId = TableContext.TableId;
            if (HeldClubSeat.Has(tableId) && TableJoinHandler.Instance != null)
            {
                TableJoinHandler.Instance.RejoinHeldSeat(tableId,
                    onRejoined: ClubSeatFlow.End,
                    onSeatGone: ClubSeatFlow.WatchWithoutSeat);
                return;
            }

            ClubSeatFlow.WatchWithoutSeat();
        }

        /// <summary>
        /// Open the club buy-in popup — from the drawer's Top Up row while watching.
        /// Confirming it seats the player; dismissing it leaves them watching.
        ///
        /// Confirm is also where the engine table gets created, for a club table row
        /// nobody has sat at yet — see ClubSeatFlow.
        /// </summary>
        private void OpenClubBuyInIfOwed()
        {
            if (!TableContext.PendingClubBuyIn)
                return;

            // Still seated here from last time (Back keeps the seat): buying in
            // again would only fail with "already seated". Rejoin the seat; the
            // popup opens only if the server has let it go.
            string tableId = TableContext.TableId;
            if (HeldClubSeat.Has(tableId) && TableJoinHandler.Instance != null)
            {
                if (PokerTableUI.Instance != null)
                    PokerTableUI.Instance.HideGameStatus();

                TableJoinHandler.Instance.RejoinHeldSeat(tableId,
                    onRejoined: ClubSeatFlow.End,
                    onSeatGone: OpenClubBuyIn);
                return;
            }

            OpenClubBuyIn();
        }

        private void OpenClubBuyIn()
        {
            if (!TableContext.PendingClubBuyIn)
                return;

            ResolveClubBuyInPanel();

            if (clubBuyInPanel == null)
            {
                Debug.LogError("[TableMenu] No ClubBuyInPanel in the scene — " +
                               "club buy-in can't be shown.");
                return;
            }

            // No seat and no state yet: the overlay and the round status line are both
            // describing a game that hasn't been joined, and the status line still
            // carries whatever text the scene was saved with. The first state_update
            // after seating renders them for real.
            if (PokerTableUI.Instance != null)
                PokerTableUI.Instance.HideGameStatus();

            var table = TableContext.Info;

            clubBuyInPanel.Open(
                TableContext.TableId,
                table?.BuyInMin ?? 0,
                table?.BuyInMax ?? 0,
                async amount =>
                {
                    // A table that already existed when this popup opened may have a
                    // hand running — the ones we create ourselves never do, so the
                    // status call is only worth making for the former.
                    bool tableExisted = !string.IsNullOrEmpty(TableContext.TableId) ||
                                        !string.IsNullOrEmpty(ClubSeatFlow.Row?.TableId);

                    // First player to buy in is the one who creates the real table.
                    string tableId = await ClubSeatFlow.EnsureTableAsync();

                    if (string.IsNullOrEmpty(tableId))
                        throw new System.Exception("Table unavailable");

                    // Buys in and seats in place — no scene reload either way, whether
                    // we were observing or arrived at a table that didn't exist yet.
                    // Throws on failure so the popup stays open with the error.
                    //
                    // Between the REST seat and the socket join, publish the table to
                    // the club row — after the seat, so a failed buy-in or join never
                    // leaves the row pointing at a table nobody sat down at. No-op for
                    // later players. If another member's table won the link (CP-205),
                    // TakeSeatAsync leaves ours and seats us at theirs instead.
                    await TableJoinHandler.Instance.TakeSeatAsync(
                        tableId, amount, ClubSeatFlow.LinkPendingAsync);

                    // Lost the race → we're now at the winner's table, which may
                    // already be mid-hand.
                    if (!string.IsNullOrEmpty(TableContext.TableId) && TableContext.TableId != tableId)
                    {
                        tableId = TableContext.TableId;
                        tableExisted = true;
                    }

                    ClubSeatFlow.End();

                    // Mid-hand is not a refusal — the seat is already bought and the
                    // server deals us in from the next hand. So this runs AFTER the
                    // seat, where it only decides whether to explain the wait; asking
                    // first would have delayed the join to learn something that
                    // changes nothing about it.
                    if (tableExisted)
                        WarnIfHandInProgressAsync(tableId).Forget();

                    if (PokerTableUI.Instance != null)
                    {
                        // The table screen opened before this table existed, so its
                        // size fetch found nothing and RenderFullTable would discard
                        // every state update. Re-read it now that there's a table.
                        PokerTableUI.Instance.RefreshTableSize();

                        // The socket join and first state_update are still in flight —
                        // show "waiting for players" rather than a blank felt.
                        // RenderFullTable corrects it the moment state lands.
                        if (GameStateManager.Instance == null ||
                            GameStateManager.Instance.CurrentState == null)
                        {
                            PokerTableUI.Instance.SetWaitingForPlayers(true);
                        }
                    }
                },
                TableContext.ClubId,
                // There's no "+ seat" control on our table to re-open this with, so
                // closing it means "not sitting down here" — back to the club. A
                // spectator queued for a seat is the exception: they have a table to
                // stay and watch, so dismissing just closes.
                mustBuyInOrLeave: TableJoinHandler.Instance == null ||
                                  !TableJoinHandler.Instance.IsSpectator);
        }

        /// <summary>
        /// Seated into a table that was already running: say so, or the felt looks
        /// stuck until the current hand finishes. Only the message depends on this,
        /// so a failed status call costs nothing and is swallowed.
        /// </summary>
        private static async Cysharp.Threading.Tasks.UniTaskVoid WarnIfHandInProgressAsync(string tableId)
        {
            try
            {
                TableActiveData active =
                    await Auth.AuthManager.Instance.GetTableActiveAsync(tableId);

                if (active != null && active.HandInProgress)
                    Core.ToastEvents.Show(Core.GameMessages.SeatedNextHand);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[TableMenu] Hand status check failed: {e.Message}");
            }
        }

        private Coroutine _slideRoutine;

        public void Open()
        {
            if (_isOpen || drawerPanel == null) return;
            _isOpen = true;

            // Enable the drawer + dimmer (they start disabled in the inspector).
            drawerPanel.gameObject.SetActive(true);
            if (dimmer != null) dimmer.SetActive(true);

            // Two separate axes, applied in order: context decides which rows exist
            // at all, runtime state decides whether an existing row is tappable.
            ApplyContext();
            ApplyRuntimeState();

            RebuildDrawerLayout();

            // Capture the open position once — the design-time spot, before we ever
            // move the drawer. The closed position is re-derived every open, since a
            // horizontal fitter can give the drawer a different width per context.
            if (!_initialized)
            {
                _openX = drawerPanel.anchoredPosition.x;
                _initialized = true;
            }

            _closedX = _openX - drawerPanel.rect.width;

            // Snap off-screen, then slide in.
            drawerPanel.anchoredPosition = new Vector2(_closedX, drawerPanel.anchoredPosition.y);
            StartSlide(_openX, hideDimmerAtEnd: false);
        }

        /// <summary>
        /// Force the drawer's layout to settle *this* frame, after rows have been
        /// shown/hidden.
        ///
        /// Hiding a row only marks the layout dirty; the groups and fitters would
        /// otherwise run at the end of the frame, so the first open would show a gap
        /// where the hidden row was and measure a stale rect.width for the slide.
        /// On the very first open the drawer has never been active, so no layout pass
        /// has ever run on it and the design-time sizes are still in place — one
        /// deferred rebuild is not enough.
        ///
        /// Deepest-first, because a parent group sizes itself from children that must
        /// already be correct; GetComponentsInChildren is depth-first pre-order, so
        /// walking it backwards goes bottom-up.
        /// </summary>
        private void RebuildDrawerLayout()
        {
            if (drawerPanel == null) return;

            // Flush pending transform changes from the SetActive calls first —
            // rebuilding before this reads pre-activation rects.
            Canvas.ForceUpdateCanvases();

            LayoutGroup[] childGroups = drawerPanel.GetComponentsInChildren<LayoutGroup>(false);
            for (int i = childGroups.Length - 1; i >= 0; i--)
                LayoutRebuilder.ForceRebuildLayoutImmediate(
                    (RectTransform)childGroups[i].transform);

            LayoutRebuilder.ForceRebuildLayoutImmediate(drawerPanel);
        }

        #region Context visibility

        /// <summary>
        /// Show/hide rows for the context the table was entered from. Uses the
        /// inspector groups when they're wired; otherwise falls back to driving the
        /// known buttons directly, so the matrix holds even before the prefab work
        /// lands.
        /// </summary>
        private void ApplyContext()
        {
            // Club-only rows hinge entirely on this. It is Lobby unless the club
            // table screen ran TableContext.EnterFromClub — so entering the table
            // any other way (lobby join, quick join) hides them.
            bool club = TableContext.IsClub;

            // Half-filled groups (a Size bumped in the inspector but no rows yet)
            // count as unwired — otherwise they'd silently disable the fallback and
            // nothing would hide at all.
            if (HasWiredGroups())
            {
                foreach (MenuGroup group in groups)
                {
                    if (group == null) continue;

                    int visible = 0;

                    if (group.Items != null)
                    {
                        foreach (MenuItem item in group.Items)
                        {
                            if (item == null || item.Row == null) continue;

                            bool show = club ? item.ShowInClub : item.ShowInLobby;
                            item.Row.SetActive(show);
                            if (show) visible++;
                        }
                    }

                    // An all-hidden block would otherwise leave a stray title.
                    // if (group.Header != null) group.Header.SetActive(visible > 0);
                }
            }
            else
            {
                // Buy-in: Top Up everywhere; Withdraw and Auto Rebuy/Withdraw are
                // club-only, since lobby stacks settle straight back to the wallet.
                SetRowActive(TopUpButton,     true);
                SetRowActive(LeaveNextBB_Button, true);
                SetRowActive(withdrawButton,  club);
                SetRowActive(autoRebuyButton, club);

                // Seat: Stand Up everywhere; Sit Out club-only.
                SetRowActive(standUpButton, true);
                SetRowActive(sitOutButton,  club);

                // Table + info: same in both contexts.
                SetRowActive(themeButton,         true);
                SetRowActive(tableSettingsButton, true);

                // Exit: one Back row whose label follows the origin, plus Exit.
                SetRowActive(BacktoHomeButton, true);
                SetRowActive(exitButton,       true);
            }

            // Host-only, on top of the club/lobby matrix: whichever path ran above,
            // this row depends on who we are, not where we came from.
            SetRowActive(hostPrivilegeButton, TableContext.IsHost);

            // Same for the Cashier: club staff who handle chips (Creator, Manager
            // that isn't a Table Manager), and only at a club table.
            SetRowActive(CashierButton, club && CanOpenCashier != null && CanOpenCashier());

            // Back leads to the club or to home depending on where we came from —
            // one row, two labels, so the drawer doesn't need two prefabs.
            SetLabel(BacktoHomeButton, TableExitRouter.BackLabel);
        }

        /// <summary>Enable/disable rows for live game state — spectating, already
        /// stood up, socket down. Separate from context so nothing shifts layout.</summary>
        private void ApplyRuntimeState()
        {
            var join = TableJoinHandler.Instance;
            if (join == null) return;

            // Stand up asked for, hand still running — the seat is still ours until
            // round_end, so the row stays live and offers the way back.
            bool standUpPending = join.IsStoodUp;

            bool seated = !join.IsSpectator && !standUpPending;

            // Stand Up only valid while seated. Allowed in every seated state —
            // WAITING/ROUND_END leave now, mid-hand defers to round end. While one is
            // pending the same row cancels it rather than going dead: the drawer is
            // where the player asked to stand up, so it's where they look to undo it.
            if (standUpButton != null)
            {
                SetRowInteractable(standUpButton, seated || standUpPending);

                // Loc, not the label cached at Start: that one stays in whatever
                // language was active then, and would come back after a switch.
                SetLabel(standUpButton,
                         standUpPending ? LABEL_CANCEL_STAND_UP : Loc.Get("stand_up"));
            }

            // Sitting out, topping up and withdrawing all need a live seat — except
            // that a club observer uses the Top Up row to buy the seat itself.
            SetRowInteractable(sitOutButton,     seated);
            SetRowInteractable(TopUpButton,      seated || CanBuyClubSeat);
            SetRowInteractable(withdrawButton,   seated);
            SetRowInteractable(BacktoHomeButton, seated);
            SetRowInteractable(LeaveNextBB_Button, seated);

            RefreshSitOutToggle();
            RefreshLeaveNextBBToggle();
        }

        private void OnDestroy()
        {
            if (GameStateManager.Instance != null)
                GameStateManager.Instance.OnStateUpdated -= RefreshSitOutToggle;

            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.OnLeaveNextBBChanged -= RefreshLeaveNextBBToggle;

            PokerTableUI.ClubBuyInRequested -= ReopenClubBuyIn;
        }

        /// <summary>"+" on a club table nobody has started: only the club buy-in can
        /// create the table, so open it again. The player isn't seated, so closing it
        /// this time just closes (mustBuyInOrLeave follows IsSpectator).</summary>
        private void ReopenClubBuyIn()
        {
            TableContext.BeginClubBuyIn();
            OpenClubBuyIn();
        }

        private static bool IsMeSittingOut()
        {
            var session = Auth.AuthManager.Instance?.Session;
            return session != null &&
                   GameStateManager.Instance != null &&
                   GameStateManager.Instance.IsPlayerSittingOut(session.Id);
        }

        private const string SWITCH_NAME = "On-Off";
        private Image _sitOutSwitch;
        private Image _leaveNextBBSwitch;

        // A switch row's switch is its "On-Off" child, found by name so it needs no
        // wiring. It carries its own Button, which swallowed taps on the switch —
        // route it to the same handler as the row.
        private static Image ResolveSwitch(Button row, UnityEngine.Events.UnityAction onTap)
        {
            if (row == null) return null;

            foreach (Transform child in row.GetComponentsInChildren<Transform>(true))
            {
                if (child.name != SWITCH_NAME) continue;

                var switchButton = child.GetComponent<Button>();
                if (switchButton != null && switchButton != row)
                    switchButton.onClick.AddListener(onTap);

                return child.GetComponent<Image>();
            }

            return null;
        }

        // On while the leave is booked; spectators always read Off.
        private void RefreshLeaveNextBBToggle()
        {
            if (_leaveNextBBSwitch == null) return;

            var join = TableJoinHandler.Instance;
            bool on = join != null && !join.IsSpectator && join.IsLeavingNextBB;

            Sprite sprite = on ? sitOutOnSprite : sitOutOffSprite;
            if (sprite != null) _leaveNextBBSwitch.sprite = sprite;
        }

        // Leave after BB = keep playing until our next big blind has been played,
        // then the server moves us to spectator. Toggle: tapping it again before
        // then cancels. Drawer stays open so the switch is seen flipping.
        void LeaveNextBBButtonOnTap()
        {
            // The switch's own Button isn't faded with the row — honour the row.
            if (LeaveNextBB_Button != null && !LeaveNextBB_Button.interactable) return;

            var join = TableJoinHandler.Instance;
            if (join == null || join.IsSpectator) return;

            join.SetLeaveNextBB(!join.IsLeavingNextBB);
            RefreshLeaveNextBBToggle();
        }

        // On while sitting out, Off otherwise — spectators always read Off.
        private void RefreshSitOutToggle()
        {
            if (_sitOutSwitch == null) return;

            var join = TableJoinHandler.Instance;
            bool on = join != null && !join.IsSpectator && IsMeSittingOut();

            Sprite sprite = on ? sitOutOnSprite : sitOutOffSprite;
            if (sprite != null) _sitOutSwitch.sprite = sprite;
        }

        /// <summary>
        /// Find the buy-in popup when the inspector reference is empty. It starts
        /// inactive in the scene, so the search has to include inactive objects —
        /// and doing this means the popup works whether or not anyone remembered to
        /// drag it into the field.
        /// </summary>
        private void ResolveClubBuyInPanel()
        {
            if (clubBuyInPanel != null)
                return;

            ClubBuyInPanel[] found = FindObjectsOfType<ClubBuyInPanel>(true);

            if (found != null && found.Length > 0)
                clubBuyInPanel = found[0];
        }

        /// <summary>At a club table with no seat yet — either watching a live table
        /// or sitting on one that hasn't been created. Both are states the player
        /// lands in by tapping a club table, and both are fixed by buying in.</summary>
        private bool CanBuyClubSeat =>
            TableContext.IsClub &&
            (string.IsNullOrEmpty(TableContext.TableId) ||
             (TableJoinHandler.Instance != null && TableJoinHandler.Instance.IsSpectator));

        /// <summary>True once at least one group row points at a real object.</summary>
        private bool HasWiredGroups()
        {
            if (groups == null) return false;

            foreach (MenuGroup group in groups)
            {
                if (group?.Items == null) continue;

                foreach (MenuItem item in group.Items)
                    if (item != null && item.Row != null) return true;
            }

            return false;
        }

        // Fallback path only — toggles the button object itself. Prefabs whose row
        // wraps extra decoration around the button should be wired into `groups`
        // instead, where the row object is named explicitly.
        private static void SetRowActive(Button button, bool active)
        {
            if (button == null) return;
            button.gameObject.SetActive(active);
        }

        private const float DISABLED_ROW_ALPHA = 0.4f;

        // Button's own disabled tint only reaches its target graphic, so the label
        // and icon stayed full colour and a dead row still read as tappable. Fade
        // the whole row through a CanvasGroup instead (added on first use).
        private static void SetRowInteractable(Button button, bool interactable)
        {
            if (button == null) return;

            button.interactable = interactable;

            var group = button.GetComponent<CanvasGroup>();
            if (group == null) group = button.gameObject.AddComponent<CanvasGroup>();

            group.alpha = interactable ? 1f : DISABLED_ROW_ALPHA;
        }

        private static void SetLabel(Button button, string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            if (button == null) return;

            var tmp = button.GetComponentInChildren<TextMeshProUGUI>(true);
            if (tmp != null) { tmp.text = text; return; }

            var legacy = button.GetComponentInChildren<Text>(true);
            if (legacy != null) legacy.text = text;
        }

        #endregion

        public void Close()
        {
            if (!_isOpen)
            {
                if (dimmer != null) dimmer.SetActive(false);
                return;
            }
            _isOpen = false;

            if (drawerPanel == null) return;
            StartSlide(_closedX, hideDimmerAtEnd: true);
        }

        private void StartSlide(float targetX, bool hideDimmerAtEnd)
        {
            if (_slideRoutine != null) StopCoroutine(_slideRoutine);
            _slideRoutine = StartCoroutine(SlideTo(targetX, hideDimmerAtEnd));
        }

        private IEnumerator SlideTo(float targetX, bool hideDimmerAtEnd)
        {
            float startX = drawerPanel.anchoredPosition.x;
            float t = 0f;

            while (t < slideDuration)
            {
                t += Time.unscaledDeltaTime;
                float p = Mathf.SmoothStep(0f, 1f, t / slideDuration);
                drawerPanel.anchoredPosition =
                    new Vector2(Mathf.Lerp(startX, targetX, p), drawerPanel.anchoredPosition.y);
                yield return null;
            }

            drawerPanel.anchoredPosition = new Vector2(targetX, drawerPanel.anchoredPosition.y);

            // On close: hide the dimmer and disable the drawer (back to default state).
            if (hideDimmerAtEnd)
            {
                if (dimmer != null) dimmer.SetActive(false);
                drawerPanel.gameObject.SetActive(false);
            }
        }

        private void OnStandUp()
        {
            Close();

            // Same row, two jobs. A pending stand-up is cancelled outright — no
            // confirm dialog, because the answer to "are you sure you want to keep
            // playing?" is never interesting, and nothing is lost by tapping it.
            var join = TableJoinHandler.Instance;

            if (join != null && join.IsStoodUp)
            {
                join.CancelStandUp();
                return;
            }

            // No confirm dialog either way: standing up is reversible until the
            // hand ends (the row becomes Cancel), so it goes straight through.
            // Between hands → spectator now; mid-hand → after the round, with a toast.
            if (join != null)
                join.RequestStandUp();
        }

        private void OnExit()
        {
            Close();
            // Full leave → back to wherever we came from. Reuses the existing
            // leave confirmation, which routes via TableExitRouter on confirm.
            if (LeaveTableHandler.Instance != null)
                LeaveTableHandler.Instance.OpenLeaveDialog();
        }


        // Back = leave the screen, keep the seat by sitting out, so the table doesn't
        // stall on our timer. No confirmation: straight back, like the reference
        // game. The server releases a sitting-out seat after 3 hands and returns
        // the chips.
        void BacktoHomeButtonOnTap()
        {
            EmitSitOut();
            Close();
            TableExitRouter.GoBack();
        }

        // Sit Out = stay on the table screen, just skip hands. The row is a toggle:
        // tapping it while sitting out comes back. Drawer stays open so the switch
        // is seen flipping.
        void SitOutButtonOnTap()
        {
            // The switch's own Button isn't faded with the row — honour the row.
            if (sitOutButton != null && !sitOutButton.interactable) return;

            if (IsMeSittingOut()) EmitComeBack();
            else                  EmitSitOut();

            RefreshSitOutToggle();
        }

        private void EmitComeBack()
        {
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

            // Clear the local sit-out flag so the next your_turn isn't auto-folded
            // while the server confirmation is in flight.
            if (TableJoinHandler.Instance != null)
                TableJoinHandler.Instance.NotifyComeBackRequested();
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


        void TopUpButtonOnTap()
        {
            // Observing a club table with no seat yet: Top Up has nothing to top up,
            // so the same row is the way back into the buy-in popup.
            if (CanBuyClubSeat)
            {
                TableContext.BeginClubBuyIn();
                OpenClubBuyInIfOwed();
                Close();
                return;
            }

            TopUpPanel.SetActive(true);
        }

        // ── Cashier ─────────────────────────────────────────────────────────
        // The Cashier and the club state it needs (role, pending requests) live
        // in the club code, which this assembly can't see. TableClubCashier fills
        // these in on the table; until it does, the row stays hidden.

        /// Whether this player may open the Cashier at this table.
        public static Func<bool> CanOpenCashier;

        /// Opens the Cashier (activates the panel and loads it).
        public static Action OpenCashier;

        void CashierButtonOnTap()
        {
            if (OpenCashier != null)
                OpenCashier();
            else if (CashierPanel != null)
                CashierPanel.SetActive(true);
        }

        void InsuranceButtonOnTap()
        {
            InsurancePanel.SetActive(true);
        }


        void WithdrawButtonOnTap()
        {
            if (WithdrawPanel != null) WithdrawPanel.SetActive(true);
            Close();
        }

        void AutoRebuyButtonOnTap()
        {
            if (AutoRebuyPanel != null) AutoRebuyPanel.SetActive(true);
            Close();
        }

        void ThemeButtonOnTap()
        {
            if (ThemePanel != null) ThemePanel.SetActive(true);
            Close();
        }

        void TableSettingsButtonOnTap()
        {
            if (TableSettingsPanel != null) TableSettingsPanel.SetActive(true);
            Close();
        }

        void HostPrivilegeButtonOnTap()
        {
            if (HostPrivilegePanel != null) HostPrivilegePanel.SetActive(true);
            Close();
        }
    }
}
