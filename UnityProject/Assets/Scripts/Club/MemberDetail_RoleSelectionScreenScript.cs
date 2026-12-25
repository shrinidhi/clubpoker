using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using ClubPoker.Auth;
using ClubPoker.Networking.Models;
using Cysharp.Threading.Tasks;
using ClubPoker.Core;

public class MemberDetail_RoleSelectionScreenScript : MonoBehaviour
{
    public TextMeshProUGUI RoleType;
    public string Role;
    public Text PlayerName;
    public Text PlayerID;
    public Text NickName;
    public Text LastLogin;
    public Text WinningCount;
    public Text HandsCount;
    public Text BB_100_Count;
    public Text Fee_Count;
    public Text Remark;

    public Button Manager_Button;
    public Button Agent_Button;
    public Button SuperAgent_Button;
    public Button Member_Button;

    public Sprite SelectButtonSprite;
    public Sprite UnSelectButtonSprite;

    public Button CloseButton;

    public string ClubId;
    public string userId;

    public GameObject RoleTypeGrid;
    public GameObject CreatorPanel;
    public GameObject ButtonPanel;

    public MemberPanelScript MemberPanelScript;
    public AgentPanelScript AgentPanelScript;

    public Button TracePlayer_Button;
    public Button AuthorizationRestriction_Button;
    public Button SuspendAccess_Button;
    public Button AgentCredit_Button;
    public Button DownlineManagement_Button;
    public Button AgentData_Button;
    public Button NoSpeech_Button;
    public Button RestrictAccess_Button;
    public Button SendGift_Button;
    public Button DeleteMember_Button;

    public GameObject DeleteMemberConfirmationScreen;
    public Button DeleteMemberCancel_Button;
    public Button DeleteMemberConfirm_Button;
    public TextMeshProUGUI DeleteMember_Msg;

    public GameObject ChangeRoleConfirmationScreen;
    public Button ChangeRoleCancel_Button;
    public Button ChangeConfirmation_Button;
    public TextMeshProUGUI ChangeRole_Msg;

    private string pendingRole;

    public MemberManagmentScreenScript MemberManagmentScreenScript;
    public ChangeRoleManagerScript ChangeRoleManagerPopup;

    private bool currentIsTableManager;

    public Text ManagerTypeText;
    public MemeberRestrictAccessScript MemeberRestrictAccessScript;

    void Start()
    {
        Manager_Button.onClick.AddListener(() =>
        {
            ChangeRoleManagerPopup.Show(
                Role == "MANAGER" && !currentIsTableManager,
                currentIsTableManager,
                async (isManager, isTableManager) =>
                {
                    await ChangeRole("MANAGER");

                    bool tableManagerUpdated =
                        await AuthManager.Instance.UpdateTableManagerAsync(
                            ClubId,
                            userId,
                            isTableManager
                        );

                    if (!tableManagerUpdated)
                        return;

                    currentIsTableManager = isTableManager;
                    UpdateManagerTypeText();
                    SetActionButtons(Role);

                    if (MemberPanelScript != null)
                        MemberPanelScript.LoadMembers().Forget();
                });
        });

        Agent_Button.onClick.AddListener(() =>
        {
            if (Role == "AGENT")
                return;
            OpenChangeRoleConfirmation("AGENT");
        });

        SuperAgent_Button.onClick.AddListener(() =>
        {
            if (Role == "SUPER_AGENT")
                return;
            OpenChangeRoleConfirmation("SUPER_AGENT");
        });

        Member_Button.onClick.AddListener(() =>
        {
            if (Role == "MEMBER")
                return;
            OpenChangeRoleConfirmation("MEMBER");
        });

        if (CloseButton != null)
            CloseButton.onClick.AddListener(() => gameObject.SetActive(false));

        if (DeleteMember_Button != null)
            DeleteMember_Button.onClick.AddListener(DeleteMemberButtonOnTap);

        DeleteMemberCancel_Button.onClick.AddListener(DeleteMemberCancel_ButtonOnTap);
        DeleteMemberConfirm_Button.onClick.AddListener(DeleteMemberConfirm_ButtonOnTap);

        ChangeRoleCancel_Button.onClick.AddListener(ChangeRoleCancel_ButtonOnTap);
        ChangeConfirmation_Button.onClick.AddListener(ChangeConfirmation_ButtonOnTap);

        RestrictAccess_Button.onClick.AddListener(RestrictAccess_ButtonOnTap);
    }


    private void OnDisable() => ClubSocketHandler.OnMemberLeft -= HandleMemberLeft;

    // The member on show quit the club — nothing left to manage, so close.
    private void HandleMemberLeft(ClubMemberLeftPayload payload)
    {
        if (payload == null || string.IsNullOrEmpty(userId) ||
            !string.Equals(payload.ClubId, ClubId, System.StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(payload.UserId, userId, System.StringComparison.OrdinalIgnoreCase))
            return;

        if (ChangeRoleConfirmationScreen != null)
            ChangeRoleConfirmationScreen.SetActive(false);

        gameObject.SetActive(false);

        if (InformationPrefabScript.Instance != null)
            InformationPrefabScript.Instance.ShowMessage(Loc.Get("club.member_left"));
    }

    private void OnEnable()
    {
        ClubSocketHandler.OnMemberLeft -= HandleMemberLeft;
        ClubSocketHandler.OnMemberLeft += HandleMemberLeft;

        ClubRole clubrole = ClubContext.ParseRole(ClubContext.SelectedClub.Role);
        if (clubrole == ClubRole.Agent)
        {
            CreatorPanel.SetActive(false);
            ButtonPanel.SetActive(false);
            RoleTypeGrid.SetActive(false);
        }
        else
        {
            CreatorPanel.SetActive(true);
            ButtonPanel.SetActive(true);
            RoleTypeGrid.SetActive(true);
        }

        if (clubrole == ClubRole.Manager)
        {
            Manager_Button.interactable = false;
        }
        else
        {
            Manager_Button.interactable = true;
        }

        SetButtonActive(Agent_Button, ClubContext.AgentRoleEnabled);
        SetButtonActive(SuperAgent_Button, ClubContext.AgentRoleEnabled);
    }


    void RestrictAccess_ButtonOnTap()
    {
        MemeberRestrictAccessScript.Open(ClubId, userId);
    }

    private void OpenChangeRoleConfirmation(string role)
    {
        pendingRole = role;

        if (ChangeRole_Msg != null)
            ChangeRole_Msg.text = Loc.Get("confirm_change_role", ("role", RoleName(role)));

        if (ChangeRoleConfirmationScreen != null)
            ChangeRoleConfirmationScreen.SetActive(true);
    }

    private void ChangeRoleCancel_ButtonOnTap()
    {
        pendingRole = "";
        ChangeRoleConfirmationScreen.SetActive(false);
    }

    private async void ChangeConfirmation_ButtonOnTap()
    {
        if (string.IsNullOrEmpty(pendingRole))
            return;

        ChangeConfirmation_Button.interactable = false;

        await ChangeRole(pendingRole);

        ChangeConfirmation_Button.interactable = true;

        pendingRole = "";
        ChangeRoleConfirmationScreen.SetActive(false);
    }
    string id;
    public async void ShowMember(string clubId, string memberUserId)
    {
        ClubId = clubId;
        userId = memberUserId;

        ClubMemberData member =
            await AuthManager.Instance.GetMemberDetailAsync(
                clubId,
                memberUserId);

        if (member == null)
            return;

        RoleType.text = member.Role;
        Role = member.Role;

        currentIsTableManager = member.IsTableManager;

        PlayerName.text = member.Username;
        PlayerID.text = "ID : " + member.PlayerCode;
        NickName.text = $"{Loc.Get("nickname")} : {member.Nickname}";
        id = member.UserId;
        Remark.text = string.IsNullOrEmpty(member.Remark)
            ? Loc.Get("no_remark")
            : member.Remark;

        LastLogin.text = member.LastLoginAt;
        WinningCount.text = member.TotalWinnings.ToString();
        HandsCount.text = member.HandsPlayed.ToString();
        BB_100_Count.text = member.BB100.ToString();
        Fee_Count.text = member.TotalFee.ToString();
        if (AuthManager.Instance.Session.Id == member.UserId)
        {
            CreatorPanel.SetActive(false);
            ButtonPanel.SetActive(false);
            RoleTypeGrid.SetActive(false);
        }
        else
        {
            CreatorPanel.SetActive(true);
            ButtonPanel.SetActive(true);
            RoleTypeGrid.SetActive(true);
        }
        UpdateManagerTypeText();
        UpdateRoleButtons(member.Role);

        if (MemberPanelScript != null)
            MemberPanelScript.LoadMembers().Forget();
    }

    private async UniTask ChangeRole(string role)
    {
        bool success =
            await AuthManager.Instance.UpdateMemberRoleAsync(
                ClubId,
                userId,
                role);

        if (!success)
            return;

        Role = role;
        RoleType.text = role;

        UpdateRoleButtons(role);
        UpdateManagerTypeText();

        if (MemberPanelScript != null)
            MemberPanelScript.LoadMembers().Forget();

        if (MemberManagmentScreenScript != null)
            MemberManagmentScreenScript.Member_ButtonOnTap();

        Debug.Log("Role Updated : " + role);
    }

    private void UpdateManagerTypeText()
    {
        if (ManagerTypeText == null)
            return;
        ManagerTypeText.text = currentIsTableManager
            ? Loc.Get("table_manager")
            : Loc.Get("manager");

    }

    private void UpdateRoleButtons(string role)
    {
        bool isCreator = role == "CREATOR";
        bool isManager = role == "MANAGER";
        bool isAgent = role == "AGENT";
        bool isMember = role == "MEMBER";
        bool isSuperAgent = role == "SUPER_AGENT";


        if (AuthManager.Instance.Session.Id != id)
        {
            if (CreatorPanel != null)
                CreatorPanel.SetActive(isCreator);

            if (RoleTypeGrid != null)
                RoleTypeGrid.SetActive(!isCreator);

            if (ButtonPanel != null)
                ButtonPanel.SetActive(!isCreator);
        }
        else
        {
            if (CreatorPanel != null)
                CreatorPanel.SetActive(false);

            if (RoleTypeGrid != null)
                RoleTypeGrid.SetActive(false);

            if (ButtonPanel != null)
                ButtonPanel.SetActive(false);
        }

        ClubRole clubrole = ClubContext.ParseRole(ClubContext.SelectedClub.Role);
        if (clubrole == ClubRole.Agent)
        {
            CreatorPanel.SetActive(false);
            ButtonPanel.SetActive(false);
            RoleTypeGrid.SetActive(false);
        }



        SetActionButtons(role);

        SetRoleSelected(Manager_Button, isManager);
        SetRoleSelected(Agent_Button, isAgent);
        SetRoleSelected(SuperAgent_Button, isSuperAgent);
        SetRoleSelected(Member_Button, isMember);
    }

    private void SetActionButtons(string role)
    {
        bool tracePlayer = false;
        bool authorizationRestriction = false;
        bool suspendAccess = false;
        bool agentCredit = false;
        bool downlineManagement = false;
        bool agentData = false;
        bool noSpeech = false;
        bool restrictAccess = false;
        bool sendGift = false;
        bool deleteMember = false;

        switch (role)
        {
            case "MANAGER":
                tracePlayer = false;
                authorizationRestriction = false;// !currentIsTableManager;
                sendGift = false;
                deleteMember = true;
                break;

            case "AGENT":
                tracePlayer = false;
                authorizationRestriction = true;
                suspendAccess = true;
                agentCredit = true;
                downlineManagement = true;
                agentData = true;
                noSpeech = false;
                restrictAccess = true;
                sendGift = false;
                deleteMember = true;
                break;

            case "MEMBER":
                tracePlayer = false;
                noSpeech = false;
                restrictAccess = true;
                sendGift = false;
                deleteMember = true;
                break;

            case "SUPER_AGENT":
                tracePlayer = false;
                authorizationRestriction = true;
                suspendAccess = true;
                agentCredit = true;
                downlineManagement = true;
                agentData = true;
                noSpeech = false;
                restrictAccess = true;
                sendGift = false;
                deleteMember = true;
                break;

            case "CREATOR":
            default:
                break;
        }

        if (!ClubContext.AgentRoleEnabled)
            agentCredit = downlineManagement = agentData = false;

        SetButtonActive(TracePlayer_Button, tracePlayer);
        SetButtonActive(AuthorizationRestriction_Button, authorizationRestriction);
        SetButtonActive(SuspendAccess_Button, suspendAccess);
        SetButtonActive(AgentCredit_Button, agentCredit);
        SetButtonActive(DownlineManagement_Button, downlineManagement);
        SetButtonActive(AgentData_Button, agentData);
        SetButtonActive(NoSpeech_Button, noSpeech);
        SetButtonActive(RestrictAccess_Button, restrictAccess);
        SetButtonActive(SendGift_Button, sendGift);
        SetButtonActive(DeleteMember_Button, deleteMember);
    }

    private void SetButtonActive(Button button, bool active)
    {
        if (button != null)
            button.gameObject.SetActive(active);

    }

    private void SetRoleSelected(Button button, bool isSelected)
    {
        Sprite targetSprite =
            isSelected ? SelectButtonSprite : UnSelectButtonSprite;

        if (button != null && button.image != null)
            button.image.sprite = targetSprite;
    }

    // Role codes ("SUPER_AGENT") → the player's language ("Суперагент"). The codes
    // themselves stay as they are: they're what the server and the checks use.
    private static string RoleName(string role)
    {
        switch (role)
        {
            case "CREATOR": return Loc.Get("creator");
            case "MANAGER": return Loc.Get("manager");
            case "TABLE_MANAGER": return Loc.Get("table_manager");
            case "SUPER_AGENT": return Loc.Get("superagent");
            case "AGENT": return Loc.Get("agent");
            case "MEMBER": return Loc.Get("member");
            default: return role;
        }
    }

    private void DeleteMemberButtonOnTap()
    {
        if (DeleteMember_Msg != null)
            DeleteMember_Msg.text = Loc.Get("confirm_delete_member", ("role", RoleName(Role)));

        DeleteMemberConfirmationScreen.SetActive(true);
    }

    void DeleteMemberCancel_ButtonOnTap()
    {
        DeleteMemberConfirmationScreen.SetActive(false);
    }

    private async void DeleteMemberConfirm_ButtonOnTap()
    {
        if (string.IsNullOrEmpty(ClubId) || string.IsNullOrEmpty(userId))
            return;

        DeleteMember_Button.interactable = false;

        try
        {
            DeleteClubMemberResponse response =
                await AuthManager.Instance.DeleteClubMemberAsync(
                    ClubId,
                    userId
                );

            if (response != null && response.Removed)
            {
                Debug.Log("Member deleted: " + response.UserId);

                if (MemberPanelScript != null)
                    MemberPanelScript.LoadMembers().Forget();

                DeleteMemberConfirmationScreen.SetActive(false);
                gameObject.SetActive(false);
            }
        }
        catch
        {
            Debug.LogError("Member delete failed");
        }

        DeleteMember_Button.interactable = true;
    }
}