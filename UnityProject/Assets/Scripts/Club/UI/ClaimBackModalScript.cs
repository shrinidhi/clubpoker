using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Cysharp.Threading.Tasks;
using ClubPoker.Core;

public class ClaimBackModalScript : MonoBehaviour
{
    [Header("Header")]
    public Button Close_Button;
    public TextMeshProUGUI MaxClaimBack_Text;

    [Header("Input")]
    public TMP_InputField Amount_InputField;
    public TextMeshProUGUI MemberCount_Text;   // shows "x2"

    [Header("Selected Members")]
    public Transform SelectedMemberList_Content;
    public GameObject SelectedMemberRowPrefab;

    [Header("Footer")]
    public TextMeshProUGUI Total_Text;
    public TextMeshProUGUI Status_Text;
    public Toggle ClaimBackAll_Toggle;
    public Button Confirm_Button;

    [Header("Parent")]
    public TradeViewScript TradeView;

    private List<ClubMember> _selectedMembers = new List<ClubMember>();
    private long _amount = 0;
    private long _maxTotal = 0;

    private void Start()
    {
        Close_Button.onClick.AddListener(OnCloseTap);
        Confirm_Button.onClick.AddListener(OnConfirmTap);
        Amount_InputField.onValueChanged.AddListener(OnAmountChanged);
        ClaimBackAll_Toggle.onValueChanged.AddListener(OnClaimBackAllChanged);
    }

    private void OnEnable()  => ClubSocketHandler.OnMemberLeft += OnMemberLeft;
    private void OnDisable() => ClubSocketHandler.OnMemberLeft -= OnMemberLeft;

    // A member in this popup quit the club: take them out so the confirm can't
    // target them. Nobody left → close; the Trade list behind has already updated.
    private void OnMemberLeft(ClubMemberLeftPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(payload.UserId) ||
            !string.Equals(payload.ClubId, ClubContext.ClubId,
                           System.StringComparison.OrdinalIgnoreCase))
            return;

        int removed = _selectedMembers.RemoveAll(m =>
            string.Equals(m.Id, payload.UserId, System.StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
            return;

        if (_selectedMembers.Count == 0)
        {
            gameObject.SetActive(false);
            if (InformationPrefabScript.Instance != null)
                InformationPrefabScript.Instance.ShowMessage(Loc.Get("trade.member_left"));
            return;
        }

        // Their chips went back to the pool, so they no longer count toward the max.
        _maxTotal = 0;
        foreach (var m in _selectedMembers) _maxTotal += m.Chips;
        MaxClaimBack_Text.text = $"{Loc.Get("max_claim_back")} <color=#FFB800>{_maxTotal:N0}</color>";

        MemberCount_Text.text = "x" + _selectedMembers.Count;
        RefreshTotal();
        PopulateMemberList();
        ShowStatus(Loc.Get("trade.member_left"));
    }

    public void Show(List<ClubMember> members)
    {
        // Own copy: the Trade list edits its selection independently.
        _selectedMembers = new List<ClubMember>(members);
        _amount = 0;
        Amount_InputField.text = "";
        Amount_InputField.interactable = true;
        ClaimBackAll_Toggle.isOn = false;
        if (Status_Text != null) Status_Text.gameObject.SetActive(false);

        // max = sum of all selected members' chips
        _maxTotal = 0;
        foreach (var m in _selectedMembers) _maxTotal += m.Chips;

        MemberCount_Text.text = "x" + _selectedMembers.Count;
        MaxClaimBack_Text.text = $"{Loc.Get("max_claim_back")} <color=#FFB800>{_maxTotal:N0}</color>";

        RefreshTotal();
        PopulateMemberList();
        gameObject.SetActive(true);
    }

    private void PopulateMemberList()
    {
        for (int i = SelectedMemberList_Content.childCount - 1; i >= 0; i--)
            Destroy(SelectedMemberList_Content.GetChild(i).gameObject);

        foreach (var member in _selectedMembers)
        {
            var obj = Instantiate(SelectedMemberRowPrefab, SelectedMemberList_Content);
            var row = obj.GetComponent<TradeMemberRowScript>();
            if (row != null) { row.Setup(member, null); row.SetSelected(true); }
        }
    }

    private void OnAmountChanged(string val)
    {
        long.TryParse(val, out _amount);
        if (Status_Text != null) Status_Text.gameObject.SetActive(false);
        RefreshTotal();
    }

    private void OnClaimBackAllChanged(bool isOn)
    {
        Amount_InputField.interactable = !isOn;
        if (isOn) Amount_InputField.text = "";
        if (Status_Text != null) Status_Text.gameObject.SetActive(false);
        RefreshTotal();
    }

    private void RefreshTotal()
    {
        if (ClaimBackAll_Toggle.isOn)
        {
            Total_Text.text = $"{Loc.Get("total_2")} <color=#FFB800>{_maxTotal:N0}</color>";
        }
        else
        {
            long total = _amount * _selectedMembers.Count;
            Total_Text.text = $"{Loc.Get("total_2")} <color=#FFB800>{total:N0}</color>";
        }
    }

    private void OnConfirmTap()
    {
        bool claimAll = ClaimBackAll_Toggle.isOn;
        if (claimAll && _maxTotal <= 0)
        {
            ShowStatus(Loc.Get("claimback.nothing"));
            return;
        }
        if (!claimAll)
        {
            if (_amount <= 0)
            {
                ShowStatus(Loc.Get("claimback.enter_amount"));
                return;
            }
        }

        Confirm_Button.interactable = false;
        ClaimBack(claimAll).Forget();
    }

    private async UniTaskVoid ClaimBack(bool claimAll)
    {
        try
        {
            var memberIds = new List<string>();
            foreach (var m in _selectedMembers) memberIds.Add(m.Id);

            var res = await ClubManager.Instance.ClaimChipsAsync(
                ClubContext.ClubId, memberIds, _amount, claimAll);

            await ClubManager.Instance.GetChipsSummaryAsync(ClubContext.ClubId);

            if (res?.Results != null)
            {
                var failedList = res.Results.FindAll(r => !r.Success);
                int succeeded  = res.Results.Count - failedList.Count;

                if (succeeded > 0 || failedList.Count == 0)
                {
                    gameObject.SetActive(false);
                    if (TradeView != null)
                    {
                        TradeView.RefreshStatsBar();
                        TradeView.ReloadAfterTrade();
                    }
                }

                if (failedList.Count > 0)
                {
                    string reason = !string.IsNullOrEmpty(failedList[0].Error)
                        ? failedList[0].Error
                        : Loc.Get("insufficient_chips");
                    ShowStatus(Loc.Get("members_failed", ("count", failedList.Count), ("reason", reason)));
                }
            }
            else
            {
                gameObject.SetActive(false);
                if (TradeView != null)
                {
                    TradeView.RefreshStatsBar();
                    TradeView.ReloadAfterTrade();
                }
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[ClaimBackModalScript] error: {e.Message}");
        }
        finally
        {
            Confirm_Button.interactable = true;
        }
    }

    private void ShowStatus(string message)
    {
        if (Status_Text == null) return;
        Status_Text.text = message;
        Status_Text.gameObject.SetActive(true);
        FadeOutStatus().Forget();
    }

    private async UniTaskVoid FadeOutStatus()
    {
        await UniTask.Delay(2500);
        if (Status_Text != null) Status_Text.gameObject.SetActive(false);
    }

    private void OnCloseTap()
    {
        gameObject.SetActive(false);
    }
}
