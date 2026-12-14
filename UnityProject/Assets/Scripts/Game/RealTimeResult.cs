using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using ClubPoker.Networking.Models;
using UnityEngine.UI;
using Cysharp.Threading.Tasks;
using ClubPoker.Core;

namespace ClubPoker.Game
{
    public class RealTimeResult : MonoBehaviour
    {
        public TextMeshProUGUI RunningTime;
        public TextMeshProUGUI TableName;
        public TextMeshProUGUI ExtensionTime;
        public TextMeshProUGUI VariantName;
        public TextMeshProUGUI Blinds;

        public Transform Content;
        public GameObject RealTimeResultPlayerPrefab;

        private DateTime sessionStartTime;

        private Dictionary<string, RealTimeResultPlayerPrefab> playerItems =
            new Dictionary<string, RealTimeResultPlayerPrefab>();

        public Button WaitingButton;
        public Button KickedButton;

        public GameObject WaitingPanel;
        public GameObject KickedPanel;
        public GameObject ObserverPanel;
        public string tableId;

        public Transform KickedContent;
        public GameObject KickedPlayerPrefab;
        public Text KickedPlayerCount;

        public Transform WaitingContent;
        public GameObject WaitingPlayerPrefab;
        public Text WaitingPlayerCount;

        public Button WaitingPlayerButton;

        public GameObject KickedMsg;
        public GameObject waitingMsg;

        public Button KickedPanelCloseButton;
        public Button WaitingPanelCloseButton;
        public GameManager GameManager;

        public Button CloseeButton;
        public GameObject BottomButtonGrid;
        public RectTransform PlayerDetailScrollView;
        private async void Start()
        {
            WaitingButton.onClick.AddListener(WaitingButtonOnTap);
            KickedButton.onClick.AddListener(KickedButtonOnTap);
            WaitingPlayerButton.onClick.AddListener(OnWaitingListButtonClicked);
            KickedPanelCloseButton.onClick.AddListener(KickedPanelCloseButtonOnTap);
            WaitingPanelCloseButton.onClick.AddListener(WaitingPanelCloseButtonOnTap);
            CloseeButton.onClick.AddListener(CloseeButtonOnTap);
            await LoadKickedPlayers();
            await LoadWaitingPlayers();

        }

        private void OnEnable()
        {
            sessionStartTime = DateTime.Now;
            tableId = TableContext.TableId;
            LoadTableInfo();
            CreatePlayers();

            TableJoinHandler.OnTableJoined += OnTableJoined;
            TableJoinHandler.WaitingListChanged -= OnWaitingListChanged;
            TableJoinHandler.WaitingListChanged += OnWaitingListChanged;

            // Creator-only controls (kick, observer panel). Lobby tables carry no
            // creator, so this is false there and the panel stays collapsed.
            var table = TableContext.Info;
            bool isCreator = table != null &&
                             !string.IsNullOrEmpty(table.CreatedById) &&
                             table.CreatedById == Auth.AuthManager.Instance.Session.Id;

            if (isCreator)
            {
                BottomButtonGrid.SetActive(true);
                ObserverPanel.SetActive(true);
                PlayerDetailScrollView.offsetMin = new Vector2(
                PlayerDetailScrollView.offsetMin.x,
                500f
                );
            }
            else
            {
                BottomButtonGrid.SetActive(false);
                ObserverPanel.SetActive(false);
                PlayerDetailScrollView.offsetMin = new Vector2(
                PlayerDetailScrollView.offsetMin.x,
                100f
                );
            }
        }

        void CloseeButtonOnTap()
        {
            gameObject.SetActive(false);
        }
        void KickedPanelCloseButtonOnTap()
        {
            KickedPanel.SetActive(false);
        }

        void WaitingPanelCloseButtonOnTap()
        {
            WaitingPanel.SetActive(false);
        }

        private void OnDisable()
        {
            TableJoinHandler.OnTableJoined -= OnTableJoined;
            TableJoinHandler.WaitingListChanged -= OnWaitingListChanged;
        }

        // Joined / left from the table's bar (or the server's update): keep the
        // open list and its button in step.
        private void OnWaitingListChanged()
        {
            if (WaitingPanel != null && WaitingPanel.activeInHierarchy)
                LoadWaitingPlayers().Forget();
        }

        private void Update()
        {


            RunningTime.text =
                string.Format("{0:00}:{1:00}:{2:00}",
              GameManager.span.Hours,
                GameManager.span.Minutes,
                GameManager.span.Seconds);
        }

        // True when the last list we loaded has us in it — the one button then
        // reads "Leave Waiting List" instead of "Join Waiting List".
        private bool _meOnList;
        private bool _waitingListBusy;

        private async void OnWaitingListButtonClicked()
        {
            if (_waitingListBusy)
                return;

            _waitingListBusy = true;
            WaitingPlayerButton.interactable = false;

            bool changed;

            if (_meOnList)
            {
                LeaveWaitingListResponse left =
                    await Auth.AuthManager.Instance.LeaveWaitingListAsync(tableId);
                changed = left != null && left.Left;

                if (!changed)
                    ToastEvents.Show(Loc.Get("waitlist.leave_failed"));
            }
            else
            {
                JoinWaitingListResponse joined =
                    await Auth.AuthManager.Instance.JoinWaitingList(tableId);
                changed = joined != null && joined.Joined;

                if (!changed)
                    ToastEvents.Show(Loc.Get("waitlist.join_failed"));
            }

            if (this == null)
                return;

            _waitingListBusy = false;
            WaitingPlayerButton.interactable = true;

            if (changed)
            {
                // Reloads this list too (OnWaitingListChanged), and the table's bar.
                TableJoinHandler.NotifyWaitingListChanged();
                if (!WaitingPanel.activeInHierarchy)
                    await LoadWaitingPlayers();
            }
        }

        private void SetWaitingListButtonLabel()
        {
            string label = Loc.Get(_meOnList ? "waitlist.leave" : "waitlist.join");

            var tmp = WaitingPlayerButton.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.text = label;
                return;
            }

            var legacy = WaitingPlayerButton.GetComponentInChildren<Text>(true);
            if (legacy != null)
                legacy.text = label;
        }
        async void WaitingButtonOnTap()
        {
            WaitingPanel.SetActive(true);
            KickedPanel.SetActive(false);
            await LoadWaitingPlayers();
        }

        // Two reloads can overlap (our own join/leave and the server's update);
        // only the latest one draws, or every row shows twice.
        private int _waitingLoadVersion;

        private async UniTask LoadWaitingPlayers()
        {
            int version = ++_waitingLoadVersion;

            WaitingListResponse response =
                await Auth.AuthManager.Instance.GetWaitingListAsync(tableId);

            if (this == null || version != _waitingLoadVersion || response == null)
                return;

            foreach (Transform child in WaitingContent)
            {
                Destroy(child.gameObject);
            }

            WaitingPlayerCount.text =
                Loc.Get("waiting_count", ("count", response.Count));

            waitingMsg.SetActive(response.Count == 0);

            string myPlayerId =
                Auth.AuthManager.Instance.Session.Id;

            // One Join / Leave button, whoever else is queued. Only for someone
            // watching — a seated player has nothing to wait for.
            _meOnList = response.WaitingList != null &&
                        response.WaitingList.Exists(p => p.PlayerId == myPlayerId);

            bool watching = TableJoinHandler.Instance != null &&
                            TableJoinHandler.Instance.IsSpectator;

            WaitingPlayerButton.gameObject.SetActive(watching || _meOnList);
            SetWaitingListButtonLabel();

            foreach (WaitingPlayerData player in response.WaitingList)
            {
                GameObject obj =
                    Instantiate(
                        WaitingPlayerPrefab,
                        WaitingContent);

                WaitingPanelPrefab item =
                    obj.GetComponent<WaitingPanelPrefab>();

                string timeText = "";
                Debug.Log("Server Time : " + player.WaitingSince);

                DateTime waitingAt;
                if (DateTime.TryParse(
                        player.WaitingSince,
                        null,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out waitingAt))
                {
                    Debug.Log("Parsed Time : " + waitingAt);
                    Debug.Log("UTC Now : " + DateTime.UtcNow);

                    TimeSpan diff = DateTime.UtcNow - waitingAt;

                    Debug.Log("Diff : " + diff);

                    timeText = Loc.Get("since_time", ("time", string.Format(
                        "{0:00}:{1:00}:{2:00}",
                        (int)diff.TotalHours,
                        diff.Minutes,
                        diff.Seconds)));
                }

                bool showRemoveButton =
                    player.PlayerId == myPlayerId;

                item.SetData(
                    player.PlayerId,
                    player.Username,
                    GetSinceTime(player.WaitingSince),
                    player.Position,
                    showRemoveButton);

                item.OnRemoveAction += OnRemoveWaitingPlayer;
            }
        }

        private string GetSinceTime(string waitingSince)
        {
            if (string.IsNullOrEmpty(waitingSince))
                return Loc.Get("since_time", ("time", "--"));

            if (DateTime.TryParse(
                waitingSince,
                null,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out DateTime joinedTime))
            {
                return Loc.Get("since_time", ("time", joinedTime.ToLocalTime().ToString("HH:mm:ss")));
            }

            return Loc.Get("since_time", ("time", "--"));
        }
        private async void OnRemoveWaitingPlayer(string playerId)
        {
            LeaveWaitingListResponse response =
                await Auth.AuthManager.Instance
                .LeaveWaitingListAsync(tableId);

            if (response != null && response.Left)
            {
                Debug.Log("Waiting list removed");

                // Reloads this list (OnWaitingListChanged) and the table's bar.
                TableJoinHandler.NotifyWaitingListChanged();
            }
        }

        private async void KickedButtonOnTap()
        {
            WaitingPanel.SetActive(false);
            KickedPanel.SetActive(true);
            await LoadKickedPlayers();
        }
        private async UniTask LoadKickedPlayers()
        {
            foreach (Transform child in KickedContent)
            {
                Destroy(child.gameObject);
            }

            KickListResponse response =
                await Auth.AuthManager.Instance.GetKickListAsync(tableId);

            if (response == null)
                return;

            KickedPlayerCount.text = Loc.Get("kicked_count", ("count", response.Count));
            if (response.Count > 0)
            {
                KickedMsg.SetActive(false);
            }
            else
            {
                KickedMsg.SetActive(true);
            }
            foreach (KickedPlayerData player in response.KickList)
            {
                GameObject obj =
                    Instantiate(
                        KickedPlayerPrefab,
                        KickedContent);

                KickedPlayerPrefab item =
                    obj.GetComponent<KickedPlayerPrefab>();

                string timeText = "";

                if (DateTime.TryParse(player.KickedAt, out DateTime kickedAt))
                {
                    timeText = kickedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
                }

                item.SetData(
                    player.Username,
                    timeText);
            }
        }

        private void LoadTableInfo()
        {
            var table = TableContext.Info;

            if (table == null)
                return;

            // Entry points that only knew a table id (join by code, quick join)
            // leave the labels empty rather than showing a stale table's name.
            TableName.text = table.Name ?? "";
            VariantName.text = string.IsNullOrEmpty(table.Variant)
                ? ""
                : table.Variant.Replace("_", " ").ToUpper();
            Blinds.text = $"{table.SmallBlind}/{table.BigBlind}";
        }

        private void CreatePlayers()
        {
            foreach (Transform child in Content)
            {
                Destroy(child.gameObject);
            }

            playerItems.Clear();

            var state = GameStateManager.Instance.CurrentState;

            if (state == null || state.Players == null)
                return;

            var table = TableContext.Info;

            string myPlayerId =
                Auth.AuthManager.Instance.Session.Id;

            // No creator on lobby tables → nobody gets the kick button there.
            bool isTableCreator = table != null &&
                                  !string.IsNullOrEmpty(table.CreatedById) &&
                                  table.CreatedById == myPlayerId;

            int buyInMin = table?.BuyInMin ?? 0;

            foreach (GamePlayer player in state.Players)
            {
                GameObject obj = Instantiate(RealTimeResultPlayerPrefab, Content);

                RealTimeResultPlayerPrefab item =
                    obj.GetComponent<RealTimeResultPlayerPrefab>();

                bool showKickButton = isTableCreator && player.Id != myPlayerId;

                item.SetData(
                    player.Id,
                    player.Username,
                    buyInMin,
                    player.Chips,
                    showKickButton);

                item.OnKickAction += OnKickPlayerClicked;

                playerItems[player.Id] = item;
            }
        }
        private async void OnKickPlayerClicked(string playerId)
        {
            KickPlayerResponse response =
                await Auth.AuthManager.Instance.KickPlayerAsync(
                    tableId,
                    playerId);

            if (response != null && response.Kicked)
            {
                Debug.Log("Player kicked successfully : " + playerId);

                if (playerItems.ContainsKey(playerId))
                {
                    Destroy(playerItems[playerId].gameObject);
                    playerItems.Remove(playerId);
                    await LoadKickedPlayers();
                }
            }
        }
        private void OnTableJoined(GameStateUpdatePayload state)
        {
            RefreshPlayers(state);
        }

        private void RefreshPlayers(GameStateUpdatePayload state)
        {
            if (state == null || state.Players == null)
                return;

            foreach (GamePlayer player in state.Players)
            {
                if (!playerItems.ContainsKey(player.Id))
                    continue;

                playerItems[player.Id].UpdateStack(player.Chips);
            }
        }
    }
}