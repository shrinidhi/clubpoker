using System;
using System.Collections;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using ClubPoker.Auth;
using UnityEngine.EventSystems;
using ClubPoker.Core;

namespace ClubPoker.Game
{
    public class ChatHandler : MonoBehaviour
    {
        public static ChatHandler Instance { get; private set; }

        [Header("Input UI")]
        public InputField ChatInputField;
        public Button SendButton;
        public Button Back_Button;

        [Header("Chat Display UI")]
        public Transform MessageContainer;
        public ScrollRect ChatScrollRect;
        public GameObject OwnMessagePrefab;
        public GameObject OtherMessagePrefab;

        [Header("Chat Settings")]
        public int BacklogLimit = 50;

        private const int MAX_MESSAGES = 5;
        private const float RATE_LIMIT_WINDOW = 10f;
        private const int MAX_CHAR_LIMIT = 200;
        private const string EVENT_PLAYER_CHAT = "player:chat";

        private readonly Queue<float> _messageTimestamps = new Queue<float>();
        private readonly HashSet<string> _loadedMessageIds = new HashSet<string>();

        private bool _isLoadingHistory;
        private Coroutine _scrollCoroutine;
        private Coroutine _waitForTableCoroutine;

        public List<string> DefaultMsg;

        public Button DefautlMsgButton;
        public GameObject DefaultMsgPanel;
        public Transform DefaultContent;
        public GameObject DefaultPrefab;
        public Button DefaultCloseButon;

        public Button ClearChatButton;
        public Button MantionButton;
        public GameObject MantionPanel;
        public Transform MantionContent;
        public GameObject MantionPrefab;
        public Button MantionCloseButton;

        public RectTransform Chatpopup;

        private float defaultTop;
        private float defaultBottom;
        private Vector2 defaultOffsetMin;
        private Vector2 defaultOffsetMax;
        private bool popupLayoutCached;
        private bool popupLayoutAdjusted;
        private bool keyboardWarningLogged;

        public RectTransform ChatBG;
        public Text Chattext;
        private Coroutine opponentChatCoroutine;
        private const float OPPONENT_CHAT_DISPLAY_TIME = 2f;

        public GameObject NotificationDot;

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject keyboardDecorView;
        private AndroidJavaObject keyboardContentView;
        private AndroidJavaObject keyboardVisibleFrame;
#endif



        public GameObject ChatScreen;
        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
        }

        private void Start()
        {
            if (ChatBG != null)
                ChatBG.gameObject.SetActive(false);

            if (NotificationDot != null)
                NotificationDot.SetActive(false);

            if (Chattext != null)
                Chattext.text = "";
            CachePopupLayout();

            if (ChatInputField != null)
                ChatInputField.shouldHideMobileInput = true;
            if (SendButton != null)
            {
                SendButton.onClick.RemoveListener(OnSendClicked);
                SendButton.onClick.AddListener(OnSendClicked);
            }

            if (Back_Button != null)
            {
                Back_Button.onClick.RemoveListener(Back_ButtonOnTap);
                Back_Button.onClick.AddListener(Back_ButtonOnTap);
            }

            if (MantionButton != null)
            {
                MantionButton.onClick.RemoveListener(MantionButtonOnTap);
                MantionButton.onClick.AddListener(MantionButtonOnTap);
            }

            if (MantionCloseButton != null)
            {
                MantionCloseButton.onClick.RemoveListener(MantionCloseButtonOnTap);
                MantionCloseButton.onClick.AddListener(MantionCloseButtonOnTap);
            }

            if (ClearChatButton != null)
            {
                ClearChatButton.onClick.RemoveListener(ClearChatButtonOnTap);
                ClearChatButton.onClick.AddListener(ClearChatButtonOnTap);
            }

            if (ChatInputField != null)
            {
                ChatInputField.onValueChanged.RemoveListener(OnChatInputValueChanged);
                ChatInputField.onValueChanged.AddListener(OnChatInputValueChanged);
            }

            if (DefautlMsgButton != null)
            {
                DefautlMsgButton.onClick.RemoveListener(DefautlMsgButtonontap);
                DefautlMsgButton.onClick.AddListener(DefautlMsgButtonontap);
            }

            if (DefaultCloseButon != null)
            {
                DefaultCloseButon.onClick.RemoveListener(DefaultCloseButonontap);
                DefaultCloseButon.onClick.AddListener(DefaultCloseButonontap);
            }
            HideWarning();


        }



        private void OnEnable()
        {
            if (_waitForTableCoroutine != null) StopCoroutine(_waitForTableCoroutine);
            _waitForTableCoroutine = StartCoroutine(WaitForTableAndLoadMessages());
        }

        private void OnDisable()
        {
            ResetPopup();
            if (_waitForTableCoroutine != null)
            {
                StopCoroutine(_waitForTableCoroutine);
                _waitForTableCoroutine = null;
            }

            if (_scrollCoroutine != null)
            {
                StopCoroutine(_scrollCoroutine);
                _scrollCoroutine = null;
            }

            if (opponentChatCoroutine != null)
            {
                StopCoroutine(opponentChatCoroutine);
                opponentChatCoroutine = null;
            }

            HideOpponentChat();
        }

        private void OnDestroy()
        {
            if (SendButton != null) SendButton.onClick.RemoveListener(OnSendClicked);
            if (Back_Button != null) Back_Button.onClick.RemoveListener(Back_ButtonOnTap);
            if (ChatInputField != null)
                ChatInputField.onValueChanged.RemoveListener(OnChatInputValueChanged);
            if (DefautlMsgButton != null)
                DefautlMsgButton.onClick.RemoveListener(DefautlMsgButtonontap);
            if (DefaultCloseButon != null)
                DefaultCloseButon.onClick.RemoveListener(DefaultCloseButonontap);
            if (MantionButton != null)
                MantionButton.onClick.RemoveListener(MantionButtonOnTap);
            if (MantionCloseButton != null)
                MantionCloseButton.onClick.RemoveListener(MantionCloseButtonOnTap);
            if (ClearChatButton != null)
                ClearChatButton.onClick.RemoveListener(ClearChatButtonOnTap);

            if (Instance == this) Instance = null;
        }

        private IEnumerator WaitForTableAndLoadMessages()
        {
            float waitedTime = 0f;
            const float maximumWaitTime = 10f;

            while (waitedTime < maximumWaitTime)
            {
                if (SocketManager.Instance != null && !string.IsNullOrEmpty(SocketManager.Instance.CurrentTableId))
                {
                    //LoadChatHistory().Forget();
                    _waitForTableCoroutine = null;
                    yield break;
                }

                waitedTime += 0.25f;
                yield return new WaitForSeconds(0.25f);
            }

            _waitForTableCoroutine = null;
        }

        public void OpenChat()
        {
            CachePopupLayout();
            ResetPopup();
            ChatScreen.SetActive(true);
            LoadChatHistory().Forget();
            ScrollToBottom();
        }

        private void Back_ButtonOnTap()
        {
            if (ChatInputField != null)
                ChatInputField.DeactivateInputField();

            ResetPopup();
            ChatScreen.SetActive(false);
        }

        private void OnSendClicked()
        {
            TrySendChat();
        }

        public void TrySendChat()
        {
            if (ChatInputField == null)
            {
                ShowWarning(Loc.Get("something_went_wrong"));
                return;
            }

            if (SocketManager.Instance == null)
            {
                ShowWarning(Loc.Get("something_went_wrong"));
                return;
            }

            if (!SocketManager.Instance.IsConnected)
            {
                ShowWarning(Loc.Get("chat_not_connected"));
                return;
            }

            string tableId = SocketManager.Instance.CurrentTableId;

            if (string.IsNullOrEmpty(tableId))
            {
                ShowWarning(Loc.Get("chat_not_connected"));
                return;
            }

            string message = ChatInputField.text?.Trim();

            if (string.IsNullOrEmpty(message))
            {
                ShowWarning(Loc.Get("chat_message_empty"));
                return;
            }

            if (message.Length > MAX_CHAR_LIMIT)
            {
                ShowWarning(Loc.Get("chat_max_chars", ("max", MAX_CHAR_LIMIT)));
                return;
            }

            if (IsRateLimited())
            {
                ShowWarning(Loc.Get("chat_too_many"));
                return;
            }

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "tableId", tableId },
                { "text", message }
            };

            SocketManager.Instance.Emit(EVENT_PLAYER_CHAT, payload);
            RegisterMessageTimestamp();

            ChatInputField.text = "";
            ChatInputField.DeactivateInputField();
            if (EventSystem.current != null)
                EventSystem.current.SetSelectedGameObject(null);
            HideWarning();
            Debug.Log($"[Chat] player:chat emitted | Table ID: {tableId} | Message: {message}");
        }

        public async UniTaskVoid LoadChatHistory()
        {
            if (_isLoadingHistory)
            {
                Debug.Log("[Chat] History is already loading");
                return;
            }

            if (AuthManager.Instance == null)
            {
                Debug.LogError("[Chat] AuthManager.Instance is null");
                return;
            }

            if (SocketManager.Instance == null)
            {
                Debug.LogError("[Chat] SocketManager.Instance is null");
                return;
            }

            string tableId = SocketManager.Instance.CurrentTableId;

            if (string.IsNullOrEmpty(tableId))
            {
                Debug.LogWarning("[Chat] Current table ID is empty");
                return;
            }

            _isLoadingHistory = true;

            try
            {
                List<GameChatPayload> messages = await AuthManager.Instance.GetTableChatMessagesAsync(tableId, BacklogLimit);

                if (this == null) return;

                ClearMessages();

                if (messages != null && messages.Count > 0)
                {
                    for (int index = messages.Count - 1; index >= 0; index--)
                    {
                        AppendChatMessageInternal(messages[index], false);
                    }
                }

                ScrollToBottom();
                HideWarning();

                Debug.Log($"[Chat] History loaded successfully. Count: {messages?.Count ?? 0}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[Chat] History load failed: {e.Message}");
                ShowWarning(Loc.Get("chat_history_failed"));
            }
            finally
            {
                _isLoadingHistory = false;
            }
        }

        public void AppendChatMessage(GameChatPayload payload)
        {
            AppendChatMessageInternal(payload, true);
        }
        private void OnChatInputValueChanged(string text)
        {
            if (MantionPanel == null)
                return;

            bool shouldOpenMention = IsTypingMention(text);

            if (shouldOpenMention)
            {
                if (!MantionPanel.activeSelf)
                {
                    LoadMentionPlayers();
                    MantionPanel.SetActive(true);
                }
            }
            else
            {
                MantionPanel.SetActive(false);
            }
        }

        private bool IsTypingMention(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            int lastAtIndex = text.LastIndexOf('@');

            if (lastAtIndex < 0)
                return false;

            string textAfterAt = text.Substring(lastAtIndex + 1);

            return !textAfterAt.Contains(" ") &&
                   !textAfterAt.Contains("\n") &&
                   !textAfterAt.Contains("\t");
        }
        private void AppendChatMessageInternal(GameChatPayload payload, bool shouldScroll)
        {
            if (payload == null)
            {
                Debug.LogWarning("[Chat] Payload is null");
                return;
            }

            if (string.IsNullOrWhiteSpace(payload.text))
            {
                Debug.LogWarning("[Chat] Empty chat message ignored");
                return;
            }

            if (!string.IsNullOrEmpty(payload.id))
            {
                if (!_loadedMessageIds.Add(payload.id))
                {
                    Debug.Log($"[Chat] Duplicate message ignored: {payload.id}");
                    return;
                }
            }

            string myPlayerId = GetMyPlayerId();
            string senderPlayerId = payload.EffectiveSenderId;

            bool isMyMessage = !string.IsNullOrEmpty(myPlayerId) &&
                               !string.IsNullOrEmpty(senderPlayerId) &&
                               string.Equals(myPlayerId, senderPlayerId, StringComparison.OrdinalIgnoreCase);


            if (!isMyMessage && shouldScroll)
            {
                if (ChatScreen == null || !ChatScreen.activeInHierarchy)
                {
                    if (NotificationDot != null)
                        NotificationDot.SetActive(true);
                }


                ShowOpponentChat(payload.text);
                if (PokerTableUI.Instance != null)
                {
                    PokerTableUI.Instance.ShowPlayerChatMessage(
                        senderPlayerId,
                        payload.text);
                }
            }

            GameObject selectedPrefab = isMyMessage ? OwnMessagePrefab : OtherMessagePrefab;

            if (selectedPrefab == null)
            {
                Debug.LogWarning(isMyMessage ? "[Chat] OwnMessagePrefab is missing" : "[Chat] OtherMessagePrefab is missing");
                return;
            }

            if (MessageContainer == null)
            {
                Debug.LogWarning("[Chat] MessageContainer is missing");
                return;
            }

            GameObject messageObject = Instantiate(selectedPrefab, MessageContainer);
            ChatMessageItemPrefab messageItem = messageObject.GetComponent<ChatMessageItemPrefab>();

            if (messageItem == null)
            {
                Debug.LogWarning("[Chat] ChatMessageItemPrefab component is missing on message prefab");
                Destroy(messageObject);
                return;
            }

            messageItem.SetData(payload.username, payload.text, FormatTimestamp(payload.timestamp), isMyMessage, payload.Avatar);
            messageObject.transform.SetAsLastSibling();

            Debug.Log($"[Chat] Message added | Mine: {isMyMessage} | Sender: {payload.username} | Sender ID: {senderPlayerId} | My ID: {myPlayerId}");


            if (shouldScroll && ChatScreen.activeInHierarchy)
                ScrollToBottom();
        }

        public void ClearMessages()
        {
            _loadedMessageIds.Clear();

            if (MessageContainer == null) return;

            for (int index = MessageContainer.childCount - 1; index >= 0; index--)
            {
                Transform child = MessageContainer.GetChild(index);
                if (child != null) Destroy(child.gameObject);
            }
        }

        private void ScrollToBottom()
        {
            if (!ChatScreen.activeInHierarchy)
                return;

            if (_scrollCoroutine != null)
                StopCoroutine(_scrollCoroutine);

            _scrollCoroutine = StartCoroutine(ScrollToBottomCoroutine());
        }

        private IEnumerator ScrollToBottomCoroutine()
        {
            yield return null;

            if (!isActiveAndEnabled || !ChatScreen.activeInHierarchy)
            {
                _scrollCoroutine = null;
                yield break;
            }

            Canvas.ForceUpdateCanvases();

            RectTransform containerRect = MessageContainer as RectTransform;

            if (containerRect != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(containerRect);

            Canvas.ForceUpdateCanvases();

            if (ChatScrollRect != null)
            {
                ChatScrollRect.StopMovement();
                ChatScrollRect.verticalNormalizedPosition = 0f;
            }

            _scrollCoroutine = null;
        }

        public void HandleServerRateLimit()
        {
            ShowWarning(Loc.Get("chat_too_many"));
            Debug.LogWarning("[Chat] Server rate limit hit C001");
        }

        private bool IsRateLimited()
        {
            float currentTime = Time.time;

            while (_messageTimestamps.Count > 0 && currentTime - _messageTimestamps.Peek() > RATE_LIMIT_WINDOW)
            {
                _messageTimestamps.Dequeue();
            }

            return _messageTimestamps.Count >= MAX_MESSAGES;
        }

        private void RegisterMessageTimestamp()
        {
            _messageTimestamps.Enqueue(Time.time);
        }

        private void ShowWarning(string message)
        {


            Debug.LogWarning($"[Chat Warning] {message}");
        }

        private void HideWarning()
        {

        }

        private string GetMyPlayerId()
        {
            return AuthManager.Instance?.Session?.Id ?? string.Empty;
        }

        private string FormatTimestamp(string timestamp)
        {
            if (string.IsNullOrEmpty(timestamp)) return "";

            if (DateTimeOffset.TryParse(timestamp, out DateTimeOffset parsedTime))
                return parsedTime.ToLocalTime().ToString("HH:mm");

            if (DateTime.TryParse(timestamp, out DateTime fallbackTime))
                return fallbackTime.ToLocalTime().ToString("HH:mm");

            return "";
        }


        public void SendDefaultMessage(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            if (ChatInputField != null)
                ChatInputField.text = message;

            TrySendChat();
        }

        void DefautlMsgButtonontap()
        {
            LoadDefaultMessages();
            DefaultMsgPanel.SetActive(true);
        }


        void DefaultCloseButonontap()
        {
            DefaultMsgPanel.SetActive(false);
        }

        public void LoadDefaultMessages()
        {
            if (DefaultContent == null || DefaultPrefab == null)
                return;

            foreach (Transform child in DefaultContent)
                Destroy(child.gameObject);

            foreach (string msg in DefaultMsg)
            {
                GameObject obj = Instantiate(DefaultPrefab, DefaultContent);

                DefaultMsgPrefab prefab =
                    obj.GetComponent<DefaultMsgPrefab>();

                if (prefab != null && prefab.DefaultMsg != null)
                    prefab.DefaultMsg.text = msg;

                Button msgButton = obj.GetComponent<Button>();

                if (msgButton == null)
                    msgButton = obj.GetComponentInChildren<Button>();

                if (msgButton != null)
                {
                    string selectedMessage = msg;

                    msgButton.onClick.RemoveAllListeners();
                    msgButton.onClick.AddListener(() =>
                    {
                        SendDefaultMessage(selectedMessage);

                        if (DefaultMsgPanel != null)
                            DefaultMsgPanel.SetActive(false);
                    });
                }
            }
        }


        private void MantionButtonOnTap()
        {
            LoadMentionPlayers();

            if (MantionPanel != null)
                MantionPanel.SetActive(true);
        }

        private void MantionCloseButtonOnTap()
        {
            if (MantionPanel != null)
                MantionPanel.SetActive(false);
        }

        private void LoadMentionPlayers()
        {
            ClearMentionPlayers();

            if (MantionContent == null || MantionPrefab == null)
            {
                Debug.LogError("[Mention] Mention content or prefab missing");
                return;
            }

            if (GameStateManager.Instance == null ||
                GameStateManager.Instance.CurrentState == null ||
                GameStateManager.Instance.CurrentState.Players == null)
            {
                Debug.LogWarning("[Mention] Player list not available");
                return;
            }

            string myPlayerId = GetMyPlayerId();

            foreach (GamePlayer player in GameStateManager.Instance.CurrentState.Players)
            {
                if (player == null)
                    continue;

                if (string.IsNullOrEmpty(player.Id))
                    continue;

                if (string.Equals(
                    player.Id,
                    myPlayerId,
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(player.Username))
                    continue;

                GameObject obj = Instantiate(MantionPrefab, MantionContent);
                MationPrefab prefab = obj.GetComponent<MationPrefab>();

                if (prefab != null)
                    prefab.SetData(player.Username, OnMentionPlayerSelected);
                else
                    Destroy(obj);
            }
        }

        private void OnMentionPlayerSelected(string username)
        {
            if (string.IsNullOrWhiteSpace(username) || ChatInputField == null)
                return;

            string currentText = ChatInputField.text ?? "";
            int lastAtIndex = currentText.LastIndexOf('@');

            if (lastAtIndex >= 0)
                currentText = currentText.Substring(0, lastAtIndex);

            if (!string.IsNullOrEmpty(currentText) && !currentText.EndsWith(" "))
                currentText += " ";

            ChatInputField.text = currentText + "@" + username + " ";
            ChatInputField.caretPosition = ChatInputField.text.Length;
            ChatInputField.ActivateInputField();
            ChatInputField.Select();

            if (MantionPanel != null)
                MantionPanel.SetActive(false);
        }

        private void ClearMentionPlayers()
        {
            if (MantionContent == null)
                return;

            for (int i = MantionContent.childCount - 1; i >= 0; i--)
                Destroy(MantionContent.GetChild(i).gameObject);
        }

        private void ClearChatButtonOnTap()
        {
            ClearMessages();

            if (ChatInputField != null)
                ChatInputField.text = "";

            HideWarning();

            if (ChatScrollRect != null)
                ChatScrollRect.verticalNormalizedPosition = 1f;

            Debug.Log("[Chat] Local chat cleared");
        }


        private void CachePopupLayout()
        {
            if (popupLayoutCached || Chatpopup == null)
                return;

            defaultOffsetMin = Chatpopup.offsetMin;
            defaultOffsetMax = Chatpopup.offsetMax;
            defaultTop = -defaultOffsetMax.y;
            defaultBottom = defaultOffsetMin.y;
            popupLayoutCached = true;
        }

      
        private void MovePopup(float keyboardTopScreenY)
        {
            CachePopupLayout();

            if (!popupLayoutCached ||
                Chatpopup == null ||
                !(Chatpopup.parent is RectTransform parent))
                return;

            Canvas canvas = Chatpopup.GetComponentInParent<Canvas>();

            Camera camera = canvas != null &&
                            canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? canvas.rootCanvas.worldCamera
                : null;

            Vector2 screenPoint = new Vector2(
                Screen.width * 0.5f,
                keyboardTopScreenY
            );

            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                parent,
                screenPoint,
                camera,
                out Vector2 keyboardLocalPoint))
                return;

            float anchorBottom =
                parent.rect.yMin +
                parent.rect.height * Chatpopup.anchorMin.y;

            const float keyboardGap = 4f;

            float targetBottom = keyboardLocalPoint.y + keyboardGap;

            Vector2 targetMin = defaultOffsetMin;
            targetMin.y = targetBottom - anchorBottom;

            if (Mathf.Abs(Chatpopup.offsetMin.y - targetMin.y) < 4f)
                return;

            Chatpopup.offsetMin = targetMin;
            Chatpopup.offsetMax = defaultOffsetMax;

            popupLayoutAdjusted = true;

        }


#if UNITY_ANDROID && !UNITY_EDITOR
private void SetAndroidKeyboardResize()
{
    try
    {
        using (AndroidJavaClass unityPlayer =
               new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
        using (AndroidJavaObject activity =
               unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
        using (AndroidJavaObject window =
               activity.Call<AndroidJavaObject>("getWindow"))
        {
            const int SOFT_INPUT_STATE_ALWAYS_HIDDEN = 3;
            const int SOFT_INPUT_ADJUST_NOTHING = 48;

            window.Call(
                "setSoftInputMode",
                SOFT_INPUT_STATE_ALWAYS_HIDDEN | SOFT_INPUT_ADJUST_NOTHING
            );
        }

        Debug.Log("[Chat] Android ADJUST_NOTHING enabled");
    }
    catch (Exception e)
    {
        Debug.LogError("[Chat] Keyboard setup failed: " + e.Message);
    }
}
#endif
        private void Update()
        {
            if (Input.touchCount <= 0)
                return;

            Touch touch = Input.GetTouch(0);

            if (touch.phase != TouchPhase.Began)
                return;

            Debug.Log("[CHAT TOUCH] Position: " + touch.position);
            Debug.Log("[CHAT TOUCH] Screen Height: " + Screen.height);
            Debug.Log("[CHAT TOUCH] Safe Area: " + Screen.safeArea);
            if (EventSystem.current == null)
            {
                Debug.LogError("[CHAT TOUCH] EventSystem is NULL");
                return;
            }

            PointerEventData pointerData =
                new PointerEventData(EventSystem.current);

            pointerData.position = touch.position;

            List<RaycastResult> results = new List<RaycastResult>();

            EventSystem.current.RaycastAll(pointerData, results);

            if (results.Count == 0)
            {
                Debug.LogWarning("[CHAT TOUCH] No UI object detected!");
                return;
            }

            foreach (RaycastResult result in results)
            {
                Debug.Log("[CHAT TOUCH] UI Hit: " +
                          result.gameObject.name);
            }
        }

        private int lastLoggedKeyboardTop = -1;

        private void LateUpdate()
        {
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR

    if (Chatpopup == null ||
        ChatScreen == null ||
        !ChatScreen.activeInHierarchy)
    {
        ResetPopup();
        lastLoggedKeyboardTop = -1;
        return;
    }

    float keyboardTop = GetKeyboardTopScreenY();

    if (keyboardTop > 0f)
    {
        int currentKeyboardTop = Mathf.RoundToInt(keyboardTop);

     
        if (lastLoggedKeyboardTop != currentKeyboardTop)
        {
            lastLoggedKeyboardTop = currentKeyboardTop;

            Debug.Log(
                $"[Chat Keyboard] Screen: {Screen.height}, " +
                $"KeyboardTop: {currentKeyboardTop}"
            );
        }
        Debug.Log("[CHAT DEBUG] Keyboard Top: " + keyboardTop);
        MovePopup(keyboardTop);
    }
    else
    {
        ResetPopup();
        lastLoggedKeyboardTop = -1;
    }

#endif
        }

        private float GetKeyboardTopScreenY()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
    try
    {
        if (keyboardDecorView == null)
        {
            using (AndroidJavaClass unityPlayer =
                   new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (AndroidJavaObject activity =
                   unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
            using (AndroidJavaObject window =
                   activity.Call<AndroidJavaObject>("getWindow"))
            {
                keyboardDecorView =
                    window.Call<AndroidJavaObject>("getDecorView");
            }

            keyboardVisibleFrame =
                new AndroidJavaObject("android.graphics.Rect");
        }

        if (keyboardDecorView == null)
            return 0f;

        int decorTop = GetAndroidViewScreenTop(keyboardDecorView);
        int decorHeight = keyboardDecorView.Call<int>("getHeight");

        if (decorHeight <= 0)
            return 0f;

        keyboardDecorView.Call(
            "getWindowVisibleDisplayFrame",
            keyboardVisibleFrame
        );

        int visibleBottom = keyboardVisibleFrame.Get<int>("bottom");

        // Visible area height from screen top
        int visibleHeight = visibleBottom - decorTop;

        float hiddenHeight = decorHeight - visibleHeight;

        // Ignore small system-bar differences
        if (hiddenHeight < decorHeight * 0.12f)
            return 0f;

        // Convert Android physical pixels into Unity screen pixels
        float scale = Screen.height / (float)decorHeight;

        float keyboardTop = Screen.height - (visibleHeight * scale);

        

        return Mathf.Clamp(keyboardTop, 0f, Screen.height);
    }
    catch (Exception e)
    {
        if (!keyboardWarningLogged)
        {
            keyboardWarningLogged = true;
            Debug.LogWarning("[Chat] Keyboard detection failed: " + e.Message);
        }

        ReleaseKeyboardObjects();
        return 0f;
    }

#elif UNITY_IOS && !UNITY_EDITOR

    if (TouchScreenKeyboard.visible &&
        TouchScreenKeyboard.area.height > 0)
    {
        return TouchScreenKeyboard.area.yMax;
    }

    return 0f;

#else
            return 0f;
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static int GetAndroidViewScreenTop(AndroidJavaObject view)
        {
            IntPtr positions = AndroidJNI.NewIntArray(2);

            try
            {
                IntPtr method = AndroidJNIHelper.GetMethodID(
                    view.GetRawClass(), "getLocationOnScreen", "([I)V");

                AndroidJNI.CallVoidMethod(
                    view.GetRawObject(),
                    method,
                    new[] { new jvalue { l = positions } });

                return AndroidJNI.FromIntArray(positions)[1];
            }
            finally
            {
                AndroidJNI.DeleteLocalRef(positions);
            }
        }

        private void ReleaseKeyboardObjects()
        {
            keyboardVisibleFrame?.Dispose();
            keyboardContentView?.Dispose();
            keyboardDecorView?.Dispose();

            keyboardVisibleFrame = null;
            keyboardContentView = null;
            keyboardDecorView = null;
        }
#endif

        private void ResetPopup()
        {
            if (!popupLayoutCached ||
                Chatpopup == null ||
                !popupLayoutAdjusted)
                return;

            Chatpopup.offsetMin = defaultOffsetMin;
            Chatpopup.offsetMax = defaultOffsetMax;

            popupLayoutAdjusted = false;

         
            RefreshPopupLayout();
        }

        private void RefreshPopupLayout()
        {
            if (Chatpopup == null ||
                !Chatpopup.gameObject.activeInHierarchy)
                return;

            Canvas.ForceUpdateCanvases();

            if (ChatScrollRect != null)
                ChatScrollRect.StopMovement();
        }


        private void ShowOpponentChat(string message)
        {
            if (ChatBG == null || Chattext == null)
                return;

            if (string.IsNullOrWhiteSpace(message))
                return;

            if (!PokerTableUI.Instance.Is_Sperator)
                return;

            if (opponentChatCoroutine != null)
            {
                StopCoroutine(opponentChatCoroutine);
                opponentChatCoroutine = null;
            }
            Chattext.text = message;
            ChatBG.gameObject.SetActive(true);

            opponentChatCoroutine = StartCoroutine(HideOpponentChatAfterDelay());
        }

        private IEnumerator HideOpponentChatAfterDelay()
        {
            yield return new WaitForSeconds(OPPONENT_CHAT_DISPLAY_TIME);

            HideOpponentChat();
        }

        private void HideOpponentChat()
        {
            if (ChatBG != null)
                ChatBG.gameObject.SetActive(false);

            if (Chattext != null)
                Chattext.text = "";

            opponentChatCoroutine = null;
        }
    }
}
