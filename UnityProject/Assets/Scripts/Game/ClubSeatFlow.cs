using ClubPoker.Auth;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace ClubPoker.Game
{
    /// <summary>
    /// The club table a player is currently buying into, and the deferred creation
    /// of the engine table behind it.
    ///
    /// A club table row is a template. The real (lobby) table it points at is only
    /// created when somebody actually sits down — tapping a row, looking at it and
    /// backing out must leave nothing behind, or the club fills with empty tables
    /// nobody opened on purpose.
    ///
    /// So the row travels here from the club screen, and <see cref="EnsureTableAsync"/>
    /// runs from the buy-in popup's confirm inside GameTable: create, link, and only
    /// then seat.
    /// </summary>
    public static class ClubSeatFlow
    {
        /// <summary>Club table row being bought into. Null outside the flow.</summary>
        public static ClubTableData Row { get; private set; }

        /// Engine table this flow created and has not linked to the club row yet.
        /// The link is deliberately the LAST call of the join — see LinkPendingAsync.
        private static string _pendingLinkTableId;

        /// <summary>Remember the row and mark a buy-in owed, so GameTable opens the
        /// popup on arrival.</summary>
        public static void Begin(ClubTableData row)
        {
            Row = row;
            TableContext.BeginClubBuyIn();
        }

        /// <summary>Seat taken (or the flow abandoned) — stop offering the buy-in.</summary>
        public static void End()
        {
            Row = null;
            _pendingLinkTableId = null;
            TableContext.EndClubBuyIn();
        }

        /// <summary>Drop the row without touching TableContext. Called from
        /// TableContext.Clear, which is already clearing the flag itself.</summary>
        public static void Forget()
        {
            Row = null;
            _pendingLinkTableId = null;
        }

        /// <summary>
        /// At a club table with no seat: watch it. Entering a club table lands here
        /// (no buy-in popup on arrival — "+" opens it), and so does closing the
        /// buy-in popup without buying in.
        ///  - Live table: watch it.
        ///  - Club row nobody has started (no table behind it yet): show the empty
        ///    seats; "+" opens the club buy-in, which creates and links the table.
        /// Only if neither can be shown does it go back.
        /// </summary>
        public static void WatchWithoutSeat() => WatchWithoutSeat(pollForStart: true);

        /// <param name="pollForStart">Keep re-reading an unstarted row until someone
        /// starts it. Off after a table closed under us: the switch to the row's next
        /// table then happens on "+".</param>
        private static void WatchWithoutSeat(bool pollForStart)
        {
            TableContext.EndClubBuyIn();

            string liveTableId = !string.IsNullOrEmpty(TableContext.TableId)
                ? TableContext.TableId
                : Row?.TableId;

            if (!string.IsNullOrEmpty(liveTableId) && TableJoinHandler.Instance != null)
            {
                Debug.Log($"[ClubSeatFlow] No seat — watching {liveTableId}");
                TableJoinHandler.Instance.WatchInPlace(liveTableId);
                return;
            }

            if (TableJoinHandler.Instance != null && PokerTableUI.Instance != null && Row != null)
            {
                TableJoinHandler.Instance.EnterAwaitingFirstBuyIn();

                if (PokerTableUI.Instance.ShowEmptyTableForBuyIn(Row.MaxSeats))
                {
                    Debug.Log("[ClubSeatFlow] No seat — showing the unstarted table");
                    if (pollForStart)
                        WatchForStartAsync(Row).Forget();
                    return;
                }

                Debug.LogWarning("[ClubSeatFlow] Table size unknown — can't show seats, going back");
            }

            TableExitRouter.GoBackAndClear();
        }

        private const int START_POLL_MS = 5000;

        // Bumped on every new wait, so only the latest loop keeps polling.
        private static int _startWatchVersion;

        /// <summary>
        /// Sitting at an unstarted club row: there's no table to watch, so nothing
        /// would show another member buying in and taking a seat. Re-read the row
        /// every few seconds; once it has a live table, switch to watching it, and
        /// that player's seat appears like on any running table.
        ///
        /// Interim, same as the club screen's 5s poll — replace with a socket event
        /// once the server announces link-club-table, or drop it if the server keeps
        /// a table linked to every row.
        /// </summary>
        private static async UniTaskVoid WatchForStartAsync(ClubTableData row)
        {
            int version = ++_startWatchVersion;

            while (true)
            {
                await UniTask.Delay(START_POLL_MS, ignoreTimeScale: true);

                // Stop once anything else moved on: another wait started, we left the
                // table screen, the flow ended, or a table is already ours to show
                // (our own buy-in created it, or a join is under way).
                if (version != _startWatchVersion ||
                    PokerTableUI.Instance == null ||
                    TableJoinHandler.Instance == null ||
                    Row != row ||
                    !string.IsNullOrEmpty(TableContext.TableId) ||
                    !TableJoinHandler.Instance.IsSpectator)
                    return;

                string liveTableId = await FetchLinkedTableIdAsync(row);

                if (version != _startWatchVersion || Row != row ||
                    PokerTableUI.Instance == null || TableJoinHandler.Instance == null ||
                    !string.IsNullOrEmpty(TableContext.TableId))
                    return;

                if (string.IsNullOrEmpty(liveTableId))
                    continue;

                Debug.Log($"[ClubSeatFlow] Row started by another member — watching {liveTableId}");

                row.TableId = liveTableId;
                TableContext.EnterFromClub(row, liveTableId, TableContext.BackScene);
                TableJoinHandler.Instance.WatchInPlace(liveTableId);
                return;
            }
        }

        /// <summary>
        /// Resolve the row to a live table id, creating the engine table the first
        /// time anyone buys in. Returns null if it couldn't be created.
        ///
        /// Creates only — the club row is linked by <see cref="LinkPendingAsync"/>
        /// once the seat is actually taken.
        /// </summary>
        public static async UniTask<string> EnsureTableAsync()
        {
            // Already live — either the row was linked before we got here, or another
            // member created it while this popup was open.
            if (!string.IsNullOrEmpty(TableContext.TableId))
                return TableContext.TableId;

            ClubTableData row = Row;

            if (row == null)
                return null;

            if (!string.IsNullOrEmpty(row.TableId))
            {
                // Second and later players: the row is already linked, so no create
                // and no link-club-table — buy-in + join only.
                //
                // Keep the back destination the club screen set — this runs inside
                // GameTable, where the scene-derived default would be wrong.
                TableContext.EnterFromClub(row, row.TableId, TableContext.BackScene);
                return row.TableId;
            }

            // The row we carried in from the club screen is as old as the last list
            // refresh (5s poll / club:table_updated). Another member confirming their
            // buy-in inside that window has already created the engine table, and
            // creating a second one here puts the two of them at different tables.
            // Re-read the row immediately before creating so only a true simultaneous
            // confirm can still double-create.
            string linkedId = await FetchLinkedTableIdAsync(row);

            // Still linked to the table we were told is closed: clear it, or the
            // link for the new table loses to a dead one.
            if (!string.IsNullOrEmpty(linkedId) && linkedId == _closedTableId)
            {
                await AuthManager.Instance.UnlinkClubTableAsync(linkedId, row.ClubId, row.Id);
                linkedId = null;
            }

            if (!string.IsNullOrEmpty(linkedId))
            {
                row.TableId = linkedId;
                TableContext.EnterFromClub(row, linkedId, TableContext.BackScene);
                return linkedId;
            }

            var req = new CreateTableRequest
            {
                Variant    = row.Variant,
                MaxPlayers = row.MaxSeats,
                SmallBlind = row.SmallBlind,
                BigBlind   = row.BigBlind,
                MinBuyIn   = row.BuyInMin,
                MaxBuyIn   = row.BuyInMax,
                ClubId     = row.ClubId,
                Ante       = row.Ante,
                TurnTimerSeconds = row.ActionTimeSecs > 0 ? row.ActionTimeSecs : (int?)null,
                GameLength = row.DurationMinutes > 0 ? row.DurationMinutes : (int?)null,
                StraddleEnabled = row.StraddleEnabled,
                VoluntaryStraddle = row.VoluntaryStraddle,
                RunItTwice = row.RunItTwice,
                BombPot = row.BombPot,
                BombPotAmount = row.BombPotAmount,
                BombPotEveryNHands = row.BombPotEveryNHands,
                // Fraction (0.05). Rows saved before the 0–10% switch hold the
                // raw percent (5), which the server now rejects — convert those.
                FeePercent = Core.TableFee.NormalizeFraction(row.FeePercent),
                FeeCapBBs = row.FeeCapBBs,
                JackpotEnabled = row.JackpotEnabled,
            };

            var res = await AuthManager.Instance.CreateTableAsync(req);
            string tableId = res?.TableId;

            if (string.IsNullOrEmpty(tableId))
                return null;

            // Link comes after the seat, not here. Buy-in or join can still fail —
            // linking first would publish this table to the whole club as the row's
            // live table while nobody is sitting at it.
            _pendingLinkTableId = tableId;

            // Re-enter with the final id so Back, the club-only menu rows and the
            // in-game popups all point at the right table.
            TableContext.EnterFromClub(row, tableId, TableContext.BackScene);

            return tableId;
        }

        /// <summary>
        /// Live tableId for this club row, straight from the server. Empty when the
        /// row still has no engine table behind it, or when the read failed — a
        /// failure falls through to create, which is the old behaviour.
        /// </summary>
        private static async UniTask<string> FetchLinkedTableIdAsync(ClubTableData row)
        {
            ClubTableData fresh = await FetchRowAsync(row.ClubId, row.Id);
            return fresh?.TableId;
        }

        /// <summary>The club row as the server has it now. Null when it couldn't be
        /// read or no longer exists.</summary>
        private static async UniTask<ClubTableData> FetchRowAsync(string clubId, string rowId)
        {
            if (string.IsNullOrEmpty(clubId) || string.IsNullOrEmpty(rowId))
                return null;

            try
            {
                var rows = await AuthManager.Instance.GetClubTablesAsync(clubId);

                if (rows == null)
                    return null;

                foreach (var r in rows)
                {
                    if (r != null && r.Id == rowId)
                        return r;
                }
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[ClubSeatFlow] Club row read failed: {e.Message}");
            }

            return null;
        }

        /// <summary>
        /// "+" while watching a club table: is the club row still on this table? The
        /// last seated player leaving closes it, and nothing tells the people still
        /// watching. Buying in here would then only fail.
        ///
        /// True when the row had moved on: the screen now follows the row and the
        /// club buy-in is open, so the caller must not claim the old table. False
        /// when the table is still the row's, or the row couldn't be read.
        /// </summary>
        public static async UniTask<bool> FollowRowIfMovedAsync(string tableId)
        {
            if (!TableContext.IsClub)
                return false;

            ClubTableData row = await FetchRowAsync(
                TableContext.ClubId, TableContext.Info?.ClubTableRowId);

            if (row == null || row.TableId == tableId || !StillWatching(row))
                return false;

            return RestartFromRow(row, tableId);
        }

        /// <summary>
        /// The server refused the seat because the table is closed, but the club row
        /// may still point at it (the table closes a moment before the row is
        /// cleared, and a failed unlink leaves it for good). Clear that link, then
        /// offer the buy-in for a fresh table.
        ///
        /// False when it couldn't be recovered; the caller shows the error.
        /// </summary>
        public static async UniTask<bool> RecoverFromClosedTableAsync(string tableId)
        {
            if (!TableContext.IsClub)
                return false;

            ClubTableData row = await FetchRowAsync(
                TableContext.ClubId, TableContext.Info?.ClubTableRowId);

            if (row == null)
                return false;

            if (row.TableId == tableId)
            {
                try
                {
                    await AuthManager.Instance.UnlinkClubTableAsync(tableId, row.ClubId, row.Id);
                }
                catch (System.Exception e)
                {
                    // Still linked: a fresh buy-in would only find the dead table again.
                    Debug.LogWarning($"[ClubSeatFlow] Clearing closed table failed: {e.Message}");
                    return false;
                }

                row.TableId = null;
            }

            return StillWatching(row) && RestartFromRow(row, tableId);
        }

        // Last table the server told us is closed.
        private static string _closedTableId;

        /// <summary>
        /// The server closed the table we're watching (everyone seated left). Leave
        /// it and show the row as it is now; "+" opens the club buy-in. If the row
        /// can't be read the screen stays as it was, and "+" re-checks it.
        /// </summary>
        public static async UniTaskVoid OnWatchedTableClosedAsync(string tableId)
        {
            _closedTableId = tableId;

            ClubTableData row = await FetchRowAsync(
                TableContext.ClubId, TableContext.Info?.ClubTableRowId);

            // "+" may have moved us on while the row was being read.
            if (row == null || !StillWatching(row) || TableContext.TableId != tableId)
                return;

            // The table closes a moment before the row is cleared.
            if (row.TableId == tableId)
                row.TableId = null;

            RestartFromRow(row, tableId, openBuyIn: false);
        }

        // The reads above take a moment; the player may have left or switched table.
        private static bool StillWatching(ClubTableData row) =>
            PokerTableUI.Instance != null &&
            TableJoinHandler.Instance != null &&
            TableJoinHandler.Instance.IsSpectator &&
            TableContext.IsClub &&
            TableContext.Info?.ClubTableRowId == row.Id;

        /// <summary>Drop the closed table and stand where the row is now: watching
        /// its new table, or at an unstarted one. Then open the club buy-in, when
        /// the player asked for a seat.</summary>
        private static bool RestartFromRow(ClubTableData row, string closedTableId,
                                           bool openBuyIn = true)
        {
            Debug.Log($"[ClubSeatFlow] {closedTableId} is closed — row is now on " +
                      (string.IsNullOrEmpty(row.TableId) ? "no table" : row.TableId));

            Row = row;
            _pendingLinkTableId = null;
            TableContext.EnterFromClub(row, row.TableId, TableContext.BackScene);

            // Leaving the screen from here must not act on the closed table.
            if (SocketManager.Instance != null)
                SocketManager.Instance.ClearCurrentTable();

            if (GameStateManager.Instance != null)
                GameStateManager.Instance.Clear();

            WatchWithoutSeat(pollForStart: false);

            // No seat asked for, or nothing to show for this row and we've been
            // sent back to the club.
            if (!openBuyIn || Row == null)
                return true;

            PokerTableUI.RequestClubBuyIn();
            return true;
        }

        /// <summary>
        /// Point the club row at the table we just created, now that a player is
        /// actually seated at it: POST link-club-table. No-op for anyone joining a
        /// row that was already linked.
        ///
        /// Returns the table the player should end up at: null to stay where they
        /// are, or — CP-205 — the winner's table id when two members created tables
        /// for the same row at the same time and the other link landed first. The
        /// caller then leaves our orphaned table and joins that one instead.
        ///
        /// A failure here leaves a live table the row doesn't know about — the
        /// player stays seated (they're already in the hand) and the next arrival
        /// creates a second table, so it's logged loudly rather than swallowed.
        /// </summary>
        public static async UniTask<string> LinkPendingAsync()
        {
            string tableId = _pendingLinkTableId;
            ClubTableData row = Row;

            if (string.IsNullOrEmpty(tableId) || row == null)
                return null;

            _pendingLinkTableId = null;

            try
            {
                var res = await AuthManager.Instance.LinkClubTableAsync(tableId, row.ClubId, row.Id);

                if (res?.linked == false && !string.IsNullOrEmpty(res.existingTableId) &&
                    res.existingTableId != tableId)
                {
                    Debug.LogWarning($"[ClubSeatFlow] Lost link race — row already on " +
                                     $"{res.existingTableId}, abandoning {tableId}");

                    row.TableId = res.existingTableId;
                    TableContext.EnterFromClub(row, res.existingTableId, TableContext.BackScene);
                    return res.existingTableId;
                }

                row.TableId = tableId;
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[ClubSeatFlow] Link club table failed: {e.Message}");
            }

            return null;
        }
    }
}
