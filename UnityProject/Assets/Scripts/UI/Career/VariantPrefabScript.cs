
using System;
using UnityEngine;
using UnityEngine.UI;

public class VariantPrefabScript : MonoBehaviour
{
    public Button VariantButton;
    public Text VariantText;

    public Sprite SelectButtonSprite;
    public Sprite UnSelectButtonSprite;

    private string variantValue;
    private Action<string, string> selectCallback;
    public GameObject TickMark;
    public string VariantValue => variantValue;

    public void SetData(
        string displayName,
        string value,
        Action<string, string> callback)
    {
        variantValue = value;
        selectCallback = callback;

        if (VariantText != null)
            VariantText.text = displayName;

        if (VariantButton != null)
        {
            VariantButton.onClick.RemoveListener(OnVariantButtonTap);
            VariantButton.onClick.AddListener(OnVariantButtonTap);
        }

        SetSelected(false);
    }

    public void SetSelected(bool selected)
    {
        //VariantButton.image.sprite = UnSelectButtonSprite;
       // if (VariantButton == null)
        //    return;

        /*if (VariantButton.image != null)
        {
            VariantButton.image.sprite = selected
                ? SelectButtonSprite
                : UnSelectButtonSprite;
        }*/
        TickMark.SetActive(selected);
    }

    public void SetInteractable(bool interactable)
    {
        if (VariantButton == null)
        {
            Debug.LogError("VariantButton is not assigned on " + gameObject.name);
            return;
        }

        VariantButton.gameObject.SetActive(interactable);
    }

    private void OnVariantButtonTap()
    {
        if (VariantButton != null && !VariantButton.interactable)
            return;

        selectCallback?.Invoke(
            VariantText != null ? VariantText.text : variantValue,
            variantValue
        );
    }

    private void OnDestroy()
    {
        if (VariantButton != null)
            VariantButton.onClick.RemoveListener(OnVariantButtonTap);
    }
}
