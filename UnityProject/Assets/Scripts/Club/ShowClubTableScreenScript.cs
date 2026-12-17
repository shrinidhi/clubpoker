using ClubPoker.Auth;
using ClubPoker.Core;
using ClubPoker.Networking.Models;
using ClubPoker.Game;
using Cysharp.Threading.Tasks;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using Newtonsoft.Json;
using System;
using TMPro;

public class ShowClubTableScreenScript : MonoBehaviour
{
    public Button Back_Button;
    public Transform Table_Content;
    public GameObject ClubTable_Prefab;

    public ClubListData ClubListData;

    public Image ClubBadge_Image;
    [Tooltip("Optional: club photo inside the badge (e.g. a child of ClubBadge_Image, within its padding). Empty → the photo replaces the badge sprite.")]
    public Image ExternalPhotoImage;
    public Text ClubName;
    public Text ClubCode;

    public ClubBadgeSO ClubBadgeSO;

    [Header("Create Table")]
    public Button Club_CreateTable_Button;
    public GameObject ClubCreateTable_Screen;
    public ClubCreateTableScreenScript ClubCreateTableScreenScript;

    // Buy-in for a club table happens *inside* GameTable: the player is taken
    // straight to the table with no seat and no socket join, and ClubBuyInPanel
    // (a GameTable prefab) opens there. This screen only flags that a buy-in is
    // owed — see TableContext.BeginClubBuyIn.

    [Header("Game Variants Info")]
    public Transform Variant_Content;
    public GameObject FilterTableByVariantPrefab;
    public TextAsset ClubTableVariantJson;

    [Header("Member View")]

    private string ClubID = "";

    // Prevent older async balance requests from overwriting a newer screen/club balance.
    private int chipsFetchVersion;

    private ClubTableVariantResponse clubTableVariantResponse;

    private List<ClubTableData> allTables = new List<ClubTableData>();

    // Static so the last list outlives the scene reload on return from a table.
    private static string _cachedTablesClubId;
    private static List<ClubTableData> _cachedTables;

    private List<FilterTableByVariantPrefabScrtipt> variantItems =
        new List<FilterTableByVariantPrefabScrtipt>();

    // Addressables key, not the scene's own name.
    private const string SCENE_GAME_TABLE = "Scene_GameTable";

    private const int PollIntervalMs = 5000;
    private bool _polling;
    private string _tablesSignature;

    private string selectedVariantKey = "all";
    private FilterTableByVariantPrefabScrtipt selectedVariantItem;

    public GameObject CreateTableButton;
    public GameObject PrivateTableButton;

    public Toggle OpenSeat_Toggle;
    public Toggle Running_Toggle;

    public GameObject MemberNotificationDot;

    public bool HasPendingMemberApplications { get; private set; }
    public string MemberNotificationClubId { get; private set; }
    private int applicationRequestVersion;

    [Header("Chips")]
    [Tooltip("This member's own club chips — what club tables are played with.")]
    public Text Chips_Count;

    [Tooltip("The club's chip pool. Optional; leave empty to hide the figure.")]
    public Text ClubPool_Count;

    [Tooltip("The whole My Chips bar. Members → Request Chips. " +
             "Creator/Manager → tap toasts 'send chips at the cashier'.")]
    public Button MyChips_Button;

    [Tooltip("Parts of the My Chips row greyed out for Creator/Manager (e.g. just the '+' " +
             "icon). Dimming only — clicks still go to MyChips_Button.")]
    public GameObject[] MyChipsDim_Targets;

    [Tooltip("'+' on the pool row → Exchange Chips. Creator/Manager only.")]
    public Button PoolAddChips_Button;

    [Tooltip("Whole pool row (icon + count + '+'). Hidden for members. Falls back to " +
             "ClubPool_Count + PoolAddChips_Button when empty.")]
    public GameObject ClubPool_Row;

    [Tooltip("Same instance the Cashier ▸ Trade view opens.")]
    public AddChipsModalScript ExchangeChipsModal;
    public RequestChipsModalScript RequestChipsModal;

    [Tooltip("Club notice in the header. TMP with Overflow = Ellipsis, so a long notice ends in \"…\".")]
    public TMPro.TextMeshProUGUI DescriptionText;


    public Button JackPotButton;
    public TextMeshProUGUI CurrentAmount;
    public GameObject JackPotScreen;

    public Button LeaderboardButton;
    public GameObject LeaderBoardScreen;
    public LeaderboardManager LeaderboardManager;
    private void Start()
    {
        if (Back_Button != null)
            Back_Button.onClick.AddListener(BackButtonOnTap);

        if (Club_CreateTable_Button != null)
            Club_CreateTable_Button.onClick.AddListener(Club_CreateTable_ButtonOnTap);

        if (MyChips_Button != null)
            MyChips_Button.onClick.AddListener(MyChips_ButtonOnTap);

        if (PoolAddChips_Button != null)
            PoolAddChips_Button.onClick.AddListener(PoolAddChips_ButtonOnTap);


        JackPotButton.onClick.AddListener(JackPotButtonOnTap);
        LeaderboardButton.onClick.AddListener(LeaderboardButtonOnTap);
        // Cashier + Member Management moved to ClubViewController (bottom bar).
        ParseVariantJson();
        GenerateVariantFilters();

        OpenSeat_Toggle.isOn = false;
        Running_Toggle.isOn = false;

        OpenSeat_Toggle.onValueChanged.AddListener(delegate { ApplyVariantFilter(); });
        Running_Toggle.onValueChanged.AddListener(delegate { ApplyVariantFilter(); });

        // Do not fetch the global wallet here. ClubID is assigned in ShowData(),
        // which starts the correct club-scoped balance refresh. Fetching here first
        // can briefly show the wrong balance while entering a club.
    }

    private void OnEnable()
    {
        ClubSocketHandler.OnTableUpdated += HandleTableUpdated;
        ClubContext.OnClubDetailChanged += OnClubDetailChanged;
        ClubContext.OnClubTablesChanged += OnClubTablesChanged;
        ClubContext.OnPoolChipsChanged += OnPoolChipsChanged;
        ClubWallet.OnChanged += OnClubChipsChanged;
        ClubSocketHandler.OnNewApplication += HandleApplicant;

        // Coming back to this screen: refresh applications. On scene entry OnEnable
        // runs before ShowData has set the club, and ShowData loads them itself —
        // calling here too sent the same request twice.
        if (ClubListData != null)
            LoadApplications().Forget();

        _polling = true;
        PollTables().Forget();
    }

    private void OnDisable()
    {
        ++applicationRequestVersion;
        ClubSocketHandler.OnTableUpdated -= HandleTableUpdated;
        ClubContext.OnClubDetailChanged -= OnClubDetailChanged;
        ClubContext.OnClubTablesChanged -= OnClubTablesChanged;
        ClubContext.OnPoolChipsChanged -= OnPoolChipsChanged;
        ClubWallet.OnChanged -= OnClubChipsChanged;
        ClubSocketHandler.OnNewApplication -= HandleApplicant;

        _polling = false;
    }

    void LeaderboardButtonOnTap()
    {
        LeaderBoardScreen.SetActive(true);
        LeaderboardManager.Reload();
    }
    void JackPotButtonOnTap()
    {
        JackPotScreen.SetActive(true);
    }
    private void HandleApplicant(ClubNewApplicationPayload payload)
    {
        string clubId = ClubContext.SelectedClub?.ClubId ?? ClubListData?.ClubId;
        if (payload == null ||
            !string.Equals(payload.ClubId, clubId, StringComparison.OrdinalIgnoreCase))
            return;

        LoadApplications().Forget();
    }

    public async UniTaskVoid LoadApplications()
    {
        int version = ++applicationRequestVersion;
        var club = ClubContext.SelectedClub ?? ClubListData;

        if (club == null || string.IsNullOrWhiteSpace(club.ClubId))
        {
            SetMemberApplicationNotification(false, null);
            return;
        }

        string clubId = club.ClubId;
        if (MemberNotificationClubId != clubId)
            SetMemberApplicationNotification(false, clubId);

        // Table Managers have no Members screen to act on applications.
        ClubRole role = ClubContext.ParseRole(club.Role);
        bool canReviewApplications = role == ClubRole.Creator ||
                                     (role == ClubRole.Manager && !club.IsTableManager);
        if (!canReviewApplications)
        {
            SetMemberApplicationNotification(false, clubId);
            return;
        }

        try
        {
            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            List<ClubApplicationData> applications =
                await AuthManager.Instance.GetClubApplicationsAsync(clubId);

            if (this == null || !isActiveAndEnabled ||
                version != applicationRequestVersion ||
                (ClubContext.SelectedClub?.ClubId ?? ClubListData?.ClubId) != clubId)
                return;

            if (applications == null)
                throw new InvalidOperationException("Club applications response was empty.");

            SetMemberApplicationNotification(applications.Count > 0, clubId);
        }
        catch (Exception e)
        {
            if (this != null && version == applicationRequestVersion)
                Debug.LogWarning("[Club Applications] Load failed: " + e.Message);
        }
    }

    private void SetMemberApplicationNotification(bool hasPending, string clubId)
    {
        HasPendingMemberApplications = hasPending;
        MemberNotificationClubId = clubId;

        if (MemberNotificationDot != null)
            MemberNotificationDot.SetActive(hasPending);

        if (ClubViewController.Instance != null)
            ClubViewController.Instance.SetMemberRequestNotification(hasPending, clubId);
    }

    // Buy-in, top-up and withdraw all move the club balance; the header follows.
    private void OnClubChipsChanged()
    {
        if (!string.IsNullOrEmpty(ClubID))
            DisplayChips(ClubWallet.Chips);
    }

    // Cashier actions (add to pool, send out, claim back) move the pool.
    private void OnPoolChipsChanged() => DisplayPool(ClubContext.PoolChips);

    // Background refresh: another member creating + linking a real table (or
    // seats filling / a table going live) only shows up here on a re-fetch.
    private async UniTaskVoid PollTables()
    {
        while (_polling)
        {
            await UniTask.Delay(PollIntervalMs, cancellationToken: destroyCancellationToken);

            if (!_polling || ClubListData == null)
                continue;

            await RefreshTablesSilent();
        }
    }

    // Re-fetch without touching the variant filter / toggles, and only rebuild
    // the rows when something actually changed (avoids scroll + click resets).
    private async UniTask RefreshTablesSilent()
    {
        try
        {
            string clubId = ClubListData.ClubId;

            List<ClubTableData> tables =
                await AuthManager.Instance.GetClubTablesAsync(clubId);

            if (tables == null || ClubListData == null || ClubListData.ClubId != clubId) return;

            CacheTables(clubId, tables);

            string signature = BuildTablesSignature(tables);
            if (signature == _tablesSignature) return;

            _tablesSignature = signature;
            allTables = tables;

            ApplyVariantFilter();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Debug.LogWarning($"[ShowClubTableScreenScript] Table poll failed: {e.Message}");
        }
    }

    // Only the fields the row UI + join flow care about.
    private static string BuildTablesSignature(List<ClubTableData> tables)
    {
        var sb = new System.Text.StringBuilder();

        foreach (ClubTableData t in tables)
        {
            sb.Append(t.Id).Append('|')
              .Append(t.TableId).Append('|')
              .Append(t.PlayerCount).Append('|')
              .Append(t.Live ? 1 : 0).Append('|')
              .Append(t.Status).Append(';');
        }

        return sb.ToString();
    }

    // Our own action changed the tables (e.g. Admin ▸ Disband Empty Tables) → reload.
    private void OnClubTablesChanged()
    {
        LoadTables().Forget();
    }
    private void HandleTableUpdated(ClubTableUpdatedPayload payload)
    {
        if (payload == null)
            return;

        if (ClubListData == null)
            return;

        Debug.Log("Club table updated, refreshing tables");

        LoadTables().Forget();
    }
    private void Club_CreateTable_ButtonOnTap()
    {
        ClubCreateTable_Screen.SetActive(true);
    }

    // Creator/Manager fund their own seat from the Cashier, so the My Chips row only
    // points them there. Members ask the club instead.
    private void MyChips_ButtonOnTap()
    {
        if (ClubContext.CanManageChips)
        {
            if (InformationPrefabScript.Instance != null)
                InformationPrefabScript.Instance.ShowMessage(Loc.Get("send_chips_at_cashier"));
        }
        else if (RequestChipsModal != null)
        {
            RequestChipsModal.Show();
        }
    }

    // Pool header updates itself through OnPoolChipsChanged; nothing to refresh here.
    private void PoolAddChips_ButtonOnTap()
    {
        if (ClubContext.CanManageChips && ExchangeChipsModal != null)
            ExchangeChipsModal.Show();
    }

    private const float DimmedAlpha = 0.4f;

    /// Pool row only for those who can fund it; the My Chips '+' dimmed for them. The
    /// bar stays tappable for the toast — hence CanvasGroup alpha on the dim targets,
    /// not interactable = false on the button.
    private void ApplyChipsRoleVisibility()
    {
        bool canFund = ClubContext.CanManageChips;

        if (ClubPool_Row != null)
        {
            ClubPool_Row.SetActive(canFund);
        }
        else
        {
            if (ClubPool_Count != null) ClubPool_Count.gameObject.SetActive(canFund);
            if (PoolAddChips_Button != null) PoolAddChips_Button.gameObject.SetActive(canFund);
        }

        if (MyChipsDim_Targets == null) return;
        foreach (var target in MyChipsDim_Targets)
        {
            if (target == null) continue;
            if (!target.TryGetComponent(out CanvasGroup group))
                group = target.AddComponent<CanvasGroup>();
            group.alpha = canFund ? DimmedAlpha : 1f;
        }
    }

    // Cached club detail changed (e.g. Admin ▸ Club Badge & Name) → refresh the header.
    private void OnClubDetailChanged(ClubDetailData detail)
    {
        if (detail != null)
        {
            UpdateNameAndBadge(detail.Name, detail.Badge, detail.Description);

            // Photo (or badge) from the latest detail — follows edits in the club
            // Club Profile, which reports the saved club through SetClubDetail.
            ClubLogo.Show(ClubBadge_Image, ExternalPhotoImage, GetBadgeSprite(detail.Badge), detail.LogoUrl);
            if (ClubListData != null) ClubListData.LogoUrl = detail.LogoUrl;
        }

        // The club detail is the one pool figure every member can read — the chips
        // summary endpoint behind ClubContext.PoolChips is a cashier screen.
        DisplayPool(detail?.ChipPool ?? ClubContext.PoolChips);
    }

    /// Live-refresh the home header after Admin ▸ Club Badge & Name edits it.
    public void UpdateNameAndBadge(string name, string badge, string discription)
    {
        if (!string.IsNullOrEmpty(name))
        {
            if (ClubName != null) ClubName.text = name;
            if (ClubListData != null) ClubListData.Name = name;
        }

        if (!string.IsNullOrEmpty(badge))
        {
            Sprite sprite = GetBadgeSprite(badge);
            if (sprite != null && ClubBadge_Image != null) ClubBadge_Image.sprite = sprite;
            if (ClubListData != null) ClubListData.Badge = badge;
        }
        SetDescription(discription);
        if (ClubListData != null) ClubListData.Description = discription;
    }

    private void SetDescription(string description)
    {
        if (DescriptionText == null) return;

        // Too long for the header → TMP's Ellipsis overflow ends it in "…" (the full
        // notice is in the Notice popup).
        DescriptionText.text = string.IsNullOrEmpty(description)
            ? Loc.Get("welcome_club_poker")
            : description;
    }

    public void ShowData(ClubListData clubListData)
    {
        ClubListData = clubListData;

        ClubName.text = clubListData.Name;
        ClubCode.text = "ID: " + clubListData.ClubCode;
        ClubID = clubListData.ClubId;
        LoadApplications().Forget();

        // Straight from the carousel data, so the scene's placeholder isn't on screen
        // until the club detail fetch lands and swaps it (read as a flicker).
        SetDescription(clubListData.Description);

        // ClubContext already set by ClubContext.SelectClub before this runs.
        bool isCreator = ClubContext.ParseRole(clubListData.Role) == ClubRole.Creator;
        bool isCreatorOrManager = ClubContext.ParseRole(clubListData.Role) == ClubRole.Creator || ClubContext.ParseRole(clubListData.Role) == ClubRole.Manager;
        Club_CreateTable_Button.gameObject.SetActive(isCreatorOrManager);

        // Leaderboard: Creator and full Managers only. Members and Table Managers
        // (member-level apart from tables) don't get it. Set both ways on every
        // club open — a once-only check kept the last club's state.
        ClubRole openedRole = ClubContext.ParseRole(clubListData.Role);
        bool showLeaderboard = openedRole == ClubRole.Creator ||
                               (openedRole == ClubRole.Manager && !clubListData.IsTableManager) ||
                               openedRole == ClubRole.Agent;
        if (LeaderboardButton != null)
            LeaderboardButton.gameObject.SetActive(showLeaderboard);
        ApplyChipsRoleVisibility();
        // if (TablesBg != null) TablesBg.SetActive(!isCreator);
        ClubCreateTableScreenScript.ClubId = ClubListData.ClubId;

        // Custom photo if the club has one, else its badge.
        ClubLogo.Show(ClubBadge_Image, ExternalPhotoImage, GetBadgeSprite(clubListData.Badge), clubListData.LogoUrl);

        // Last known balance first, or the scene's saved text shows until the fetch
        // lands and swaps it (CP-348).
        if (ClubWallet.ClubId == ClubID)
            DisplayChips(ClubWallet.Chips);

        // The club id only exists from here on, and the balance shown is club-scoped.
        FetchAndDisplayChipsAsync().Forget();

        // Pool from whatever is already cached; ClubViewController's detail fetch
        // fills it in through OnClubDetailChanged a moment later.
        DisplayPool(ClubContext.ClubDetail?.ChipPool ?? ClubContext.PoolChips);

        LoadTables().Forget();

        // Which row holds our seat (active-chips badge) — rows update when it lands.
        ActiveSeatTracker.RefreshAsync().Forget();
    }

    private void ParseVariantJson()
    {
        if (ClubTableVariantJson == null)
        {
            Debug.LogError("ClubTableVariantJson missing");
            return;
        }

        clubTableVariantResponse =
            JsonConvert.DeserializeObject<ClubTableVariantResponse>(
                ClubTableVariantJson.text
            );
    }

    private void GenerateVariantFilters()
    {
        ClearVariantFilters();

        CreateVariantFilter("all", Loc.Get("all"), false);

        if (clubTableVariantResponse == null ||
            clubTableVariantResponse.ClubTableVariants == null)
            return;

        foreach (ClubTableVariantData variant in
                 clubTableVariantResponse.ClubTableVariants)
        {
            CreateVariantFilter(
                variant.VariantKey,
                variant.VariantName,
                variant.IsLocked
            );
        }

        SelectDefaultAllVariant();
    }

    private void CreateVariantFilter(string key, string displayName, bool islocked)
    {
        GameObject obj = Instantiate(
            FilterTableByVariantPrefab,
            Variant_Content
        );

        FilterTableByVariantPrefabScrtipt prefab =
            obj.GetComponent<FilterTableByVariantPrefabScrtipt>();

        prefab.SetData(
            key,
            displayName,
            islocked,
            OnVariantFilterSelected
        );

        variantItems.Add(prefab);
    }

    private void ClearVariantFilters()
    {
        variantItems.Clear();

        for (int i = Variant_Content.childCount - 1; i >= 0; i--)
        {
            Destroy(Variant_Content.GetChild(i).gameObject);
        }
    }

    private void SelectDefaultAllVariant()
    {
        if (variantItems.Count == 0)
            return;

        OnVariantFilterSelected("all", variantItems[0]);
    }

    private void OnVariantFilterSelected(
        string variantKey,
        FilterTableByVariantPrefabScrtipt selectedItem)
    {
        selectedVariantKey = variantKey;
        selectedVariantItem = selectedItem;

        foreach (FilterTableByVariantPrefabScrtipt item in variantItems)
        {
            item.SetSelected(item == selectedItem);
        }

        ApplyVariantFilter();
    }

    public async UniTaskVoid LoadTables()
    {
        selectedVariantKey = "all";
        SelectDefaultAllVariant();

        if (ClubListData == null)
        {
            ClearTables();
            return;
        }

        string clubId = ClubListData.ClubId;

        // Coming back from a table reloads this scene. Draw what we last knew straight
        // away, so the list isn't empty until the fetch lands (CP-348).
        bool showingCached = _cachedTablesClubId == clubId && _cachedTables != null;
        string shownJson = null;

        if (showingCached)
        {
            allTables = _cachedTables;
            _tablesSignature = BuildTablesSignature(allTables);
            shownJson = JsonConvert.SerializeObject(allTables);
            ApplyVariantFilter();
        }
        else
        {
            allTables = null;
            _tablesSignature = null;
            ClearTables();
        }

        // Started when the club was tapped, so it's usually done (or close) by now.
        List<ClubTableData> tables = ClubTablesPrefetch.TryTake(clubId, out var prefetched)
            ? await prefetched
            : await AuthManager.Instance.GetClubTablesAsync(clubId);

        // Drop the result if the screen is gone or another club was opened meanwhile.
        if (this == null || ClubListData == null || ClubListData.ClubId != clubId)
            return;

        // Null = the fetch failed: whatever is on screen beats an empty list.
        if (tables != null)
        {
            CacheTables(clubId, tables);

            // Rebuild only for a real change. Compares every field rather than the poll's
            // signature, because an edit like Extend Table has to redraw too.
            if (!showingCached || JsonConvert.SerializeObject(tables) != shownJson)
            {
                allTables = tables;
                _tablesSignature = BuildTablesSignature(tables);

                ApplyVariantFilter();
            }
        }

        Debug.Log($"[ClubOpen] tables {(tables != null ? tables.Count.ToString() : "fetch failed")} " +
                  $"shown {ClubContext.SinceOpenRequested} after tap (cached first: {showingCached})");

        // Arrived from a scrolling message's Go.
        string joinTableId = ClubContext.JoinTableOnEntry;
        ClubContext.JoinTableOnEntry = null;
        JoinTableById(joinTableId);
    }

    private static void CacheTables(string clubId, List<ClubTableData> tables)
    {
        _cachedTablesClubId = clubId;
        _cachedTables = tables;
    }

    private void ApplyVariantFilter()
    {
        ClearTables();

        if (allTables == null)
            return;

        foreach (ClubTableData table in allTables)
        {
            // Variant Filter
            if (selectedVariantKey != "all" &&
                table.Variant.ToLower() != selectedVariantKey.ToLower())
            {
                continue;
            }

            // Running Filter
            if (Running_Toggle.isOn && !table.Live)
                continue;

            // Open Seat Filter
            if (OpenSeat_Toggle.isOn && table.PlayerCount >= table.MaxSeats)
                continue;

            GameObject obj = Instantiate(ClubTable_Prefab, Table_Content);

            ClubTablePrefabScript prefab = obj.GetComponent<ClubTablePrefabScript>();
            prefab.Setup(
                table,
                OnDeleteTableClicked,
                OnExtendTableClicked,
                OnJoinTableClicked
            );
        }
    }


    // Entry point for the scrolling-message strip's Go button — jumps straight into
    // the table the admin attached to the message.
    public void JoinTableById(string tableId)
    {
        if (string.IsNullOrEmpty(tableId) || allTables == null)
            return;

        ClubTableData table = allTables.Find(t => t.Id == tableId);
        Debug.Log($"[ShowClubTableScreenScript] Joining table by ID, tableId={tableId}, found={table != null}");
        if (table != null)
            OnJoinTableClicked(table);
    }

    /// <summary>
    /// Tapping a club table takes the player to GameTable, where ClubBuyInPanel opens
    /// and confirming it is what seats them and starts the game.
    ///
    /// Nothing is created here. A club table row is a template; the engine table
    /// behind it is created on buy-in confirm (ClubSeatFlow.EnsureTableAsync), so
    /// opening a table and backing out leaves no empty table behind.
    ///
    /// One entry for everybody, whatever the row points at. There is no watch &amp;
    /// wait and no spectate on the way in: the buy-in popup IS the way into a club
    /// table and it lives in GameTable, so a spectator would have nothing to buy
    /// into. A full or otherwise unjoinable table is refused by the server on
    /// confirm, and the popup stays open showing that error.
    ///
    /// Nothing is checked here either — the row's playerCount is stale between
    /// polls, so a client-side gate would refuse joinable tables and admit full
    /// ones anyway. The join call is the check.
    /// </summary>
    private void OnJoinTableClicked(ClubTableData table)
    {
        Debug.Log($"[ShowClubTableScreenScript] Join table tapped, tableId={table?.TableId}");
        if (table == null) return;

        // The server says we already sit here (seat taken on another device, or
        // this device forgot it): rejoin it on arrival instead of offering a buy-in.
        if (ActiveSeatTracker.IsSeatedAt(table) && !string.IsNullOrEmpty(table.TableId))
            ClubPoker.Game.HeldClubSeat.Remember(table.TableId);

        try
        {
            // Club origin: the in-game menu unlocks the club-only options and Back
            // returns to this screen. Table id may still be null — EnsureTableAsync
            // re-enters with the real one once it exists.
            TableContext.EnterFromClub(table, table.TableId);

            // No bots on club tables — real members only. Stop any bots left over
            // from a lobby/quick-join session before seating.
            if (UnityBotRunner.Instance != null)
                UnityBotRunner.Instance.StopBots();

            ClubSeatFlow.Begin(table);

            // No spectate and no socket join on the way in — a player heading for a
            // seat has no reason to register as an observer, and TakeSeatAsync would
            // only tear that connection down again to re-handshake as seated. The
            // table screen opens on the buy-in popup; joining happens on confirm.
            //
            // Drop any previous table's state first or the table renders with the
            // last game's seats.
            if (GameStateManager.Instance != null)
                GameStateManager.Instance.Clear();

            if (GameSceneManager.Instance != null)
                GameSceneManager.Instance.LoadScene(SCENE_GAME_TABLE);
            else
                Debug.LogError("[ShowClubTableScreenScript] GameSceneManager.Instance is null");
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[ShowClubTableScreenScript] Join failed: {e.Message}");
        }
    }

    private async void OnExtendTableClicked(ClubTableData table)
    {
        if (table == null)
            return;

        try
        {
            ExtendTableResponse response =
                await AuthManager.Instance.ExtendTableAsync(
                    ClubListData.ClubId,
                    table.Id
                );

            if (response != null)
            {
                Debug.Log(
                    Loc.Get("table_extended", ("minutes", response.AddedMinutes))
                );
            }

            LoadTables().Forget();
        }
        catch (System.Exception e)
        {
            Debug.LogError("Table extend failed: " + e.Message);
        }
    }

    private async void OnDeleteTableClicked(ClubTableData table)
    {
        if (table == null)
            return;

        try
        {
            await AuthManager.Instance.DeleteClubTableAsync(
                ClubListData.ClubId,
                table.Id
            );

            allTables.RemoveAll(t => t.Id == table.Id);

            LoadTables().Forget();
        }
        catch
        {
            Debug.LogError("Table delete failed");
        }
    }

    private void ClearTables()
    {
        HashSet<GameObject> ignoreObjects = new HashSet<GameObject>
    {
        CreateTableButton,
        PrivateTableButton
    };

        for (int i = Table_Content.childCount - 1; i >= 0; i--)
        {
            GameObject obj = Table_Content.GetChild(i).gameObject;

            if (ignoreObjects.Contains(obj))
                continue;

            Destroy(obj);
        }
    }

    private Sprite GetBadgeSprite(string badgeKey)
    {
        if (ClubBadgeSO == null || ClubBadgeSO.ClubBadges == null)
            return null;

        foreach (ClubBadgeData badge in ClubBadgeSO.ClubBadges)
        {
            if (badge.BadgeName.ToLower() == badgeKey.ToLower())
                return badge.BadgeImage;
        }

        return null;
    }

    private void BackButtonOnTap()
    {
        // In the club scene the same button also leaves for the main menu. Stay
        // visible: that fade holds a picture of this screen while the menu loads.
        if (ClubViewController.Instance != null)
            return;

        gameObject.SetActive(false);
    }


    #region Chips

    /// <summary>
    /// Header balance. Inside a club that's the member's club chips — the only
    /// chips these tables can be played with — so it comes from the member record,
    /// not the global wallet.
    /// </summary>
    public async UniTaskVoid FetchAndDisplayChipsAsync()
    {
        // Every new fetch invalidates older in-flight requests.
        int requestVersion = ++chipsFetchVersion;
        string requestedClubId = ClubID;

        try
        {
            if (!string.IsNullOrEmpty(requestedClubId))
            {
                await ClubWallet.RefreshAsync(requestedClubId)
                    .AttachExternalCancellation(destroyCancellationToken);

                // Ignore stale responses if the player switched clubs/screens while
                // this request was in flight. Never clear the existing displayed value.
                if (this == null ||
                    requestVersion != chipsFetchVersion ||
                    !string.Equals(ClubID, requestedClubId, StringComparison.Ordinal))
                    return;

                DisplayChips(ClubWallet.Chips);
                return;
            }

            var data = await AuthManager.Instance.GetChipsAsync()
                .AttachExternalCancellation(destroyCancellationToken);

            // Only display a global-wallet response if no newer fetch/club selection
            // has happened since this request began.
            if (this == null ||
                requestVersion != chipsFetchVersion ||
                !string.IsNullOrEmpty(ClubID))
                return;

            if (data != null)
                DisplayChips(data.AvailableChips);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Debug.LogWarning($"[ShowClubTableScreenScript] Chips fetch failed: {e.Message}");
        }
    }

    private void DisplayChips(long chips)
    {
        if (Chips_Count != null)
            Chips_Count.text = FormatChipCount(chips);
    }

    /// <summary>Club chip pool — the balance the whole club draws from, distinct
    /// from this member's own club chips shown next to it.</summary>
    private void DisplayPool(long pool)
    {
        if (ClubPool_Count != null)
            ClubPool_Count.text = FormatChipCount(pool);
    }
    // Exact up to 1 lakh — the header fits "100000" — and abbreviated only past
    // that, so everyday balances read exactly (1250, not 1.3K).
    private const long ABBREVIATE_ABOVE = 100_000;

    private static string FormatChipCount(long chips)
    {
        if (chips <= ABBREVIATE_ABOVE) return chips.ToString();

        // 999,950+ would round to "1000K" — show it as "1M" instead.
        if (chips >= 999_950) return $"{chips / 1_000_000f:0.#}M";
        return $"{chips / 1_000f:0.#}K";
    }
    #endregion

}