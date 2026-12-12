
using System;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Networking.Models;

public class Friendprefab : MonoBehaviour
{
    public Text FriendName;
    public Button RemoveButton;
    public Text NickName;

    public FriendListItemData Data { get; private set; }

    private Action<Friendprefab> onRemove;
    private bool busy;

    private void Awake()
    {
        if (RemoveButton != null)
            RemoveButton.onClick.AddListener(RemoveButtonOnTap);
    }

    public void SetData(
        FriendListItemData data,
        Action<Friendprefab> callback)
    {
        Data = data;
        onRemove = callback;

        if (FriendName != null)
        {
            FriendName.supportRichText = false;
            FriendName.text = data != null ? data.Username : "";
        }

        if (NickName != null)
        {
            NickName.supportRichText = false;
            NickName.text = data != null ? "@" + data.Nickname : "";
        }

        UpdateControls();
    }

    public void SetBusy(bool value)
    {
        busy = value;
        UpdateControls();
    }

    private void UpdateControls()
    {
        if (RemoveButton != null)
        {
            RemoveButton.interactable =
                !busy &&
                Data != null &&
                !string.IsNullOrWhiteSpace(Data.FriendshipId) &&
                onRemove != null;
        }
    }

    private void RemoveButtonOnTap()
    {
        if (!busy && Data != null)
            onRemove?.Invoke(this);
    }

    private void OnDestroy()
    {
        if (RemoveButton != null)
            RemoveButton.onClick.RemoveListener(RemoveButtonOnTap);
    }
}
