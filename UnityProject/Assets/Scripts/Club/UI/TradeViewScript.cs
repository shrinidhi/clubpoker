using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Cysharp.Threading.Tasks;
using ClubPoker.Core;

public class TradeViewScript : MonoBehaviour
{
    [Header("Stats Bar")]
    public TextMeshProUGUI AvailableChips_Text;
    public TextMeshProUGUI AgentsCredit_Text;
    public TextMeshProUGUI MembersChips_Text;

    [Header("Search & Filters")]
    public TMP_InputField Search_InputField;
    public Toggle GroupByRole_Toggle;
    public TMP_Dropdown SortBy_Dropdown;  // 0=Chips, 1=Time Joined

    [Header("Member List")]
    public Transform MemberList_Content;
    public GameObject MemberRowPrefab;

    [Header("Bottom Buttons")]
    public Button SendOut_Button;
    public Button ClaimBack_Button;
    public Button SendTicket_Button;

    [Header("Modals")]
    public SendOutModalScript SendOutModal;
    public ClaimBackModalScript ClaimBackModal;
    public AddChipsModalScript ExchangeChipsModal;

    [Header("Stats Bar Buttons")]
    public Button AvailableChips_Button;

    [Header("Custom Filter UI")]
    public TextMeshProUGUI CurrentFilterName;
    public Button FilterButton;
    public Button FilterPanel;
    public GameObject FilterPrefab;
    public Transform FilterContent;

    private readonly string[] sortKeys =
{
    "chips",
    "joinedAt"
};

    private readonly string[] sortLabels =
    {
    "Chips",
    "Time Joined"
};

    private readonly bool[] sortDescending = new bool[2];
    private readonly bool[] sortHasBeenClicked = new bool[2];

    private readonly List<FilterDropDownPrefab> filterItems =
        new List<FilterDropDownPrefab>();

    private int selectedSortIndex = 0;
    private List<TradeMemberRowScript> _rows = new List<TradeMemberRowScript>();
    private List<ClubMember> _selectedMembers = new List<ClubMember>();

    // /api/clubs/{id}/members ignores the search param today: the request went out
    // on every keystroke and came back as the full list, so typing did nothing.
    // Until it lands, search filters the fetched page locally.
    //
    // Flip this to true the day the backend honours it — nothing else changes.
    // Worth doing, because GetMembersAsync fetches limit=100 with no paging, so a
    // local search can't see member 101 no matter what is typed.
    // static readonly, not const: a const folds at compile time and every branch
    // behind it turns into an unreachable-code warning.
    private static readonly bool ServerSideSearch = false;

    // The last page fetched from the server, unfiltered. Only used as the source
    // for the local filter; with ServerSideSearch on, the server already filtered.
    private List<ClubMember> _allMembers = new List<ClubMember>();

    private void Start()
    {
        SetupFilterOptions();

        if (FilterButton != null)
        {
            FilterButton.onClick.RemoveListener(ToggleFilterPanel);
            FilterButton.onClick.AddListener(ToggleFilterPanel);
        }

        if (FilterPanel != null)
        {
            FilterPanel.onClick.RemoveListener(CloseFilterPanel);
            FilterPanel.onClick.AddListener(CloseFilterPanel);
            FilterPanel.gameObject.SetActive(false);
        }

        // Default: Chips Descending
        selectedSortIndex = 0;
        sortDescending[0] = true;
        sortHasBeenClicked[0] = true;

        Search_InputField.onValueChanged.RemoveListener(OnSearchChanged);
        Search_InputField.onValueChanged.AddListener(OnSearchChanged);

        GroupByRole_Toggle.onValueChanged.RemoveAllListeners();
        GroupByRole_Toggle.onValueChanged.AddListener(
            _ => RenderMembers(Search_InputField.text)
        );

        if (AvailableChips_Button != null)
        {
            AvailableChips_Button.onClick.AddListener(
                () => ExchangeChipsModal.Show(
                    _ => OnPoolChipsAdded().Forget()
                )
            );
        }

        SendOut_Button.onClick.AddListener(OnSendOutTap);
        ClaimBack_Button.onClick.AddListener(OnClaimBackTap);
        SendTicket_Button.onClick.AddListener(OnSendTicketTap);

        SetBottomButtonsInteractable(false);

        UpdateFilterUI();
    }
    private void SetupFilterOptions()
    {
        if (FilterContent == null || FilterPrefab == null)
        {
            Debug.LogError(
                "[TradeView] Assign FilterContent and FilterPrefab."
            );
            return;
        }

        for (int i = FilterContent.childCount - 1; i >= 0; i--)
        {
            Destroy(FilterContent.GetChild(i).gameObject);
        }

        filterItems.Clear();

        for (int i = 0; i < sortKeys.Length; i++)
        {
            GameObject obj = Instantiate(
                FilterPrefab,
                FilterContent
            );

            FilterDropDownPrefab filter =
                obj.GetComponent<FilterDropDownPrefab>();

            if (filter == null)
            {
                Debug.LogError(
                    "[TradeView] FilterPrefab is missing FilterDropDownPrefab."
                );

                Destroy(obj);
                continue;
            }

            filter.Setup(sortLabels[i], i, this);

            filterItems.Add(filter);

            obj.SetActive(true);
        }
    }

    private void ToggleFilterPanel()
    {
        if (FilterPanel == null)
            return;

        bool show = !FilterPanel.gameObject.activeSelf;

        FilterPanel.gameObject.SetActive(show);

        if (show)
            UpdateFilterUI();
    }

    private void CloseFilterPanel()
    {
        if (FilterPanel != null)
            FilterPanel.gameObject.SetActive(false);
    }

    public void SelectSortOption(int index)
    {
        if (index < 0 || index >= sortKeys.Length)
            return;

        // Same option clicked: reverse sorting.
        if (selectedSortIndex == index)
        {
            sortDescending[index] = !sortDescending[index];
            sortHasBeenClicked[index] = true;
        }
        else
        {
            selectedSortIndex = index;

            // First time selection defaults to descending.
            if (!sortHasBeenClicked[index])
            {
                sortDescending[index] = true;
                sortHasBeenClicked[index] = true;
            }
        }

        selectedSortIndex = index;

        UpdateFilterUI();

        // Fetch according to selected sort.
        ReloadMembers();
    }

    public bool IsSortSelected(int index)
    {
        return selectedSortIndex == index;
    }

    public bool IsSortDescending(int index)
    {
        return index >= 0 &&
               index < sortDescending.Length &&
               sortDescending[index];
    }

    private void UpdateFilterUI()
    {
        if (CurrentFilterName != null)
        {
            CurrentFilterName.text = sortLabels[selectedSortIndex];
        }

        for (int i = 0; i < filterItems.Count; i++)
        {
            if (filterItems[i] != null)
                filterItems[i].RefreshUI();
        }
    }


    // Agent features are hidden for now, so the stats bar drops its "Agents Chips"
    // block. Flip to true when Agents ship.
    private const bool ShowAgentsChips = false;

    public void RefreshStatsBar()
    {
        AvailableChips_Text.text = ClubContext.PoolChips.ToString("N0");
        AgentsCredit_Text.text   = ClubContext.AgentsCredit.ToString("N0");
        MembersChips_Text.text   = ClubContext.MembersChips.ToString("N0");

        // AgentsChipsText → AgChipsInfo → AgentChipsInfo (title + value) inside
        // the stats bar's horizontal layout, which closes the gap. Done here, not
        // in the prefab, so prefab edits elsewhere can't bring it back by accident.
        Transform agentsBlock = AgentsCredit_Text.transform.parent != null
            ? AgentsCredit_Text.transform.parent.parent
            : null;
        if (agentsBlock != null && agentsBlock.name == "AgentChipsInfo")
            agentsBlock.gameObject.SetActive(ShowAgentsChips);
    }

    // Pool / members totals can change while this is open (a member quits and
    // their chips return to the pool).
    private void OnEnable()
    {
        ClubContext.OnPoolChipsChanged += RefreshStatsBar;
        ClubSocketHandler.OnMemberLeft += OnMemberLeft;
    }

    private void OnDisable()
    {
        ClubContext.OnPoolChipsChanged -= RefreshStatsBar;
        ClubSocketHandler.OnMemberLeft -= OnMemberLeft;
    }

    // A member quit while the list is open: take their row out, and drop them from
    // the selection so Send Out / Claim Back can't target someone no longer here.
    private void OnMemberLeft(ClubMemberLeftPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.UserId) ||
            !string.Equals(payload.ClubId, ClubContext.ClubId,
                           System.StringComparison.OrdinalIgnoreCase))
            return;

        bool Left(ClubMember m) =>
            string.Equals(m.Id, payload.UserId, System.StringComparison.OrdinalIgnoreCase);

        if (_allMembers.RemoveAll(Left) == 0)
            return;

        _selectedMembers.RemoveAll(Left);

        _memberTotal = Mathf.Max(0, _memberTotal - 1);
        ShowMemberCount();

        RenderMembers(ServerSideSearch ? null : Search_InputField.text);
        SetBottomButtonsInteractable(_selectedMembers.Count > 0);
    }

    private int _memberTotal;

    private void ShowMemberCount()
    {
        var placeholder = Search_InputField.placeholder.GetComponent<TextMeshProUGUI>();
        if (placeholder != null) placeholder.text = Loc.Get("search_member_count", ("count", _memberTotal));
    }

    public void Init()
    {
        RefreshStatsBar();
        _selectedMembers.Clear();
        Search_InputField.text = "";
        SetBottomButtonsInteractable(false);
        // Through ReloadMembers so the fetch honours whatever the sort dropdown
        // still shows from the last visit.
        ReloadMembers();
    }

    private async UniTaskVoid LoadMembers(string sortBy)
    {
        ClearList();

        try
        {
            string search = ServerSideSearch ? Search_InputField.text : null;

            // Grouping is done locally in RenderMembers, so groupByRole isn't sent.
            var res = await ClubManager.Instance.GetMembersAsync(
                ClubContext.ClubId, search, sortBy: sortBy);

            if (res?.Members == null) return;

            _allMembers = new List<ClubMember>(res.Members);

            // API default order is descending.
            // Reverse the result for ascending order.
            if (!sortDescending[selectedSortIndex])
            {
                _allMembers.Reverse();
            }

            _memberTotal = res.Total;
            ShowMemberCount();

            // Server-filtered results are rendered whole — filtering them again
            // locally would drop rows the server matched on a field we don't check.
            RenderMembers(ServerSideSearch ? null : Search_InputField.text);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[TradeViewScript] LoadMembers error: {e.Message}");
        }
    }

    // Rebuilds the rows from the cached page, keeping only members matching the
    // search box. Server order is preserved so the sort dropdown still rules —
    // with Group by role on, it still rules inside each role block, since
    // OrderBy is a stable sort.
    private void RenderMembers(string search)
    {
        ClearRows();

        string term = search?.Trim();

        IEnumerable<ClubMember> members = _allMembers;
        if (GroupByRole_Toggle.isOn)
            members = members.OrderBy(m => GetRoleOrder(m.Role));

        foreach (var member in members)
        {
            if (!MatchesSearch(member, term)) continue;

            var obj = Instantiate(MemberRowPrefab, MemberList_Content);
            var row = obj.GetComponent<TradeMemberRowScript>();
            row.Setup(member, OnMemberSelectionChanged);

            // Setup clears the toggle, so a member picked before the search was
            // typed came back unchecked while still counting toward the batch.
            row.SetSelected(_selectedMembers.Exists(m => m.Id == member.Id));

            _rows.Add(row);
        }
    }

    // Anything visible on the row (nickname, club alias, player code) plus the
    // username, which players may still know each other by.
    private static bool MatchesSearch(ClubMember member, string term)
    {
        if (string.IsNullOrEmpty(term)) return true;

        return Contains(member.Nickname, term)
            || Contains(member.Alias, term)
            || Contains(member.PlayerCode, term)
            || Contains(member.Username, term);
    }

    private static bool Contains(string value, string term) =>
        !string.IsNullOrEmpty(value) &&
        value.IndexOf(term, System.StringComparison.OrdinalIgnoreCase) >= 0;

    // Club hierarchy top-down; same order as the Members panel.
    private static int GetRoleOrder(string role)
    {
        string normalized = string.IsNullOrEmpty(role)
            ? "MEMBER"
            : role.Trim().Replace(" ", "_").Replace("-", "_").ToUpperInvariant();

        switch (normalized)
        {
            case "CREATOR":       return 0;
            case "MANAGER":       return 1;
            case "TABLE_MANAGER": return 2;
            case "SUPER_AGENT":   return 3;
            case "AGENT":         return 4;
            case "MEMBER":        return 5;
            default:              return 6;
        }
    }

    private void OnMemberSelectionChanged(string memberId, bool isSelected)
    {
        if (isSelected)
        {
            var row = _rows.Find(r => r.MemberId == memberId);
            if (row != null && !_selectedMembers.Exists(m => m.Id == memberId))
                _selectedMembers.Add(row.Member);
        }
        else
        {
            _selectedMembers.RemoveAll(m => m.Id == memberId);
        }

        SetBottomButtonsInteractable(_selectedMembers.Count > 0);
    }

    private void OnSendOutTap()
    {
        if (_selectedMembers.Count == 0) return;
        SendOutModal.Show(_selectedMembers);
    }

    private void OnClaimBackTap()
    {
        if (_selectedMembers.Count == 0) return;
        ClaimBackModal.Show(_selectedMembers);
    }

    private void OnSendTicketTap()
    {
        // switch CashierPanel to Chips Request tab
        var cashier = GetComponentInParent<CashierPanelScript>(true);
        if (cashier != null) cashier.ShowChipsRequestTab();
    }

    private System.Threading.CancellationTokenSource _searchCts;

    private void OnSearchChanged(string search)
    {
        // Local filter over the cached page — no request, so no debounce.
        if (!ServerSideSearch)
        {
            RenderMembers(search);
            return;
        }

        // Server-side: debounce, or every keystroke is its own request.
        _searchCts?.Cancel();
        _searchCts = new System.Threading.CancellationTokenSource();
        DebounceSearch(_searchCts.Token).Forget();
    }

    private async UniTaskVoid DebounceSearch(System.Threading.CancellationToken token)
    {
        try
        {
            await UniTask.Delay(400, cancellationToken: token);
            ReloadMembers();
        }
        catch (System.OperationCanceledException) { }
    }

    // Sort is the server's call, so it refetches. Indexes match SortBy_Dropdown.
    private static readonly string[] SortKeys = { "chips", "joinedAt" };

    private void ReloadMembers()
    {
        int index = Mathf.Clamp(
            selectedSortIndex,
            0,
            sortKeys.Length - 1
        );

        LoadMembers(sortKeys[index]).Forget();
    }

    private void SetBottomButtonsInteractable(bool state)
    {
        SendOut_Button.interactable    = state && ClubContext.CanManageChips;
        ClaimBack_Button.interactable  = state && ClubContext.CanManageChips;
        SendTicket_Button.interactable = true;
    }

    // Exchange popup already moved ClubContext.PoolChips and toasted; sync the rest.
    private async UniTaskVoid OnPoolChipsAdded()
    {
        try
        {
            await ClubManager.Instance.GetChipsSummaryAsync(ClubContext.ClubId);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[TradeViewScript] summary refresh error: {e.Message}");
        }
        RefreshStatsBar();
        ReloadAfterTrade();
    }

    public void ReloadAfterTrade()
    {
        ReloadMembers();

        // Sending chips to (or claiming back from) yourself moves your own club balance,
        // which the club home header shows. ClubWallet.Set raises OnChanged, so the
        // header follows without re-entering the screen.
        ClubPoker.Auth.ClubWallet.RefreshAsync(ClubContext.ClubId).Forget();
    }

    // Fresh data from the server: rows and selection both go.
    private void ClearList()
    {
        ClearRows();
        _selectedMembers.Clear();
        SetBottomButtonsInteractable(false);
    }

    // Re-render of the same data (search, grouping): keep the selection so
    // RenderMembers can tick the rows back on.
    private void ClearRows()
    {
        _rows.Clear();
        for (int i = MemberList_Content.childCount - 1; i >= 0; i--)
            Destroy(MemberList_Content.GetChild(i).gameObject);
    }
}
