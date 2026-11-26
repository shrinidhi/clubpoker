using ClubPoker.Networking.Models;
using System;
//
// Contains ONLY view-facing types and runtime state.
// All fields are derived from actual server responses.
// No hardcoded values live here.

namespace ClubPoker.Auth
{
    // ── Result types — returned by AuthManager to Views ───────────────────────
    // Views call AuthManager methods and switch on these results.
    // They never parse API responses or touch TokenStore directly.

    /// <summary>
    /// What AuthManager.BuyInAndJoinAsync got back. Either way the caller goes
    /// on into the table; the seat and stack come from game:state_update.
    /// </summary>
    public class SeatResult
    {
        /// The seat call's response. Null when AlreadySeated.
        public JoinTableResponse Joined;

        /// We already hold a live seat at this table (alreadySeated: true, or G016
        /// from a server on older code). Nothing new was debited. Not an error —
        /// rejoin that seat. No "bought in" message, and never /leave (that's what
        /// unseats us).
        public bool AlreadySeated;

        /// AlreadySeated only: the stack we already have there (0 = unknown) and
        /// our seat (-1 = unknown). Show this, not the amount just typed.
        public int TableChips;
        public int Seat = -1;
    }

    public class AuthResult
    {
        public bool   Success      { get; set; }
        public string ErrorCode    { get; set; }
        public string ErrorMessage { get; set; }

        public static AuthResult Ok() => new AuthResult { Success = true };

        public static AuthResult Fail(string code, string message) =>
            new AuthResult { Success = false, ErrorCode = code, ErrorMessage = message };
    }

    /// <summary>
    /// Returned by AuthManager.RegisterAsync().
    /// On success, view reads AuthManager.Instance.Session.WalletChips
    /// to get the chip balance and drive any bonus animation.
    /// </summary>
    public class RegisterResult : AuthResult { }

    /// <summary>
    /// Returned by AuthManager.VerifySelfExclusion…Async(). VerificationToken is
    /// short-lived and goes straight into SelfExcludeAsync.
    /// </summary>
    public class SelfExclusionVerifyResult : AuthResult
    {
        public string VerificationToken { get; set; }

        public static SelfExclusionVerifyResult Ok(string token) =>
            new SelfExclusionVerifyResult { Success = true, VerificationToken = token };

        public new static SelfExclusionVerifyResult Fail(string code, string message) =>
            new SelfExclusionVerifyResult { Success = false, ErrorCode = code, ErrorMessage = message };
    }

    /// <summary>
    /// Returned by AuthManager.RequestPasswordResetAsync().
    /// DevCode is the emailed code — dev server only, null in prod.
    /// </summary>
    public class PasswordResetRequestResult : AuthResult
    {
        public string DevCode { get; set; }
    }

    /// <summary>
    /// Returned by AuthManager.VerifyPasswordResetCodeAsync().
    /// ResetToken is passed on to ResetPasswordAsync().
    /// </summary>
    public class PasswordResetCodeResult : AuthResult
    {
        public string ResetToken { get; set; }
    }

    /// <summary>
    /// Returned by AuthManager.LoginAsync().
    /// LockoutRemainingSeconds is populated on A007 (account locked)
    /// and comes directly from the server error response.
    /// </summary>
    public class LoginResult : AuthResult
    {
        /// <summary>
        /// Seconds until the account lockout lifts.
        /// Sourced from ApiError.LockoutRemainingSeconds in the server response.
        /// The view uses this to drive the countdown timer display.
        /// </summary>
        public int? LockoutRemainingSeconds { get; set; }
    }

    public class UpdateProfileResult : AuthResult { }

    /// <summary>Result of asking for a bind-email code.</summary>
    public class BindEmailCodeResult : AuthResult
    {
        /// <summary>Minutes the code stays valid; null when the server didn't say.</summary>
        public int? ExpiresInMinutes { get; set; }
    }
   

    // ── UserSession — runtime player identity ─────────────────────────────────
    // Populated by AuthManager after any successful auth flow.
    // All fields map directly to PlayerData or GuestPlayerData from the server.
    // Any system that needs the current player reads AuthManager.Instance.Session.

    public class UserSession
    {
        // From PlayerData / GuestPlayerData
        public string Id          { get; set; }
        public string Username    { get; set; }
        public string Nickname    { get; set; }
        public string Email       { get; set; }
        public string Avatar      { get; set; }
        public int    WalletChips { get; set; }
        public string Role        { get; set; }
        public DateTime? LastDailyBonus { get; set; }
        public bool   IsGuest     { get; set; }

        // Public player ID. Null until the server assigns one.
        public string PlayerCode  { get; set; }

        // Account creation date. Not on PlayerData — only /profile/full carries it, so
        // it stays null until GetPlayerProfileAsync has run once for this session.
        public DateTime? RegisteredAt { get; set; }

        // True once /profile/full has loaded for this session. Lets screens fetch it
        // at most once even when the fields they want come back null.
        public bool HasFullProfile { get; set; }

        // How the account signs in: "google" | "facebook" | "apple", or null for
        // username + password. Set on a social login and from /profile/full.
        public string AuthProvider { get; set; }

        /// <summary>Name to show the player: nickname (display name) once set,
        /// username until then. Username stays the login handle.</summary>
        public string DisplayName =>
            !string.IsNullOrEmpty(Nickname) ? Nickname : Username;

        public bool IsLoggedIn => !string.IsNullOrEmpty(Id);
        public long ExpiresAt { get; set; }

        /// <summary>
        /// Build a session from a full PlayerData (register or login response).
        /// </summary>
        public static UserSession From(PlayerData player) => new UserSession
        {
            Id          = player.Id,
            PlayerCode  = player.PlayerCode,
            Username    = player.Username,
            Nickname    = player.Nickname,
           // Email       = player.Email,
            Avatar      = player.Avatar,
            WalletChips = player.WalletChips,
            Role        = player.Role,
            LastDailyBonus = player.LastDailyBonus,
            IsGuest     = false
        };

        /// <summary>
        /// Build a session from a GuestPlayerData (guest response).
        /// Email is not returned by the guest endpoint so it stays null.
        /// </summary>
        public static UserSession FromGuest(GuestPlayerData player, DateTime expiresAt) => new UserSession
        {
            Id          = player.Id,
            Username    = player.Username,
            Avatar      = player.Avatar,
            WalletChips = player.WalletChips,
            Role        = "guest",
            LastDailyBonus = player.LastDailyBonus,
            IsGuest     = player.IsGuest,
            ExpiresAt      = new DateTimeOffset(expiresAt).ToUnixTimeSeconds()
        };
    }

    // ── Guest feature gate ────────────────────────────────────────────────────
    // Views call AuthManager.IsFeatureRestrictedForGuest(feature) and show
    // the upgrade prompt if true.
    // These map to the restrictions defined in the guest endpoint docs.

    public enum GuestRestrictedFeature
    {
        Leaderboard,
        HandHistory,
        ProfileEdit,
        CreateTable,
        Transaction,
        CreateClub,
        SearchClub,
        Tournament,
        AccountSettings,
    }
}