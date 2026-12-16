
using ClubPoker.Auth;
using ClubPoker.Core;
using ClubPoker.Networking;
using ClubPoker.Networking.Models;
using Cysharp.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

public class FriendTableScreenScript : MonoBehaviour
{
    public Button CloseButton;
    public Text FriendCount_Text;
    public Transform Friend_Content;
    public GameObject Friend_Prefab;
    public Transform FriendTable_Content;
    public GameObject FriendTablePrefab;
    public GameObject FriendTableMenuScreen;

    // My Tables
    public Transform MyTableContent;
    public GameObject MyTablePrefab;

    public Button AddfriendButton;
    public GameObject AddFriendScreen;

    [Serializable]
    public class JoinTableSelectedEvent : UnityEvent<string> { }

    [Header("Connect to your existing table entry flow")]
    public JoinTableSelectedEvent OnJoinTableSelected = new JoinTableSelectedEvent();

    public event Action<FriendTableData> OnTableSelected;
    public event Action<RemoveFriendResponse> OnFriendRemoved;

    public FriendTableData SelectedTable { get; private set; }

    private readonly List<Friendprefab> friends = new List<Friendprefab>();
    private readonly List<GameObject> tables = new List<GameObject>();
    private readonly List<GameObject> myTables = new List<GameObject>();

    private readonly HashSet<string> removingIds = new HashSet<string>();
    private readonly HashSet<string> deletingMyTableIds = new HashSet<string>();

    // Existing UI prefabs indexed by their API IDs.
    private readonly Dictionary<string, Friendprefab> friendRows =
        new Dictionary<string, Friendprefab>();

    private readonly Dictionary<string, global::FriendTablePrefab> friendTableRows =
        new Dictionary<string, global::FriendTablePrefab>();

    private readonly Dictionary<string, Mytableprefab> myTableRows =
        new Dictionary<string, Mytableprefab>();

    private int viewVersion;

    // True only when actual UI data has changed.
    private bool layoutDirty;

    // Tracks whether Friend Tables layout was already refreshed for this reload.
    private int friendTablesLayoutRefreshedVersion = -1;

    private void Awake()
    {
        if (CloseButton != null)
            CloseButton.onClick.AddListener(CloseButtonOnTap);

        if (AddfriendButton != null)
            AddfriendButton.onClick.AddListener(AddFriendOnTap);
    }

    void AddFriendOnTap()
    {
        if (AddFriendScreen != null)
            AddFriendScreen.SetActive(true);

        gameObject.SetActive(false);
    }

    private void OnEnable()
    {
        ClubSocketHandler.OnFriendsChanged -= OnSocketFriendsChanged;
        ClubSocketHandler.OnFriendsChanged += OnSocketFriendsChanged;

        if (SocketManager.Instance != null)
            SocketManager.Instance.On("friend:table_updated", OnFriendTableUpdated);

        Reload();
    }

    private void OnFriendTableUpdated(string json)
    {
        Reload();
    }

    private void OnDisable()
    {
        ClubSocketHandler.OnFriendsChanged -= OnSocketFriendsChanged;

        ++viewVersion;

        if (SocketManager.Instance != null)
            SocketManager.Instance.Off("friend:table_updated");
    }

    // --------------------------------------------------
    // RELOAD
    // --------------------------------------------------

    public void Reload()
    {
        if (!isActiveAndEnabled)
            return;

        int version = ++viewVersion;

        SelectedTable = null;

        // Do not clear existing prefabs.
        // Existing data will be compared with the new API response.
        layoutDirty = false;

        LoadAsync(version).Forget();
    }

    private bool IsCurrent(int version)
    {
        return this != null &&
               isActiveAndEnabled &&
               version == viewVersion;
    }

    private async UniTask LoadAsync(int version)
    {
        await UniTask.WhenAll(
            LoadFriendsAsync(version),
            LoadMyTablesAsync(version),
            LoadTablesAsync(version)
        );

        if (!IsCurrent(version))
            return;

        // Rebuild remaining lists only if something actually changed.
        // Friend Tables are refreshed as soon as their own API call completes.
        if (layoutDirty)
            await RefreshLayoutAsync(
                version,
                friendTablesLayoutRefreshedVersion == version);
    }

    // --------------------------------------------------
    // FRIENDS
    // --------------------------------------------------

    private async UniTask LoadFriendsAsync(int version)
    {
        try
        {
            await UniTask.Yield();

            if (!IsCurrent(version))
                return;

            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            if (Friend_Content == null ||
                Friend_Prefab == null ||
                Friend_Prefab.GetComponent<Friendprefab>() == null)
            {
                throw new InvalidOperationException(
                    "Assign Friend_Content and a prefab with Friendprefab.");
            }

            var manager = AuthManager.Instance;
            string sessionId = manager.Session?.Id;

            var response = await manager.GetFriendsAsync();

            if (!IsCurrent(version) || !IsSameSession(sessionId))
                return;

            var receivedIds = new HashSet<string>();

            if (response.Friends != null)
            {
                foreach (var data in response.Friends)
                {
                    if (data == null ||
                        string.IsNullOrWhiteSpace(data.FriendshipId) ||
                        !receivedIds.Add(data.FriendshipId))
                        continue;

                    // Existing friend found.
                    if (friendRows.TryGetValue(data.FriendshipId, out Friendprefab existing))
                    {
                        if (existing == null)
                        {
                            friendRows.Remove(data.FriendshipId);
                        }
                        else
                        {
                            var old = existing.Data;

                            bool changed =
                                old == null ||
                                old.Username != data.Username ||
                                old.Nickname != data.Nickname;

                            if (changed)
                            {
                                existing.SetData(data, RemoveFriendOnTap);
                                layoutDirty = true;
                            }

                            continue;
                        }
                    }

                    // New friend.
                    GameObject instance = Instantiate(
                        Friend_Prefab,
                        Friend_Content);

                    var row = instance.GetComponent<Friendprefab>();

                    if (row == null)
                    {
                        Destroy(instance);
                        continue;
                    }

                    row.SetData(data, RemoveFriendOnTap);
                    row.SetBusy(removingIds.Contains(data.FriendshipId));

                    instance.SetActive(true);

                    friends.Add(row);
                    friendRows[data.FriendshipId] = row;

                    layoutDirty = true;
                }
            }

            // Remove friends missing from the latest API response.
            var removeIds = new List<string>();

            foreach (var pair in friendRows)
            {
                if (!receivedIds.Contains(pair.Key))
                    removeIds.Add(pair.Key);
            }

            foreach (string id in removeIds)
            {
                if (friendRows.TryGetValue(id, out Friendprefab row) && row != null)
                {
                    friends.Remove(row);
                    Destroy(row.gameObject);
                }

                friendRows.Remove(id);
                layoutDirty = true;
            }

            string countText = Loc.Get(
                "friend.my_friends_count",
                ("count", receivedIds.Count.ToString(CultureInfo.InvariantCulture)));

            SetTextIfChanged(FriendCount_Text, countText);
        }
        catch (Exception e)
        {
            if (!IsCurrent(version))
                return;

            Debug.LogError("[Friends] Load failed: " + e.Message);

            // Keep old UI if API fails.
        }
    }

    // --------------------------------------------------
    // FRIEND TABLES
    // --------------------------------------------------

    private async UniTask LoadTablesAsync(int version)
    {
        bool tablesChanged = false;

        try
        {
            await UniTask.Yield();

            if (!IsCurrent(version))
                return;

            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            if (FriendTable_Content == null ||
                FriendTablePrefab == null ||
                FriendTablePrefab.GetComponent<global::FriendTablePrefab>() == null)
            {
                throw new InvalidOperationException(
                    "Assign FriendTable_Content and a prefab with FriendTablePrefab.");
            }

            var manager = AuthManager.Instance;
            string sessionId = manager.Session?.Id;

            var response = await manager.GetFriendTablesAsync();

            if (!IsCurrent(version) || !IsSameSession(sessionId))
                return;

            var receivedIds = new HashSet<string>();

            if (response.Tables != null)
            {
                foreach (var data in response.Tables)
                {
                    if (data == null ||
                        string.IsNullOrWhiteSpace(data.Id) ||
                        !receivedIds.Add(data.Id))
                        continue;

                    // Existing table found.
                    if (friendTableRows.TryGetValue(data.Id, out global::FriendTablePrefab existing))
                    {
                        if (existing == null)
                        {
                            friendTableRows.Remove(data.Id);
                        }
                        else
                        {
                            var old = existing.Data;

                            bool changed =
                                old == null ||
                                old.Name != data.Name ||
                                old.HostUsername != data.HostUsername ||
                                old.Variant != data.Variant ||
                                old.SmallBlind != data.SmallBlind ||
                                old.BigBlind != data.BigBlind ||
                                old.CurrentPlayers != data.CurrentPlayers ||
                                old.MaxPlayers != data.MaxPlayers ||
                                old.Status != data.Status;

                            if (changed)
                            {
                                existing.SetData(data, JoinTableOnTap);
                                layoutDirty = true;
                                tablesChanged = true;
                            }

                            continue;
                        }
                    }

                    // New table.
                    GameObject instance = Instantiate(
                        FriendTablePrefab,
                        FriendTable_Content);

                    var row = instance.GetComponent<global::FriendTablePrefab>();

                    if (row == null)
                    {
                        Destroy(instance);
                        continue;
                    }

                    row.SetData(data, JoinTableOnTap);
                    instance.SetActive(true);

                    tables.Add(instance);
                    friendTableRows[data.Id] = row;

                    layoutDirty = true;
                    tablesChanged = true;
                }
            }

            // Remove deleted tables.
            var removeIds = new List<string>();

            foreach (var pair in friendTableRows)
            {
                if (!receivedIds.Contains(pair.Key))
                    removeIds.Add(pair.Key);
            }

            foreach (string id in removeIds)
            {
                if (friendTableRows.TryGetValue(id, out global::FriendTablePrefab row) &&
                    row != null)
                {
                    tables.Remove(row.gameObject);
                    Destroy(row.gameObject);
                }

                friendTableRows.Remove(id);
                layoutDirty = true;
                tablesChanged = true;
            }

            // Refresh Friend Tables as soon as their API response is processed.
            // This does not wait for Friends or My Tables API calls to finish.
            if (tablesChanged && IsCurrent(version))
            {
                await RefreshContentLayoutAsync(FriendTable_Content, version);

                if (IsCurrent(version))
                    friendTablesLayoutRefreshedVersion = version;
            }
        }
        catch (Exception e)
        {
            if (!IsCurrent(version))
                return;

            Debug.LogError("[Friend Tables] Load failed: " + e.Message);

            // Keep old UI if API fails.
        }
    }

    // --------------------------------------------------
    // MY TABLES
    // --------------------------------------------------

    private async UniTask LoadMyTablesAsync(int version)
    {
        try
        {
            await UniTask.Yield();

            if (!IsCurrent(version))
                return;

            Debug.Log("[My Tables] Loading started");

            if (AuthManager.Instance == null)
            {
                Debug.LogError("[My Tables] AuthManager is NULL");
                return;
            }

            if (MyTableContent == null)
            {
                Debug.LogError("[My Tables] MyTableContent is NOT assigned in Inspector");
                return;
            }

            if (MyTablePrefab == null)
            {
                Debug.LogError("[My Tables] MyTablePrefab is NOT assigned in Inspector");
                return;
            }

            Debug.Log("[My Tables] Content Name: " + MyTableContent.name);
            Debug.Log("[My Tables] Content Active: " + MyTableContent.gameObject.activeInHierarchy);
            Debug.Log("[My Tables] Prefab Name: " + MyTablePrefab.name);

            var prefabComponent = MyTablePrefab.GetComponentInChildren<Mytableprefab>(true);

            if (prefabComponent == null)
            {
                Debug.LogError("[My Tables] Mytableprefab component missing in prefab!");
                return;
            }

            string sessionId = AuthManager.Instance.Session?.Id;

            var response = await AuthManager.Instance.GetMyLobbyTablesAsync();

            Debug.Log("[My Tables] Response null: " + (response == null));

            if (!IsCurrent(version) || !IsSameSession(sessionId))
                return;

            if (response == null)
            {
                Debug.LogError("[My Tables] Response is NULL");
                return;
            }

            if (response.Items == null)
            {
                Debug.LogError("[My Tables] Response.Data.Items is NULL");
                return;
            }

            var receivedIds = new HashSet<string>();

            foreach (var data in response.Items)
            {
                if (data == null)
                {
                    Debug.LogWarning("[My Tables] Item is NULL, skipping");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(data.Id))
                {
                    Debug.LogWarning("[My Tables] Table ID is empty, skipping");
                    continue;
                }

                if (!receivedIds.Add(data.Id))
                    continue;

                Debug.Log("[My Tables] Checking Table: " + data.Name + " | ID: " + data.Id);

                // Existing table found.
                if (myTableRows.TryGetValue(data.Id, out Mytableprefab existing))
                {
                    if (existing == null)
                    {
                        myTableRows.Remove(data.Id);
                    }
                    else
                    {
                        var old = existing.Data;

                        bool changed =
                            old == null ||
                            old.Name != data.Name ||
                            old.ShareCode != data.ShareCode ||
                            old.Variant != data.Variant ||
                            old.CurrentPlayers != data.CurrentPlayers ||
                            old.MaxPlayers != data.MaxPlayers ||
                            old.SmallBlind != data.SmallBlind ||
                            old.BigBlind != data.BigBlind;

                        if (changed)
                        {
                            existing.SetData(
                                data,
                                JoinMyTableOnTap,
                                DeleteMyTableOnTap
                            );

                            layoutDirty = true;

                            Debug.Log("[My Tables] Updated: " + data.Name);
                        }

                        continue;
                    }
                }

                // New table.
                GameObject instance = Instantiate(
                    MyTablePrefab,
                    MyTableContent,
                    false);

                instance.name = "MyTable_" + data.Name;

                var row = instance.GetComponentInChildren<Mytableprefab>(true);

                if (row == null)
                {
                    Debug.LogError("[My Tables] Mytableprefab component not found!");
                    Destroy(instance);
                    continue;
                }

                row.SetData(
                    data,
                    JoinMyTableOnTap,
                    DeleteMyTableOnTap
                );

                instance.SetActive(true);

                myTables.Add(instance);
                myTableRows[data.Id] = row;

                layoutDirty = true;

                Debug.Log("[My Tables] Created: " + data.Name);
            }

            // Remove tables missing from the latest response.
            var removeIds = new List<string>();

            foreach (var pair in myTableRows)
            {
                if (!receivedIds.Contains(pair.Key))
                    removeIds.Add(pair.Key);
            }

            foreach (string id in removeIds)
            {
                if (myTableRows.TryGetValue(id, out Mytableprefab row) && row != null)
                {
                    myTables.Remove(row.gameObject);
                    Destroy(row.gameObject);
                }

                myTableRows.Remove(id);
                layoutDirty = true;

                Debug.Log("[My Tables] Removed: " + id);
            }

            Debug.Log("[My Tables] Loading completed. Generated: " + myTables.Count);
        }
        catch (Exception e)
        {
            if (!IsCurrent(version))
                return;

            Debug.LogError("[My Tables] Load failed: " + e);

            // Keep old UI if API fails.
        }
    }

    // --------------------------------------------------
    // MY TABLE JOIN
    // --------------------------------------------------

    private void JoinMyTableOnTap(string tableId)
    {
        if (string.IsNullOrWhiteSpace(tableId))
            return;

        JoinMyTableAsync(tableId).Forget();
    }

    private async UniTaskVoid JoinMyTableAsync(string tableId)
    {
        try
        {
            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            int buyInAmount = 0;

            TableData tableData =
                await AuthManager.Instance.GetTableDetailAsync(tableId);

            if (tableData == null)
                return;

            buyInAmount = tableData.MinBuyIn;

            if (buyInAmount <= 0)
                throw new Exception("Invalid table buy-in amount.");

            await AuthManager.Instance.BuyInAndJoinAsync(
                tableId,
                buyInAmount
            );

            TableContext.EnterFromLobby(tableId, tableData);

            ClubPoker.Game.TableJoinHandler.Instance.JoinTable(tableId);
        }
        catch (Exception e)
        {
            Debug.LogError("[My Tables] Join failed: " + e);
        }
    }

    // --------------------------------------------------
    // MY TABLE DELETE
    // --------------------------------------------------

    private void DeleteMyTableOnTap(string tableId)
    {
        if (string.IsNullOrWhiteSpace(tableId))
            return;

        if (!deletingMyTableIds.Add(tableId))
            return;

        DeleteMyTableAsync(tableId).Forget();
    }

    private async UniTask DeleteMyTableAsync(string tableId)
    {
        string sessionId = AuthManager.Instance != null
            ? AuthManager.Instance.Session?.Id
            : null;

        try
        {
            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            var response =
                await AuthManager.Instance.DeleteMyLobbyTableAsync(tableId);

            if (this == null || !IsSameSession(sessionId))
                return;

            if (response != null)
            {
                if (isActiveAndEnabled)
                    Reload();
            }
            else
            {
                Debug.LogWarning("[My Tables] Delete API did not confirm deletion.");
            }
        }
        catch (Exception e)
        {
            Debug.LogError("[My Tables] Delete failed: " + e);
        }
        finally
        {
            if (this != null)
                deletingMyTableIds.Remove(tableId);
        }
    }

    // --------------------------------------------------
    // REMOVE FRIEND
    // --------------------------------------------------

    private void RemoveFriendOnTap(Friendprefab row)
    {
        if (row == null ||
            row.Data == null ||
            string.IsNullOrWhiteSpace(row.Data.FriendshipId) ||
            !removingIds.Add(row.Data.FriendshipId))
            return;

        row.SetBusy(true);

        RemoveFriendAsync(row.Data.FriendshipId).Forget();
    }

    private async UniTask RemoveFriendAsync(string friendshipId)
    {
        RemoveFriendResponse response = null;

        string sessionId = AuthManager.Instance != null
            ? AuthManager.Instance.Session?.Id
            : null;

        try
        {
            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            response = await AuthManager.Instance.RemoveFriendAsync(friendshipId);
        }
        catch (Exception e)
        {
            Debug.LogError("[Friends] Remove failed: " + e.Message);
        }
        finally
        {
            if (this != null)
            {
                removingIds.Remove(friendshipId);

                foreach (var row in friends)
                {
                    if (row != null && row.Data != null)
                        row.SetBusy(removingIds.Contains(row.Data.FriendshipId));
                }
            }
        }

        if (this == null ||
            response == null ||
            !IsSameSession(sessionId))
            return;

        if (isActiveAndEnabled)
            Reload();

        OnFriendRemoved?.Invoke(response);
    }

    // --------------------------------------------------
    // FRIEND TABLE JOIN
    // --------------------------------------------------

    private void JoinTableOnTap(FriendTableData data)
    {
        if (data == null || string.IsNullOrWhiteSpace(data.Id))
            return;

        SelectedTable = data;

        OnTableSelected?.Invoke(data);
        OnJoinTableSelected?.Invoke(data.Id);

        JoinTableAsync(data).Forget();
    }

    private async UniTaskVoid JoinTableAsync(FriendTableData data)
    {
        try
        {
            if (AuthManager.Instance == null)
                throw new InvalidOperationException("AuthManager is not ready.");

            int buyInAmount = data.MinBuyIn;

            TableData tableData =
                await AuthManager.Instance.GetTableDetailAsync(data.Id);

            if (tableData == null)
                throw new Exception("Table details not found.");

            if (buyInAmount <= 0)
                buyInAmount = tableData.MinBuyIn;

            await AuthManager.Instance.BuyInAndJoinAsync(
                data.Id,
                buyInAmount
            );

            TableContext.EnterFromLobby(data.Id, tableData);

            ClubPoker.Game.TableJoinHandler.Instance.JoinTable(data.Id);
        }
        catch (Exception e)
        {
            Debug.LogError("Host join failed: " + e);
        }
        finally
        {
        }
    }

    // --------------------------------------------------
    // SCREEN BUTTONS
    // --------------------------------------------------

    private void CloseButtonOnTap()
    {
        if (FriendTableMenuScreen != null)
            FriendTableMenuScreen.SetActive(true);

        gameObject.SetActive(false);
    }

    // --------------------------------------------------
    // SESSION CHECK
    // --------------------------------------------------

    private static bool IsSameSession(string id)
    {
        return AuthManager.Instance != null &&
               string.Equals(
                   AuthManager.Instance.Session?.Id,
                   id,
                   StringComparison.Ordinal
               );
    }

    // --------------------------------------------------
    // LAYOUT REFRESH
    // --------------------------------------------------

    private async UniTask RefreshContentLayoutAsync(Transform content, int version)
    {
        await UniTask.NextFrame();

        if (!IsCurrent(version))
            return;

        if (content == null || !content.gameObject.activeInHierarchy)
            return;

        Canvas.ForceUpdateCanvases();
        Rebuild(content);
        Canvas.ForceUpdateCanvases();
    }

    private async UniTask RefreshLayoutAsync(
        int version,
        bool skipFriendTables = false)
    {
        await UniTask.NextFrame();

        if (!IsCurrent(version))
            return;

        Canvas.ForceUpdateCanvases();

        Rebuild(Friend_Content);

        if (!skipFriendTables)
            Rebuild(FriendTable_Content);

        Rebuild(MyTableContent);

        Canvas.ForceUpdateCanvases();

        layoutDirty = false;
    }

    private static void Rebuild(Transform content)
    {
        if (content == null || !content.gameObject.activeInHierarchy)
            return;

        var rects = content.GetComponentsInChildren<RectTransform>(false);

        for (int i = rects.Length - 1; i >= 0; i--)
            LayoutRebuilder.ForceRebuildLayoutImmediate(rects[i]);

        Transform parent = content.parent;

        while (parent != null)
        {
            if (parent is RectTransform rect)
                LayoutRebuilder.ForceRebuildLayoutImmediate(rect);

            if (parent.GetComponent<Canvas>() != null)
                break;

            parent = parent.parent;
        }
    }

    // --------------------------------------------------
    // CLEAR LISTS
    // --------------------------------------------------

    private void ClearFriends()
    {
        foreach (var row in friends)
        {
            if (row == null)
                continue;

            row.gameObject.SetActive(false);
            Destroy(row.gameObject);
        }

        friends.Clear();
        friendRows.Clear();
    }

    private void ClearTables()
    {
        foreach (var row in tables)
        {
            if (row == null)
                continue;

            row.SetActive(false);
            Destroy(row);
        }

        tables.Clear();
        friendTableRows.Clear();
    }

    private void ClearMyTables()
    {
        foreach (var row in myTables)
        {
            if (row == null)
                continue;

            row.SetActive(false);
            Destroy(row);
        }

        myTables.Clear();
        myTableRows.Clear();
    }

    // --------------------------------------------------
    // COMMON HELPERS
    // --------------------------------------------------

    private static void SetText(Text target, string value)
    {
        if (target == null)
            return;

        target.supportRichText = false;
        target.text = value;
    }

    private static void SetTextIfChanged(Text target, string value)
    {
        if (target == null || target.text == value)
            return;

        SetText(target, value);
    }

    private static void SetMessage(Text target, string value)
    {
        SetText(target, value);

        if (target != null)
            target.gameObject.SetActive(!string.IsNullOrEmpty(value));
    }

    private static void SetActive(GameObject target, bool value)
    {
        if (target != null)
            target.SetActive(value);
    }

    // --------------------------------------------------
    // SOCKET EVENTS
    // --------------------------------------------------

    private void OnSocketFriendsChanged()
    {
        if (isActiveAndEnabled)
            Reload();
    }

    // --------------------------------------------------
    // DESTROY
    // --------------------------------------------------

    private void OnDestroy()
    {
        ClubSocketHandler.OnFriendsChanged -= OnSocketFriendsChanged;

        if (CloseButton != null)
            CloseButton.onClick.RemoveListener(CloseButtonOnTap);

        if (AddfriendButton != null)
            AddfriendButton.onClick.RemoveListener(AddFriendOnTap);
    }
}
