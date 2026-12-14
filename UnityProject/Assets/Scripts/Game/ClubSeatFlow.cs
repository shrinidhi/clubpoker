using ClubPoker.Auth;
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
        public static void WatchWithoutSeat()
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
                ActionTimeSecs = row.ActionTimeSecs,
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
            if (string.IsNullOrEmpty(row.ClubId) || string.IsNullOrEmpty(row.Id))
                return null;

            try
            {
                var rows = await AuthManager.Instance.GetClubTablesAsync(row.ClubId);

                if (rows == null)
                    return null;

                foreach (var r in rows)
                {
                    if (r != null && r.Id == row.Id)
                        return r.TableId;
                }
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[ClubSeatFlow] Re-check before create failed: {e.Message}");
            }

            return null;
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
