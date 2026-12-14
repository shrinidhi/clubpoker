
using System;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Auth;
using ClubPoker.Networking.Models;
using ClubPoker.Core;
using ClubPoker.Networking;

public class AddFriendScreenScript : MonoBehaviour
{
    [Header("UI")]
    public Button CloseButton;
    public InputField EnterNameInputField;
    public Button SendRequestButton;

    public GameObject FriendTableScreen;

    public SendFriendRequestResponse CreatedRequest { get; private set; }
    public PlayerByUsernameData FoundPlayer { get; private set; }

    public event Action<SendFriendRequestResponse> OnFriendRequestSent;
    public event Action<PlayerByUsernameData> OnPlayerFound;

    private bool busy;
    private int viewVersion;
    private string sentInput;

    [Header("Keyboard Popup Adjustment")]
    [SerializeField] private RectTransform popupRect;
    public float moveUpY = 500f;

    private Vector2 originalPos;
    private bool isMovedUp;

    private void Awake()
    {
        if (CloseButton != null)
            CloseButton.onClick.AddListener(CloseButtonOnTap);

        if (SendRequestButton != null)
            SendRequestButton.onClick.AddListener(SendRequestButtonOnTap);

        if (EnterNameInputField != null)
            EnterNameInputField.onValueChanged.AddListener(OnInputChanged);

        if (popupRect == null)
            popupRect = GetComponent<RectTransform>();

        if (popupRect != null)
            originalPos = popupRect.anchoredPosition;
    }

    private void OnEnable()
    {
        ++viewVersion;

        FoundPlayer = null;
        CreatedRequest = null;
        sentInput = null;

        if (EnterNameInputField != null)
            EnterNameInputField.SetTextWithoutNotify("");

        UpdateControls();
    }

    private void OnDisable()
    {
        ++viewVersion;

        if (popupRect != null && isMovedUp)
        {
            popupRect.anchoredPosition = originalPos;
            isMovedUp = false;
        }
    }

    private void CloseButtonOnTap()
    {
        if (busy)
            return;

        if (FriendTableScreen != null)
            FriendTableScreen.SetActive(true);

        gameObject.SetActive(false);
    }

    private void OnInputChanged(string value)
    {
        FoundPlayer = null;
        CreatedRequest = null;

        UpdateControls();
    }

    private void SendRequestButtonOnTap()
    {
        if (busy)
            return;

        string value = EnterNameInputField != null
            ? EnterNameInputField.text.Trim()
            : "";

        if (string.IsNullOrWhiteSpace(value))
        {
            SetMessage(Loc.Get("friend.enter_username"));
            return;
        }

        if (string.Equals(
            value,
            sentInput,
            StringComparison.OrdinalIgnoreCase))
        {
            SetMessage(Loc.Get("friend.already_sent"));
            return;
        }

        FindAndSendFriendRequestAsync(value, viewVersion).Forget();
    }

    private bool IsSevenDigitPlayerId(string value)
    {
        if (value == null || value.Length != 7)
            return false;

        foreach (char c in value)
        {
            if (c < '0' || c > '9')
                return false;
        }

        return true;
    }

    private bool IsCurrent(int version)
    {
        return this != null &&
               isActiveAndEnabled &&
               version == viewVersion;
    }

    private bool IsLookupNotFound(Exception e)
    {
        if (e is ApiException apiException)
            return apiException.Code == "U004";

        return e is InvalidOperationException &&
                   e.Message == "Player lookup returned no player."
               || e.GetType() == typeof(Exception) &&
                   e.Message == "Player not found.";
    }

    private async UniTask<string> TryFindByUsernameAsync(
        AuthManager manager,
        string value)
    {
        try
        {
            PlayerByUsernameData player =
                await manager.GetPlayerByUsernameAsync(value);

            if (player == null || string.IsNullOrWhiteSpace(player.Id))
                return null;

            FoundPlayer = player;
            return player.Id;
        }
        catch (ApiException e) when (e.Code == "U004")
        {
            return null;
        }
        catch (Exception e) when (IsLookupNotFound(e))
        {
            return null;
        }
    }

    private async UniTask<string> TryFindByPlayerCodeAsync(
        AuthManager manager,
        string value)
    {
        try
        {
            PlayerByCodeData player =
                await manager.GetPlayerByCodeAsync(value);

            if (player == null || string.IsNullOrWhiteSpace(player.Id))
                return null;

            return player.Id;
        }
        catch (ApiException e) when (e.Code == "U004")
        {
            return null;
        }
        catch (Exception e) when (IsLookupNotFound(e))
        {
            return null;
        }
    }

    private async UniTask FindAndSendFriendRequestAsync(
        string value,
        int version)
    {
        busy = true;
        FoundPlayer = null;
        CreatedRequest = null;
        UpdateControls();

        SendFriendRequestResponse sentRequest = null;
        PlayerByUsernameData usernamePlayer = null;

        try
        {
            AuthManager manager = AuthManager.Instance;

            if (manager == null)
                throw new InvalidOperationException(
                    "AuthManager is not ready.");

            string myId = manager.Session?.Id;
            string recipientId = null;

            bool isPlayerCode = IsSevenDigitPlayerId(value);

            if (isPlayerCode)
            {
                recipientId = await TryFindByPlayerCodeAsync(
                    manager, value);

                if (!IsCurrent(version))
                    return;

                if (string.IsNullOrWhiteSpace(recipientId))
                {
                    recipientId = await TryFindByUsernameAsync(
                        manager, value);
                }
            }
            else
            {
                recipientId = await TryFindByUsernameAsync(
                    manager, value);

                if (!IsCurrent(version))
                    return;

                if (string.IsNullOrWhiteSpace(recipientId))
                {
                    recipientId = await TryFindByPlayerCodeAsync(
                        manager, value);
                }
            }

            if (!IsCurrent(version))
                return;

            usernamePlayer = FoundPlayer;

            
            if (AuthManager.Instance != manager ||
                !string.Equals(
                    myId,
                    manager.Session?.Id,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Your session changed. Reopen this screen and try again.");
            }

            if (string.IsNullOrWhiteSpace(recipientId))
            {
                SetMessage(
                    "No player found with that username or Player ID");
                return;
            }

            if (!string.IsNullOrWhiteSpace(myId) &&
                string.Equals(
                    myId,
                    recipientId,
                    StringComparison.OrdinalIgnoreCase))
            {
                SetMessage(Loc.Get("friend.not_yourself"));
                return;
            }
            sentRequest = await manager.SendFriendRequestAsync(recipientId);

            if (!IsCurrent(version))
                return;

            if (AuthManager.Instance != manager ||
                !string.Equals(
                    myId,
                    manager.Session?.Id,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Your session changed. Please try again.");
            }

            CreatedRequest = sentRequest;
            sentInput = value;

            SetMessage(Loc.Get("friend.request_sent"));

            OnPlayerFound?.Invoke(usernamePlayer);
            OnFriendRequestSent?.Invoke(sentRequest);

            if (FriendTableScreen != null)
                FriendTableScreen.SetActive(true);

            gameObject.SetActive(false);
        }
        catch (Exception e)
        {
            if (IsCurrent(version))
                SetMessage(PlayerError.Text(e));

            Debug.LogError(
                "[Add Friend] Request failed: " + e.Message);
        }
        finally
        {
            if (this != null)
            {
                busy = false;
                UpdateControls();
            }
        }
    }

    private void UpdateControls()
    {
        if (CloseButton != null)
            CloseButton.interactable = !busy;

        if (EnterNameInputField != null)
            EnterNameInputField.interactable = !busy;

        string value = EnterNameInputField != null
            ? EnterNameInputField.text.Trim()
            : "";

        if (SendRequestButton != null)
        {
            SendRequestButton.interactable =
                !busy &&
                !string.IsNullOrWhiteSpace(value) &&
                !string.Equals(
                    value,
                    sentInput,
                    StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SetMessage(string message)
    {
        InformationPrefabScript.Instance.ShowMessage(message);
    }

    private void Update()
    {
        if (TouchScreenKeyboard.visible)
            MovePopupUp();
        else
            MovePopupDown();
    }

    private void MovePopupUp()
    {
        if (isMovedUp || popupRect == null)
            return;

        isMovedUp = true;

        popupRect.anchoredPosition =
            originalPos + new Vector2(0, moveUpY);
    }

    private void MovePopupDown()
    {
        if (!isMovedUp || popupRect == null)
            return;

        isMovedUp = false;
        popupRect.anchoredPosition = originalPos;
    }

    private void OnDestroy()
    {
        if (CloseButton != null)
            CloseButton.onClick.RemoveListener(CloseButtonOnTap);

        if (SendRequestButton != null)
            SendRequestButton.onClick.RemoveListener(
                SendRequestButtonOnTap);

        if (EnterNameInputField != null)
            EnterNameInputField.onValueChanged.RemoveListener(
                OnInputChanged);
    }
}
