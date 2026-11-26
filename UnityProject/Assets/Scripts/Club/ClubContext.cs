using System;
using UnityEngine;
using ClubPoker.Networking.Models;

public enum ClubRole { Member, Agent, Manager, Creator }

public static class ClubContext
{
    /// <summary>
    /// Agent / Super Agent roles and downline management are hidden for now — clubs
    /// run with Creator, Manager and Member only. Existing agents still show as such.
    /// Flip to bring the role buttons, Agent tab and agent actions back.
    /// </summary>
    public const bool AgentRoleEnabled = false;

    /// <summary>
    /// Full club detail from GET /api/clubs/{clubId}, fetched once when the club opens.
    /// Carries createdAt, feeAllocPercent, scrollMessage, chipPool… Refresh it via
    /// <see cref="SetClubDetail"/> after any PUT that changes these fields.
    /// </summary>
    public static ClubDetailData ClubDetail { get; private set; }

    // Club creation date, parsed from ClubDetail. Bounds how far back the date pickers
    // and the Data/Career range arrows may go.
    public static DateTime? ClubCreatedAt { get; private set; }

    /// Hard cap so an old club doesn't render dozens of month blocks.
    private const int MaxMonthsBack = 12;

    /// <summary>
    /// Earliest selectable day: the first of the club's creation month. Falls back to
    /// the previous month while creation date is unknown. Single source of truth —
    /// the club screens pass it to DateRangePopupView.Open and the range arrows read it.
    /// </summary>
    public static DateTime MinSelectableDate
    {
        get
        {
            DateTime today = DateTime.Today;
            DateTime currentMonth = new DateTime(today.Year, today.Month, 1);

            if (!ClubCreatedAt.HasValue)
                return currentMonth.AddMonths(-1);   // unknown → previous + current

            DateTime created = ClubCreatedAt.Value.ToLocalTime();
            DateTime createdMonth = new DateTime(created.Year, created.Month, 1);

            if (createdMonth > currentMonth) return currentMonth;   // created today

            DateTime floor = currentMonth.AddMonths(-MaxMonthsBack);
            return createdMonth < floor ? floor : createdMonth;
        }
    }

    /// <summary>Fired whenever the cached club detail changes (name, badge, fee %, scroll
    /// message…). Screens showing club info subscribe to refresh live.</summary>
    public static event Action<ClubDetailData> OnClubDetailChanged;

    /// <summary>Fired when the club's tables change from our own actions (e.g. Admin ▸
    /// Disband Empty Tables), so the home table list can reload.</summary>
    public static event Action OnClubTablesChanged;

    public static void RaiseClubTablesChanged() => OnClubTablesChanged?.Invoke();

    /// <summary>Cache the club detail and derive the values other screens read.</summary>
    public static void SetClubDetail(ClubDetailData detail)
    {
        ClubDetail = detail;

        ClubCreatedAt = detail != null && DateTime.TryParse(detail.CreatedAt, null,
            System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime dt)
            ? dt
            : (DateTime?)null;

        OnClubDetailChanged?.Invoke(detail);
    }

    /// <summary>Current fee allocation %, 0 while the detail hasn't loaded.</summary>
    public static int FeeAllocPercent => ClubDetail?.FeeAllocPercent ?? 0;

    /// Club code, safe to read any time: ClubDetail loads async after the club
    /// opens, so fall back to the club-list entry (set the moment it's selected).
    public static string ClubCode => ClubDetail?.ClubCode ?? SelectedClub?.ClubCode;

    public static string   ClubId       { get; private set; }
    public static string   ClubName     { get; private set; }
    public static long     PoolChips    { get; private set; }
    public static long     MembersChips { get; private set; }
    public static long     AgentsCredit { get; private set; }
    public static ClubRole UserRole     { get; private set; }

    public static bool Is_TableManager { get; private set; }

    // Full club selected in the carousel — survives the MainMenu → ClubScene load.
    public static ClubListData SelectedClub { get; private set; }

    /// Set by Create Club: the club scene opens the Club Profile (name / notice /
    /// icon) once on arrival, so a new club can be set up straight away. Consumed there.
    public static bool OpenProfileOnEntry { get; set; }

    /// Set by a chip request banner tap: the club scene opens the Cashier on its
    /// requests tab once on arrival. Consumed there.
    public static bool OpenCashierOnEntry { get; set; }

    /// Set by a scrolling message's Go from outside its club: the club scene joins this
    /// table row once its tables have loaded. Consumed there.
    public static string JoinTableOnEntry { get; set; }

    public static bool IsAdmin      => UserRole == ClubRole.Creator;

    /// Cashier staff: open the Cashier, send out / claim back, handle chip requests and
    /// fund the club pool with diamonds. Everyone else can only request chips.
    /// Agent is left out until product decides — add it here if they get the right.
    /// Table Managers aren't Cashier staff either: they have no bottom bar (so no
    /// Cashier) and request chips like a member.
    public static bool CanManageChips =>
        UserRole == ClubRole.Creator ||
        (UserRole == ClubRole.Manager && !Is_TableManager);
    public static bool AutoReject   { get; set; }
    /// <summary>Pending chip requests for this club (from /chips/summary). Raises
    /// OnPendingCountChanged so the Cashier red dot follows it.</summary>
    public static int PendingCount
    {
        get => _pendingCount;
        set
        {
            if (_pendingCount == value) return;
            _pendingCount = value;
            OnPendingCountChanged?.Invoke(value);
        }
    }
    private static int _pendingCount;

    public static event Action<int> OnPendingCountChanged;

    /// <summary>When the player last asked to open a club (Time.realtimeSinceStartup),
    /// so ClubScene can log how long the open took. -1 = not set.</summary>
    public static float OpenRequestedAt { get; private set; } = -1f;

    /// <summary>Seconds since the club was tapped, for timing logs ("-" if unknown).</summary>
    public static string SinceOpenRequested =>
        OpenRequestedAt < 0f ? "-" : $"{Time.realtimeSinceStartup - OpenRequestedAt:0.00}s";

    public static void SelectClub(ClubListData club)
    {
        OpenRequestedAt = Time.realtimeSinceStartup;
        SelectedClub = club;
        if (club != null)
            Set(club.ClubId, club.Name, ParseRole(club.Role), 0, 0, 0,club.IsTableManager);
    }

    public static void Set(string clubId, string clubName, ClubRole role,
                           long poolChips, long membersChips, long agentsCredit , bool is_Tablemanager)
    {
        ClubId       = clubId;
        ClubName     = clubName;
        UserRole     = role;
        PoolChips    = poolChips;
        MembersChips = membersChips;
        AgentsCredit = agentsCredit;
        Is_TableManager = is_Tablemanager;
    }

    /// <summary>Fired when the pool / members / agent-credit figures change, so the
    /// club home header follows a cashier action without a re-entry.</summary>
    public static event Action OnPoolChipsChanged;

    public static void UpdatePoolChips(long pool, long members, long agents)
    {
        PoolChips    = pool;
        MembersChips = members;
        AgentsCredit = agents;

        // The home header prefers ClubDetail.ChipPool; keep it in step so a later
        // detail refresh (badge/name edit) doesn't paint the old pool back.
        if (ClubDetail != null) ClubDetail.ChipPool = pool;

        OnPoolChipsChanged?.Invoke();
    }

    public static ClubRole ParseRole(string role)
    {
        return role?.ToUpper() switch
        {
            "CREATOR" => ClubRole.Creator,
            "MANAGER" => ClubRole.Manager,
            "AGENT"   => ClubRole.Agent,
            _         => ClubRole.Member,
        };
    }

    public static void Clear()
    {
        ClubId = null;
        ClubName = null;
        PoolChips = MembersChips = AgentsCredit = 0;
        PendingCount = 0;
        UserRole = ClubRole.Member;
        SelectedClub = null;
        ClubDetail = null;
        ClubCreatedAt = null;
        Is_TableManager = false;
    }
}
