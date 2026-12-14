using System;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using ClubPoker.Core;

/// <summary>
/// Admin ▸ Club Poster ▸ Add. Pick an image (NativeGallery), preview it, then Save — which
/// hands the base64 data URI back to the poster screen to upload. The screen-1 popup from
/// the prototype. (End Time has no backend, so it's optional/UI-only.)
/// </summary>
public class AdminPosterUploadPopupScript : MonoBehaviour
{
    private const long MaxFileBytes = 800 * 1024;   // "File Size < 800kb"

    [Header("Header")]
    public Button Close_Button;

    [Header("Upload area")]
    public Button UploadArea_Button;         // the dashed "Click to upload image" box
    public Image Preview_Image;               // sits over the placeholder; enabled once picked

    [Header("Submit")]
    public Button Save_Button;
    [Tooltip("Save button image once a poster is picked.")]
    public Sprite SaveActiveSprite;
    [Tooltip("Save button image before a poster is picked.")]
    public Sprite SaveInactiveSprite;

    [Header("Shared")]
    public AlertPopup AlertPopup;             // close-without-save confirm

    // Callback → (dataUri, filename, fileSize). The screen does the actual POST.
    private Action<string, string, long, string> _onSaved;

    private string _dataUri;
    private string _filename;
    private long _fileSize;
    private Texture2D _tex;
    private Sprite _sprite;

    public Button SelectDateButton;
    public AdminPosterDateSelectScript AdminPosterDateSelectScript;
    private bool _hasConfirmedDate = false;
    private DateTime _selectedDateTime;
    private string _expiresAtUtc;
    public TextMeshProUGUI DateTimeText;

    private void Start()
    {
        if (Close_Button != null)
            Close_Button.onClick.AddListener(OnCloseTap);

        if (UploadArea_Button != null)
            UploadArea_Button.onClick.AddListener(OnPickTap);

        if (Save_Button != null)
            Save_Button.onClick.AddListener(OnSaveTap);

        if (SelectDateButton != null)
            SelectDateButton.onClick.AddListener(SelectDateButtonOnTap);

        RefreshSaveButton();
    }

    private void SelectDateButtonOnTap()
    {
        if (AdminPosterDateSelectScript == null)
            return;

        AdminPosterDateSelectScript.Open(OnDateConfirmed);
    }
    private void OnDateConfirmed(DateTime selectedDate)
    {
        _selectedDateTime = selectedDate;
        _hasConfirmedDate = true;

       
        DateTime localDateTime =
            DateTime.SpecifyKind(
                selectedDate,
                DateTimeKind.Local
            );

        DateTime utcDateTime =
            localDateTime.ToUniversalTime();

      
        _expiresAtUtc =
            utcDateTime.ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"
            );

       
        if (DateTimeText != null)
        {
            DateTimeText.text =
                selectedDate.ToString(
                    "yyyy-MM-dd HH:mm"
                );
        }

        Debug.Log(
            $"Poster expiry local: {selectedDate:yyyy-MM-dd HH:mm}"
        );

        Debug.Log(
            $"Poster expiresAt UTC: {_expiresAtUtc}"
        );

        RefreshSaveButton();
    }

    /// Open, routing a successful Save to <paramref name="onSaved"/>.
    public void Open(
     Action<string, string, long, string> onSaved)
    {
        _onSaved = onSaved;

        ResetState();

        transform.SetAsLastSibling();

        gameObject.SetActive(true);
    }

    private void ResetState()
    {
        _dataUri = null;
        _filename = null;
        _fileSize = 0;

        _hasConfirmedDate = false;
        _selectedDateTime = default;
        _expiresAtUtc = null;

        FreeImage();

        if (Preview_Image != null)
        {
            Preview_Image.sprite = null;
            Preview_Image.enabled = false;
        }

      
        if (DateTimeText != null)
        {
            DateTimeText.text = Loc.Get("select");
        }

        RefreshSaveButton();
    }
    private void RefreshSaveButton()
    {
        if (Save_Button == null)
            return;

        // Live as soon as a poster is picked. A missing end time is reported on
        // tap (OnSaveTap) instead: a greyed-out button never said what was missing.
        bool hasPhoto = !string.IsNullOrEmpty(_dataUri);

        Save_Button.interactable = hasPhoto;

        Sprite sprite = hasPhoto ? SaveActiveSprite : SaveInactiveSprite;
        if (sprite != null && Save_Button.image != null)
            Save_Button.image.sprite = sprite;
    }
    private void OnPickTap()
    {
        NativeGallery.GetImageFromGallery(OnImagePicked, "Select Poster", "image/*");
    }

    private void OnImagePicked(string path)
    {
        if (string.IsNullOrEmpty(path)) return;   // cancelled

        // Load a downscaled copy (recommended height 960) instead of the raw multi-MB file,
        // so the base64 payload stays small. markTextureNonReadable:false → we can re-encode.
        FreeImage();
        _tex = NativeGallery.LoadImageAtPath(path, maxSize: 960, markTextureNonReadable: false);
        if (_tex == null)
        {
            Debug.LogError("[AdminPosterUploadPopupScript] LoadImageAtPath returned null");
            ShowToast(Loc.Get("image_load_failed"));
            return;
        }

        // Re-encode as JPG, dropping quality until it fits the size cap.
        byte[] jpg = _tex.EncodeToJPG(85);
        int quality = 85;
        while (jpg.Length > MaxFileBytes && quality > 30)
        {
            quality -= 15;
            jpg = _tex.EncodeToJPG(quality);
        }

        if (jpg.Length > MaxFileBytes)
        {
            Debug.LogWarning($"[AdminPosterUploadPopupScript] still {jpg.Length} bytes at q{quality}");
            ShowToast(Loc.Get("image_too_large"));
            FreeImage();
            return;
        }

        _dataUri  = ClubImageUtil.ToDataUri(jpg, "image/jpeg");
        _filename = Path.GetFileNameWithoutExtension(path) + ".jpg";
        _fileSize = jpg.Length;

        _sprite = ClubImageUtil.SpriteFromTexture(_tex);

        if (Preview_Image != null)
        {
            Preview_Image.gameObject.SetActive(true);
            Preview_Image.enabled = true;
            Preview_Image.color   = Color.white;      // ensure not left transparent
            Preview_Image.sprite  = _sprite;
            Debug.Log($"[AdminPosterUploadPopupScript] preview set {_tex.width}x{_tex.height}");
        }
        else
        {
            Debug.LogWarning("[AdminPosterUploadPopupScript] Preview_Image not assigned");
        }

        RefreshSaveButton();
    }

    private void OnSaveTap()
    {
        if (string.IsNullOrEmpty(_dataUri))
        {
            ShowToast(Loc.Get("select_image"));
            return;
        }

        if (!_hasConfirmedDate ||
            string.IsNullOrEmpty(_expiresAtUtc))
        {
            ShowToast(Loc.Get("select_date_time"));
            return;
        }

        var cb = _onSaved;

        string uri = _dataUri;
        string name = _filename;
        long size = _fileSize;
        string expiresAt = _expiresAtUtc;

        Close();

        cb?.Invoke(
            uri,
            name,
            size,
            expiresAt
        );
    }

    private void OnCloseTap()
    {
        // Picked but not saved → confirm.
        if (!string.IsNullOrEmpty(_dataUri) && AlertPopup != null)
        {
            AlertPopup.Show(Loc.Get("tips"), Loc.Get("confirm_discard_close"),
                showCancel: true, onConfirm: Close);
            return;
        }
        Close();
    }

    private void Close()
    {
        _onSaved = null;
        gameObject.SetActive(false);
    }

    private void OnDisable()
    {
        FreeImage();
    }

    private void FreeImage()
    {
        if (_sprite != null) { Destroy(_sprite); _sprite = null; }
        if (_tex    != null) { Destroy(_tex);    _tex = null; }
    }

    private void ShowToast(string message)
    {
        if (InformationPrefabScript.Instance != null)
            InformationPrefabScript.Instance.ShowMessage(message);
    }
}
