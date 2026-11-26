using UnityEngine;

namespace ClubPoker.Game
{
    /// <summary>
    /// Auto Rebuy / Auto Withdraw preferences.
    ///
    /// Stored in PlayerPrefs for now. The agreed destination is the player profile
    /// on the backend, which has no field for it yet — when that lands, only Load()
    /// and Save() change and nothing else has to move.
    ///
    /// Auto rebuy is per table: it starts off at the default threshold on every new
    /// table (see <see cref="ResetForNewTable"/>). It's still saved so a held seat
    /// shows what the server is running after a reconnect or app restart. Auto
    /// withdraw stays a player preference that follows you between tables.
    /// </summary>
    public static class AutoRebuySettings
    {
        // ".v2": auto rebuy used to default to on, and every buy-in saved the toggle,
        // so the old key holds "on" for nearly everyone without them ever choosing
        // it. A fresh key starts all players off once; their own choice from then
        // on is kept.
        private const string KEY_REBUY_ON     = "autoRebuy.enabled.v2";
        private const string KEY_REBUY_PCT    = "autoRebuy.thresholdPercent";
        private const string KEY_WITHDRAW_ON  = "autoWithdraw.enabled";
        private const string KEY_WITHDRAW_MUL = "autoWithdraw.multiple";
        private const string KEY_INITIAL_BUY  = "autoRebuy.initialBuyIn";
        private const string KEY_WITHDRAW_SET = "autoWithdraw.configured";

        /// Auto rebuy is off by default: buying chips again is the player's call.
        /// Switching it on in the buy-in screen starts the threshold at
        /// <see cref="DefaultRebuyPercent"/>.
        public const int DefaultRebuyPercent = 10;

        public static bool AutoRebuyEnabled      { get; set; } = false;
        public static int  RebuyThresholdPercent { get; set; } = DefaultRebuyPercent;

        public static bool AutoWithdrawEnabled   { get; set; }
        public static int  WithdrawMultiple      { get; set; } = 1;

        /// <summary>
        /// The player has set the withdraw rule at least once (or the server acked
        /// one). Until then the autoWithdraw block is omitted from
        /// player:auto_config so a rebuy edit can't overwrite a rule that was never
        /// chosen.
        /// </summary>
        public static bool WithdrawConfigured    { get; set; }

        /// <summary>
        /// What the player bought in with. Both features are relative to it, and it
        /// is not in game:state_update — so it is captured at buy-in time and kept
        /// here, where it survives a reconnect.
        /// </summary>
        public static int InitialBuyIn { get; set; }

        private static bool _loaded;

        public static void EnsureLoaded()
        {
            if (_loaded)
                return;

            // Nothing saved yet = a first-time player: auto rebuy off, threshold
            // ready at 10% for when they switch it on.
            AutoRebuyEnabled      = PlayerPrefs.GetInt(KEY_REBUY_ON, 0) == 1;
            RebuyThresholdPercent = PlayerPrefs.GetInt(KEY_REBUY_PCT, DefaultRebuyPercent);
            AutoWithdrawEnabled   = PlayerPrefs.GetInt(KEY_WITHDRAW_ON, 0) == 1;
            WithdrawMultiple      = Mathf.Max(1, PlayerPrefs.GetInt(KEY_WITHDRAW_MUL, 1));
            InitialBuyIn          = PlayerPrefs.GetInt(KEY_INITIAL_BUY, 0);
            WithdrawConfigured    = PlayerPrefs.GetInt(KEY_WITHDRAW_SET, 0) == 1;

            _loaded = true;
        }

        /// <summary>
        /// Auto rebuy is per table: what was set for one table doesn't carry over to
        /// the next. Called when the seat is given up (leave, bust, disband) so the
        /// next table — and its in-table panel — starts off at the default
        /// threshold. A held seat (Back to Club) isn't a leave and keeps its setting,
        /// which is what the server is still running for it.
        /// </summary>
        public static void ResetForNewTable()
        {
            EnsureLoaded();

            if (!AutoRebuyEnabled && RebuyThresholdPercent == DefaultRebuyPercent)
                return;

            AutoRebuyEnabled = false;
            RebuyThresholdPercent = DefaultRebuyPercent;
            Save();
        }

        public static void Save()
        {
            PlayerPrefs.SetInt(KEY_REBUY_ON,     AutoRebuyEnabled ? 1 : 0);
            PlayerPrefs.SetInt(KEY_REBUY_PCT,    RebuyThresholdPercent);
            PlayerPrefs.SetInt(KEY_WITHDRAW_ON,  AutoWithdrawEnabled ? 1 : 0);
            PlayerPrefs.SetInt(KEY_WITHDRAW_MUL, WithdrawMultiple);
            PlayerPrefs.SetInt(KEY_INITIAL_BUY,  InitialBuyIn);
            PlayerPrefs.SetInt(KEY_WITHDRAW_SET, WithdrawConfigured ? 1 : 0);
            PlayerPrefs.Save();

            _loaded = true;
        }
    }
}
