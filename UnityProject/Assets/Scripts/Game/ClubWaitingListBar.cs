using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Auth;
using ClubPoker.Core;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;

namespace ClubPoker.Game
{
    /// <summary>
    /// Bottom-left waiting-list bar on a club table, for a player who is
    /// watching a full table (or already queued). Club tables only — lobby and friend tables keep their own
    /// Watch &amp; Wait flow (auto-join, auto-seat).
    ///
    ///   Not on the list: "There are N players in line"   [Join Waiting List]
    ///   On the list:     "You are #N on the waiting list" [Leave Waiting List]
    ///
    /// When the server offers a seat (table:seat_available) the
    /// <see cref="SeatReservedPopup"/> asks the player to confirm the buy-in;
    /// Confirm runs the same claim as tapping "+".
    ///
    /// The list is re-read over REST — on show, after table:waiting_list_updated
    /// (its payload isn't confirmed yet), and on a slow poll as a fallback.
    /// </summary>
    public class ClubWaitingListBar : MonoBehaviour
    {
        [SerializeField] private GameObject barRoot;
        [SerializeField] private TextMeshProUGUI statusText;
        [SerializeField] private Button actionButton;
        [SerializeField] private TextMeshProUGUI actionButtonText;
        [SerializeField] private SeatReservedPopup seatReservedPopup;

        private const float POLL_SECONDS = 15f;

        private string _tableId;
        private bool _shown;
        private bool _onList;
        private int _position;
        private int _count;
        private bool _busy;
        private float _nextPollAt;

        // Bumped whenever the table changes, so a reply for the old table is dropped.
        private int _version;

        private void Awake()
        {
            if (actionButton != null)
                actionButton.onClick.AddListener(OnActionTapped);

            if (barRoot != null)
                barRoot.SetActive(false);
        }

        private void OnEnable()
        {
            TableJoinHandler.ClubSeatOffered += OnSeatOffered;
            TableJoinHandler.WaitingListChanged += OnListChanged;
            TableJoinHandler.WaitingListReceived += OnListReceived;
        }

        private void OnDisable()
        {
            TableJoinHandler.ClubSeatOffered -= OnSeatOffered;
            TableJoinHandler.WaitingListChanged -= OnListChanged;
            TableJoinHandler.WaitingListReceived -= OnListReceived;
        }

        private void OnDestroy()
        {
            if (actionButton != null)
                actionButton.onClick.RemoveListener(OnActionTapped);

            // Leaving the table screen (Exit or Back) takes us out of the queue —
            // a seat offered to someone who's gone would only time out.
            if (_onList && !string.IsNullOrEmpty(_tableId) && AuthManager.Instance != null)
                AuthManager.Instance.LeaveWaitingListAsync(_tableId).Forget();
        }

        private void Update()
        {
            string tableId = SocketManager.Instance != null
                ? SocketManager.Instance.CurrentTableId
                : null;

            if (tableId != _tableId)
                ResetFor(tableId);

            bool show = ShouldShow();

            if (show != _shown)
            {
                _shown = show;

                if (barRoot != null)
                    barRoot.SetActive(show);

                if (show)
                {
                    Render();
                    RefreshAsync().Forget();
                }
                else if (seatReservedPopup != null)
                {
                    // Seated, waiting on the host, or left: any offer is moot.
                    seatReservedPopup.Hide();
                }
            }

            if (_shown && !_busy && Time.unscaledTime >= _nextPollAt)
                RefreshAsync().Forget();
        }

        private void ResetFor(string tableId)
        {
            // Moved off a table we were queued at: drop that place too.
            if (_onList && !string.IsNullOrEmpty(_tableId) && AuthManager.Instance != null)
                AuthManager.Instance.LeaveWaitingListAsync(_tableId).Forget();

            _version++;
            _tableId = tableId;
            _onList = false;
            _position = 0;
            _count = 0;
            _busy = false;
            _shown = false;

            if (barRoot != null)
                barRoot.SetActive(false);

            if (seatReservedPopup != null)
                seatReservedPopup.Hide();
        }

        private bool ShouldShow()
        {
            if (!TableContext.IsClub || string.IsNullOrEmpty(_tableId))
                return false;

            TableJoinHandler join = TableJoinHandler.Instance;

            if (join == null || !join.IsSpectator || join.IsAwaitingBuyInApproval)
            {
                // Seated now — the server takes a seated player off the list.
                _onList = false;
                return false;
            }

            // Already queued: keep the bar (position + Leave) even once a seat frees
            // up — that seat is about to be offered to the front of the line.
            if (_onList)
                return true;

            // Otherwise only on a full table. With a free seat the "+" is the way in.
            // Seat count, not hand state — "hand running" blinked between hands.
            return PokerTableUI.Instance != null && PokerTableUI.Instance.IsTableFull;
        }

        private void Render()
        {
            if (statusText != null)
            {
                statusText.text = _onList
                    ? Loc.Get("waitlist.your_position", ("position", _position > 0 ? _position : 1))
                    : Loc.Get("waitlist.players_in_line", ("count", _count));
            }

            if (actionButtonText != null)
                actionButtonText.text = Loc.Get(_onList ? "waitlist.leave" : "waitlist.join");

            if (actionButton != null)
                actionButton.interactable = !_busy;
        }

        private async UniTaskVoid RefreshAsync()
        {
            _nextPollAt = Time.unscaledTime + POLL_SECONDS;

            if (AuthManager.Instance == null || string.IsNullOrEmpty(_tableId))
                return;

            int version = _version;
            WaitingListResponse list = await AuthManager.Instance.GetWaitingListAsync(_tableId);

            // A join / leave in flight owns the state until it answers.
            if (this == null || version != _version || list == null || _busy)
                return;

            Apply(list);
        }

        /// <summary>Take a full queue (REST or socket) and show where we stand.</summary>
        private void Apply(WaitingListResponse list)
        {
            string myId = AuthManager.Instance != null ? AuthManager.Instance.Session?.Id : null;

            _count = list.Count;
            _onList = false;
            _position = 0;

            if (list.WaitingList != null && !string.IsNullOrEmpty(myId))
            {
                foreach (WaitingPlayerData player in list.WaitingList)
                {
                    if (player == null || player.PlayerId != myId)
                        continue;

                    _onList = true;
                    _position = player.Position;
                    break;
                }
            }

            Render();
        }

        // Frame the socket handed us the list — the WaitingListChanged that follows
        // in the same frame needn't re-read it over REST.
        private int _pushedFrame = -1;

        /// <summary>table:waiting_list_updated already carries the whole queue.</summary>
        private void OnListReceived(string tableId, WaitingListResponse list)
        {
            if (list == null || tableId != _tableId || _busy)
                return;

            _pushedFrame = Time.frameCount;
            _nextPollAt = Time.unscaledTime + POLL_SECONDS;
            Apply(list);
        }

        private void OnListChanged()
        {
            if (Time.frameCount == _pushedFrame)
                return;

            // Also while hidden: joining from the Real Time Result panel at a table
            // with a free seat has to bring the bar up with our position.
            if (!_busy && TableContext.IsClub && !string.IsNullOrEmpty(_tableId))
                RefreshAsync().Forget();
        }

        private void OnActionTapped()
        {
            if (_busy)
                return;

            if (_onList)
                LeaveAsync().Forget();
            else
                JoinAsync().Forget();
        }

        private async UniTaskVoid JoinAsync()
        {
            int version = _version;
            string tableId = _tableId;

            _busy = true;
            Render();

            JoinWaitingListResponse response = await AuthManager.Instance.JoinWaitingList(tableId);

            if (this == null || version != _version)
                return;

            _busy = false;

            if (response != null && response.Joined)
            {
                _onList = true;
                _position = response.Position;
                _count = response.Waiting;
                TableJoinHandler.NotifyWaitingListChanged();
            }
            else
            {
                ToastEvents.Show(Loc.Get("waitlist.join_failed"));
            }

            Render();
        }

        private async UniTaskVoid LeaveAsync()
        {
            int version = _version;
            string tableId = _tableId;

            _busy = true;
            Render();

            LeaveWaitingListResponse response = await AuthManager.Instance.LeaveWaitingListAsync(tableId);

            if (this == null || version != _version)
                return;

            _busy = false;

            if (response != null && response.Left)
            {
                _onList = false;
                _position = 0;
                _count = response.Waiting;
                TableJoinHandler.NotifyWaitingListChanged();
            }
            else
            {
                ToastEvents.Show(Loc.Get("waitlist.leave_failed"));
            }

            Render();
        }

        /// <summary>table:seat_available on this club table: ask before buying in.</summary>
        private void OnSeatOffered(string tableId)
        {
            if (string.IsNullOrEmpty(tableId) || tableId != _tableId)
                return;

            if (seatReservedPopup == null)
            {
                Debug.LogError("[WaitingList] Seat offered but no SeatReservedPopup is wired.");
                return;
            }

            Debug.Log($"[WaitingList] Seat reserved at {tableId} — asking to confirm");

            seatReservedPopup.Show(
                onConfirm: () => ClaimReservedSeatAsync(tableId).Forget(),
                // Turning the seat down takes us off the list, so the next player
                // in line gets the offer.
                onCancel: () =>
                {
                    if (_onList && !_busy)
                        LeaveAsync().Forget();
                },
                // Not answered in time: the server decides what happens to our
                // place — read it back rather than guess.
                onTimeout: () => RefreshAsync().Forget());
        }

        private const float HAND_END_MAX_WAIT_SECONDS = 90f;

        /// <summary>
        /// Confirm on the reserved-seat popup: open the buy-in popup for this table.
        ///
        /// The seat usually frees up mid-hand (someone stands up or leaves), and the
        /// take-seat claim refuses while cards are live — so wait for the gap
        /// between hands first instead of failing with "hand in progress".
        /// Always asks for the amount, even for a player who sat here before.
        /// </summary>
        private async UniTaskVoid ClaimReservedSeatAsync(string tableId)
        {
            float deadline = Time.realtimeSinceStartup + HAND_END_MAX_WAIT_SECONDS;

            while (TakeSeatFlow.IsHandRunning() && Time.realtimeSinceStartup < deadline)
            {
                await UniTask.Delay(500, ignoreTimeScale: true);

                if (this == null || tableId != _tableId)
                    return;
            }

            TableJoinHandler join = TableJoinHandler.Instance;

            // Left, seated some other way, or a claim already open: nothing to do.
            if (this == null || tableId != _tableId || join == null ||
                !join.IsSpectator || join.IsAwaitingBuyInApproval || TakeSeatFlow.IsInFlight)
                return;

            await TakeSeatFlow.ClaimSeatAsync(tableId, alwaysAsk: true);
        }
    }
}
