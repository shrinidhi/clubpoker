using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.UI;
using DG.Tweening;
using Cysharp.Threading.Tasks;
using ClubPoker.Core;
using ClubPoker.Networking.Models;

/// <summary>
/// Scene-root controller for ClubScene. Opens the tapped club (passed via
/// ClubContext) as the home screen and owns the bottom-bar buttons.
/// </summary>
public class ClubViewController : MonoBehaviour
{
    public static ClubViewController Instance { get; private set; }

    [Header("Sub-screen Scripts")]
    public ShowClubTableScreenScript ShowClubTableScreenScript;

    [Header("Scrolling Message")]

    [Header("Navigation")]
    public Button BackButton;
    public Button MemberSettingsButton;      // gear next to Back — non-creators only

    [Header("Bottom Button Screens")]
    public GameObject ClubCashierPanel;
    public GameObject MemberManagementScreen;
    public GameObject MessagesScreen;
    public GameObject DataScreen;
    public GameObject ClubAdminPanel;

    [Header("Member Screens")]
    public GameObject MemberSettingsPanel;   // Career / Trade Record / Quit — non-creators

    [Header("Bottom Buttons")]
    [SerializeField] Button MessagesButton;
    [SerializeField] Button MembersButton;
    [SerializeField] Button CashierButton;
    [SerializeField] Button DataButton;
    [SerializeField] Button AdminButton;

    [Header("Club Profile")]
    [Tooltip("Club Profile panel — icon, name and notice.")]
    [FormerlySerializedAs("ClubInfoEditPanel")]
    [SerializeField] ClubProfilePanelScript ClubProfilePanel;
    [Tooltip("Header elements that open Club Profile — club icon, name, ID. Creator: " +
             "the editable Club Profile; everyone else: read-only Club Info.")]
    [FormerlySerializedAs("OpenClubInfoButtons")]
    [SerializeField] Button[] OpenClubProfileButtons;
    [Tooltip("Header notice area — creator: opens just the Notice edit popup; " +
             "everyone else: Club Info. Don't also list it above.")]
    [SerializeField] Button[] OpenNoticeButtons;
    [Tooltip("Read-only Club Profile (icon, name, ID, notice, posters) — what members " +
             "and Table Managers get from the header taps above.")]
    [SerializeField] ClubProfileInfoMembersPanel ClubProfileInfoMembersPanel;

    [Header("Chip request red dots")]
    [Tooltip("Red dot on the Cashier button — pending chip requests to handle.")]
    [SerializeField] GameObject CashierNotificationDot;
    [Tooltip("Optional: red dot on the bar's menu (open) button. The bar starts " +
             "collapsed, so without this the Cashier dot isn't seen until it's opened.")]
    [SerializeField] GameObject BarMenuNotificationDot;

    [Header("Bottom Bar Slide")]
    [SerializeField] RectTransform bottomBar;     // panel (horizontal layout) holding the buttons
    [SerializeField] Button openBarButton;        // menu icon (bottom-right)
    [SerializeField] Button closeBarButton;       // X icon — same spot as menu, outside the bar
    [SerializeField] float barShownX = 0f;        // anchored X when open (full visible)
    [SerializeField] float barHiddenX = 600f;     // anchored X when closed (parked at menu button)
    [SerializeField] float barSlideDuration = 0.3f;

    private const string SCENE_MAIN_MENU = "Scene_MainMenu";

    // Club currently shown on the home screen — set by OpenClubTable.
    private ClubListData _currentClub;
    private Tween _barTween;
    private bool _barOpen;
    private bool _hasPendingChipRequests;
    private bool _hasPendingMemberRequests;

    public Button UnionButton;
    public GameObject UnionScreen;
    public GameObject UnionDetailScreen;
    private void Awake()
    {
        Instance = this;

        if (BackButton != null)
            BackButton.onClick.AddListener(BackToMainMenu);

        if (MemberSettingsButton != null)
            MemberSettingsButton.onClick.AddListener(OpenMemberSettings);

        if (OpenClubProfileButtons != null)
            foreach (Button b in OpenClubProfileButtons)
                if (b != null) b.onClick.AddListener(OpenClubProfile);

        if (OpenNoticeButtons != null)
            foreach (Button b in OpenNoticeButtons)
                if (b != null) b.onClick.AddListener(OpenNotice);

        UnionButton.onClick.AddListener(UnionButtonOnTap);

        InitBottomBar();
    }

    private void Start()
    {
        // Entry from MainMenu: ShowClubPanelScript stored the tapped club in
        // ClubContext before loading this scene. Open it as the home screen.
        if (ClubContext.SelectedClub != null)
        {
            Debug.Log($"[ClubOpen] scene started {ClubContext.SinceOpenRequested} after tap");
            OpenClubTable(ClubContext.SelectedClub);
        }
    }

    private void OnEnable()
    {
        MessagesButton.onClick.AddListener(MessagesButtonOnTap);
        MembersButton.onClick.AddListener(MembersButtonOnTap);
        CashierButton.onClick.AddListener(CashierButtonOnTap);
        DataButton.onClick.AddListener(DataButtonOnTap);
        AdminButton.onClick.AddListener(AdminButtonOnTap);

        if (openBarButton != null) openBarButton.onClick.AddListener(OpenBottomBar);
        if (closeBarButton != null) closeBarButton.onClick.AddListener(CloseBottomBar);

        ClubSocketHandler.OnKicked += OnClubKicked;
        ClubSocketHandler.OnRoleChanged += OnClubRoleChanged;

        ClubContext.OnPendingCountChanged += ShowChipRequestDots;
        CashierPanelScript.OnClosed += RefreshChipRequests;

        ClubRole role =
           ClubContext.ParseRole(ClubContext.SelectedClub.Role);

        bool canCreate =
            role == ClubRole.Creator ||
            (role == ClubRole.Manager && !ClubContext.Is_TableManager);

       // UnionButton.gameObject.SetActive(canCreate);

        if (ShowClubTableScreenScript != null)
            SetMemberRequestNotification(
                ShowClubTableScreenScript.HasPendingMemberApplications,
                ShowClubTableScreenScript.MemberNotificationClubId);

        ShowChipRequestDots(ClubContext.PendingCount);
    }

    private void OnDisable()
    {
        MessagesButton.onClick.RemoveListener(MessagesButtonOnTap);
        MembersButton.onClick.RemoveListener(MembersButtonOnTap);
        CashierButton.onClick.RemoveListener(CashierButtonOnTap);
        DataButton.onClick.RemoveListener(DataButtonOnTap);
        AdminButton.onClick.RemoveListener(AdminButtonOnTap);

        if (openBarButton != null) openBarButton.onClick.RemoveListener(OpenBottomBar);
        if (closeBarButton != null) closeBarButton.onClick.RemoveListener(CloseBottomBar);

        ClubSocketHandler.OnKicked -= OnClubKicked;
        ClubSocketHandler.OnRoleChanged -= OnClubRoleChanged;

        ClubContext.OnPendingCountChanged -= ShowChipRequestDots;
        CashierPanelScript.OnClosed -= RefreshChipRequests;
    }

    void UnionButtonOnTap()
    {
        if (ClubContext.ClubDetail.ActiveUnionCode == null)
        {
            UnionScreen.SetActive(true);
        }
        else
        {
            UnionDetailScreen.SetActive(true);
        }


    }
    private async void OnClubRoleChanged(ClubRoleChangedPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.ClubId))
            return;

        string currentClubId = null;

        if (_currentClub != null)
            currentClubId = _currentClub.ClubId;
        else if (ClubContext.SelectedClub != null)
            currentClubId = ClubContext.SelectedClub.ClubId;


        if (!string.IsNullOrEmpty(currentClubId) &&
            string.Equals(
                payload.ClubId,
                currentClubId,
                System.StringComparison.OrdinalIgnoreCase))
        {
            await UniTask.Delay(System.TimeSpan.FromSeconds(1));

            BackToMainMenu();
        }
    }

    private async void OnClubKicked(ClubKickedPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.ClubId))
            return;

        string currentClubId = null;

        if (_currentClub != null)
            currentClubId = _currentClub.ClubId;
        else if (ClubContext.SelectedClub != null)
            currentClubId = ClubContext.SelectedClub.ClubId;

        Debug.Log(
            $"[ClubViewController] Kicked => ClubId={payload.ClubId}, " +
            $"CurrentClubId={currentClubId}"
        );

        if (!string.IsNullOrEmpty(currentClubId) &&
            string.Equals(
                payload.ClubId,
                currentClubId,
                System.StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[ClubViewController] Kicked from current club. MainMenu in 3 seconds...");

            await UniTask.Delay(System.TimeSpan.FromSeconds(1));

            BackToMainMenu();
        }
    }


    // Go button on the strip — jump straight into the attached table.
    public void JoinTable(string tableId)
    {
        Debug.Log($"[ClubViewController] ScrollMessage Go tapped, tableId={tableId}");
        if (string.IsNullOrEmpty(tableId) || ShowClubTableScreenScript == null)
            return;

        ShowClubTableScreenScript.JoinTableById(tableId);
    }

    private void OnDestroy()
    {
        _barTween?.Kill();

        if (Instance == this)
            Instance = null;
    }

    // ── Public API ────────────────────────────────────────────────────────

    /// <summary>Show a club on the home screen and gate creator-only options.</summary>
    public void OpenClubTable(ClubListData club)
    {
        _currentClub = club;
        _hasPendingMemberRequests = false;

        if (ShowClubTableScreenScript != null &&
            ShowClubTableScreenScript.MemberNotificationClubId == club.ClubId)
            _hasPendingMemberRequests =
                ShowClubTableScreenScript.HasPendingMemberApplications;

        RefreshBarMenuNotificationDot();

        if (ShowClubTableScreenScript != null)
            ShowClubTableScreenScript.ShowData(club);

        // Creator gets the whole bottom bar, Manager a bar with Cashier only; the gear
        // next to Back is the non-creator counterpart to the Admin panel. A Table
        // Manager has no bar at all, so they get the member gear (Career / Trade
        // Record / Quit) like any member.
        ClubRole role = ClubContext.ParseRole(club.Role);
        bool isCreator = role == ClubRole.Creator || role == ClubRole.Manager || role == ClubRole.Agent;
        bool isTableManager = role == ClubRole.Manager && club.IsTableManager;
        SetBottomBarForRole(role, club);

        if (MemberSettingsButton != null)
            MemberSettingsButton.gameObject.SetActive(!isCreator || isTableManager);

        LoadClubDetail(club.ClubId).Forget();

        // A count left over from the previous club must not light this one's dot.
        ClubContext.PendingCount = 0;
        ShowChipRequestDots(0);
        RefreshChipRequests();

        // Header taps only edit for the creator — checked in OpenClubProfile, not by
        // disabling the buttons, whose disabled tint would grey out the club icon.
        bool canEdit = role == ClubRole.Creator;

        // Just created → open Club Profile once so the new club can be set up.
        if (ClubContext.OpenProfileOnEntry)
        {
            ClubContext.OpenProfileOnEntry = false;
            if (canEdit) OpenClubProfile();
        }

        // Arrived from a chip request banner tap → straight to the requests.
        if (ClubContext.OpenCashierOnEntry)
        {
            ClubContext.OpenCashierOnEntry = false;
            if (ClubContext.CanManageChips) OpenCashierRequests();
        }
    }

    // ── Club Profile ──────────────────────────────────────────────────────

    // Table Managers only run tables — they get the read-only Club Info like members.
    private bool IsCreator =>
     _currentClub != null &&
     (ClubContext.ParseRole(_currentClub.Role) == ClubRole.Creator ||
      (ClubContext.ParseRole(_currentClub.Role) == ClubRole.Manager && !_currentClub.IsTableManager));
    // Header icon / name / ID → creator: editable Club Profile; everyone else: the
    // read-only Club Info (with posters).
    private void OpenClubProfile()
    {
        if (_currentClub == null)
            return;

        if (IsCreator)
        {
            if (ClubProfilePanel != null) ClubProfilePanel.Open();
        }
        else
        {
            OpenClubInfo();
        }
    }

    // Header notice → creator: just the Notice edit popup; everyone else: Club Info,
    // which shows the full notice (the header may cut it short with "…").
    private void OpenNotice()
    {
        if (_currentClub == null)
            return;

        if (IsCreator)
        {
            if (ClubProfilePanel != null) ClubProfilePanel.OpenNoticeOnly(canEdit: true);
        }
        else
        {
            OpenClubInfo();
        }
    }

    private void OpenClubInfo()
    {
        if (ClubProfileInfoMembersPanel != null) ClubProfileInfoMembersPanel.Open();
    }

    // ── Chip request red dot ──────────────────────────────────────────────
    // Checked on club entry and whenever the Cashier closes (requests may have
    // been approved/rejected in there). New requests arrive live through
    // chips:request_received, which bumps ClubContext.PendingCount directly.

    /// <summary>Pull the pending count (/chips/summary). Only Cashier staff can
    /// handle requests, so nobody else is asked — or shown a dot.</summary>
    private void RefreshChipRequests()
    {
        if (_currentClub == null || ClubManager.Instance == null)
            return;

        if (!ClubContext.CanManageChips)
            return;

        FetchChipRequestsAsync(_currentClub.ClubId).Forget();
    }

    private async UniTaskVoid FetchChipRequestsAsync(string clubId)
    {
        try
        {
            // Writes ClubContext.PendingCount → OnPendingCountChanged → dots.
            await ClubManager.Instance.GetChipsSummaryAsync(clubId);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[ClubViewController] chip request count fetch failed: {e.Message}");
        }
    }

    private void ShowChipRequestDots(int pendingCount)
    {
        _hasPendingChipRequests = pendingCount > 0;

        if (CashierNotificationDot != null)
            CashierNotificationDot.SetActive(_hasPendingChipRequests);

        RefreshBarMenuNotificationDot();
    }

    public void SetMemberRequestNotification(bool hasPending, string clubId)
    {
        string activeClubId = _currentClub != null
            ? _currentClub.ClubId
            : ClubContext.SelectedClub?.ClubId;

        if (string.IsNullOrWhiteSpace(clubId) ||
            !string.Equals(activeClubId, clubId, System.StringComparison.OrdinalIgnoreCase))
            return;

        _hasPendingMemberRequests = hasPending;
        RefreshBarMenuNotificationDot();
    }

    private void RefreshBarMenuNotificationDot()
    {
        if (BarMenuNotificationDot != null)
            BarMenuNotificationDot.SetActive(
                _hasPendingChipRequests || _hasPendingMemberRequests);
    }

    // ClubListData is thin (no createdAt / feeAllocPercent / scrollMessage). Fetch the
    // full club detail once on entry and cache it — every admin screen reads it from
    // ClubContext instead of re-hitting the endpoint.
    private async UniTaskVoid LoadClubDetail(string clubId)
    {
        if (ClubManager.Instance == null || string.IsNullOrEmpty(clubId))
            return;

        try
        {
            var detail = await ClubManager.Instance.GetClubDetailAsync(clubId);
            ClubContext.SetClubDetail(detail?.Club);
            // Note: scrollMessage is cached here for the Admin popup's prefill only —
            // the strip itself only plays on a live club:scroll_message push, not on entry.
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[ClubViewController] club detail fetch failed: {e.Message}");
        }
    }

    public void BackToMainMenu() => GameSceneManager.Instance.LoadSceneWithFade(SCENE_MAIN_MENU);

    // ── Bottom bar slide ──────────────────────────────────────────────────

    private void InitBottomBar()
    {
        if (bottomBar == null)
            return;

        // Start closed: panel parked at the menu button and disabled, menu icon shown.
        bottomBar.anchoredPosition = new Vector2(barHiddenX, bottomBar.anchoredPosition.y);
        bottomBar.gameObject.SetActive(false);
        _barOpen = false;
        ShowMenuIcon(open: false);
    }

    /// <summary>
    /// Creator: every bottom-bar button. Manager: Cashier only (see
    /// ClubContext.CanManageChips). Everyone else: no bar, hamburger hidden.
    /// </summary>
    private void SetBottomBarForRole(ClubRole role, ClubListData club)
    {
        InitBottomBar();              // collapse + show hamburger
        bool hasmember = role == ClubRole.Creator || role == ClubRole.Manager || role == ClubRole.Agent;
        bool isCreator = role == ClubRole.Creator || role == ClubRole.Manager || role == ClubRole.Agent;


        if (club.IsTableManager && role == ClubRole.Manager)
        {
            hasmember = false;
        }
        // Buttons sit in a horizontal layout, so hidden ones collapse out of the bar.
        MessagesButton.gameObject.SetActive(isCreator);
        MembersButton.gameObject.SetActive(isCreator);
        CashierButton.gameObject.SetActive(isCreator);
        DataButton.gameObject.SetActive(isCreator);
        AdminButton.gameObject.SetActive(isCreator);

        if (!hasmember)
        {
            if (openBarButton != null) openBarButton.gameObject.SetActive(false);
            if (closeBarButton != null) closeBarButton.gameObject.SetActive(false);
            return;
        }

        // Reopening a club restores the bar as it was left — snapped, no slide.
        if (PlayerPrefs.GetInt(BarOpenPrefKey(club.ClubId), 0) == 1)
            SetBottomBarOpenImmediate();
    }

    private static string BarOpenPrefKey(string clubId) => $"club_bar_open_{clubId}";

    private void SetBottomBarOpenImmediate()
    {
        if (bottomBar == null)
            return;

        _barTween?.Kill();
        _barOpen = true;
        bottomBar.anchoredPosition = new Vector2(barShownX, bottomBar.anchoredPosition.y);
        bottomBar.gameObject.SetActive(true);
        ShowMenuIcon(open: true);
    }

    public void OpenBottomBar() => ExpandBottomBar(true);
    public void CloseBottomBar() => ExpandBottomBar(false);
    public void ToggleBottomBar() => ExpandBottomBar(!_barOpen);

    private void ExpandBottomBar(bool open)
    {
        if (bottomBar == null || _barOpen == open)
            return;

        _barOpen = open;

        if (_currentClub != null)
        {
            PlayerPrefs.SetInt(BarOpenPrefKey(_currentClub.ClubId), open ? 1 : 0);
            PlayerPrefs.Save();
        }

        _barTween?.Kill();

        Sequence seq = DOTween.Sequence();

        if (open)
        {
            // Enable the panel, then slide it out from the menu button.
            bottomBar.gameObject.SetActive(true);
            seq.Join(bottomBar
                .DOAnchorPosX(barShownX, barSlideDuration)
                .SetEase(Ease.OutCubic));
        }
        else
        {
            // Slide back toward the menu button, then disable the panel.
            seq.Join(bottomBar
                .DOAnchorPosX(barHiddenX, barSlideDuration)
                .SetEase(Ease.InCubic));
            seq.OnComplete(() => bottomBar.gameObject.SetActive(false));
        }

        // Menu icon when closed, X when open (separate buttons, same spot) —
        // the outgoing icon rolls away while the incoming one rolls in.
        Button outgoing = open ? openBarButton : closeBarButton;
        Button incoming = open ? closeBarButton : openBarButton;
        float rollDir = open ? 1f : -1f;

        if (outgoing != null)
        {
            Transform t = outgoing.transform;
            outgoing.interactable = false;
            seq.Join(t.DOLocalRotate(new Vector3(0f, 0f, -180f * rollDir), barSlideDuration)
                .SetEase(Ease.InCubic));
            seq.Join(t.DOScale(0f, barSlideDuration).SetEase(Ease.InBack));
            seq.OnKill(() => ResetIcon(outgoing, false));
        }

        if (incoming != null)
        {
            Transform t = incoming.transform;
            incoming.gameObject.SetActive(true);
            incoming.interactable = true;
            t.localEulerAngles = new Vector3(0f, 0f, 180f * rollDir);
            t.localScale = Vector3.zero;
            seq.Join(t.DOLocalRotate(Vector3.zero, barSlideDuration).SetEase(Ease.OutCubic));
            seq.Join(t.DOScale(1f, barSlideDuration).SetEase(Ease.OutBack));
        }

        _barTween = seq;
    }

    // Menu (open) and X (close) share the same spot — swap which one shows.
    private void ShowMenuIcon(bool open)
    {
        ResetIcon(openBarButton, !open);
        ResetIcon(closeBarButton, open);
    }

    // Snap an icon back to its rest pose (no roll) and show/hide it.
    private static void ResetIcon(Button icon, bool show)
    {
        if (icon == null)
            return;

        icon.transform.DOKill();
        icon.transform.localEulerAngles = Vector3.zero;
        icon.transform.localScale = Vector3.one;
        icon.interactable = true;
        icon.gameObject.SetActive(show);
    }

    // ── Bottom bar ────────────────────────────────────────────────────────

    void MessagesButtonOnTap()
    {
        if (MessagesScreen != null)
            MessagesScreen.SetActive(true);
    }

    void MembersButtonOnTap()
    {
        if (MemberManagementScreen != null)
            MemberManagementScreen.SetActive(true);
    }

    void CashierButtonOnTap() => OpenCashier();

    /// <summary>Club currently shown on the home screen, null before one opens.</summary>
    public string CurrentClubId => _currentClub?.ClubId;

    /// <summary>Open the Cashier on its chip-requests tab — the chip request
    /// banner's target when this club is already open.</summary>
    public void OpenCashierRequests()
    {
        // Like the reference game: the notification replaces whatever was open
        // (Members, Applications…) rather than stacking on it, so closing the
        // Cashier lands on the club home.
        CloseOpenScreensExceptCashier();
        OpenCashier(2);
    }

    /// <summary>
    /// Every club screen and popup is a sibling under the popup SafeArea, all
    /// inactive until opened — so whatever is active there is an open screen.
    /// </summary>
    private void CloseOpenScreensExceptCashier()
    {
        if (ClubCashierPanel == null || ClubCashierPanel.transform.parent == null)
            return;

        foreach (Transform screen in ClubCashierPanel.transform.parent)
        {
            if (screen.gameObject != ClubCashierPanel && screen.gameObject.activeSelf)
                screen.gameObject.SetActive(false);
        }
    }

    private void OpenCashier(int tab = -1)
    {
        if (_currentClub == null || ClubCashierPanel == null)
            return;

        // The Cashier is the first child of the popup SafeArea, so it drew under
        // whatever screen was already open (Members, Applications…): the chip
        // request banner "did nothing" and the Cashier only showed after Back.
        // Bring it to the front. The modals it opens (AddChips, RequestChips,
        // AlertPopup) move themselves above it when shown.
        ClubCashierPanel.transform.SetAsLastSibling();

        // Already open (on another tab) — switch tabs rather than re-init, which
        // would start a second request poll.
        if (ClubCashierPanel.activeInHierarchy && tab >= 0)
        {
            var open = ClubCashierPanel.GetComponent<CashierPanelScript>();
            if (open != null) open.ShowChipsRequestTab();
            return;
        }

        ClubContext.Set(
            _currentClub.ClubId,
            _currentClub.Name,
            ClubContext.ParseRole(_currentClub.Role),
            0, 0, 0, _currentClub.IsTableManager);

        ClubCashierPanel.SetActive(true);
        var cashier = ClubCashierPanel.GetComponent<CashierPanelScript>();
        if (cashier != null)
            cashier.Init(tab);
    }

    void DataButtonOnTap()
    {
        if (DataScreen != null)
            DataScreen.SetActive(true);
    }

    // Gear next to Back — the member's counterpart to the creator's Admin panel.
    void OpenMemberSettings()
    {
        if (MemberSettingsPanel == null)
            return;

        MemberSettingsPanel.transform.SetAsLastSibling();
        MemberSettingsPanel.SetActive(true);
    }

    void AdminButtonOnTap()
    {
        if (_currentClub == null || ClubAdminPanel == null)
            return;

        ClubContext.Set(
            _currentClub.ClubId,
            _currentClub.Name,
            ClubContext.ParseRole(_currentClub.Role),
            0, 0, 0, _currentClub.IsTableManager);

        ClubAdminPanel.SetActive(true);
        var admin = ClubAdminPanel.GetComponent<AdminPanelScript>();
        if (admin != null)
            admin.Init();
    }
}
