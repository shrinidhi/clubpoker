using ClubPoker.Auth;
using ClubPoker.Core;
using ClubPoker.Networking.Models;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ClubPoker.UI
{
    /// <summary>
    /// Self-exclusion = delete the account for good. Confirm stays faded and dead
    /// until the player types their own User ID exactly (and, for a username
    /// account, their password); confirming deletes the account, shows a success
    /// toast, closes the popup, wipes what is saved on this device and lands on
    /// Login.
    ///
    /// Confirm runs the server's two steps back to back:
    /// 1. Re-verify identity — the password for a username account, or the same
    ///    Google / Facebook / Apple sign-in again for a social one → a short-lived
    ///    verificationToken.
    /// 2. Self-exclude with that token.
    /// Both are refused (V011) while the player is in any club, so that is checked
    /// when the popup opens and Confirm stays locked with a message.
    ///
    /// An account the server hasn't given a User ID yet shows only its name, and
    /// confirms by typing that name instead, so it can still be deleted.
    /// </summary>
    public class SelfExclusionPopup : AccountPopup
    {
        private const float LOCKED_ALPHA = 0.5f;

        [Header("Re-verification")]
        [Tooltip("Password row — shown only for username + password accounts.")]
        [SerializeField] private GameObject passwordGroup;
        [SerializeField] private TMP_InputField passwordInput;
        [Tooltip("Optional: line telling a social account it will be asked to sign in again.")]
        [SerializeField] private TextMeshProUGUI socialVerifyText;

        [Header("Club gate")]
        [Tooltip("Shown instead of the inputs while the player is still in a club — " +
                 "self-exclusion is refused until they leave every one.")]
        [SerializeField] private TextMeshProUGUI clubGateText;
        [Tooltip("Optional: parent of the User ID and password rows, hidden while the " +
                 "player is in a club (or the check is still loading). If empty, the " +
                 "User ID field, its label and the password row are hidden one by one.")]
        [SerializeField] private GameObject inputsGroup;

        private enum ClubCheck { Checking, InClub, Clear }
        private ClubCheck _clubCheck = ClubCheck.Checking;

        [Header("Account being deleted")]
        [SerializeField] private Image avatarImage;
        [SerializeField] private AvtarSO avatars;
        [SerializeField] private TextMeshProUGUI userNameText;
        [SerializeField] private TextMeshProUGUI userIdText;
        [SerializeField] private TextMeshProUGUI diamondsText;

        [Header("Confirmation")]
        [Tooltip("The 'Enter User ID' label — reads 'Enter Name' for an account without a User ID.")]
        [SerializeField] private LocalizedText userIdLabel;
        [SerializeField] private TMP_InputField userIdInput;
        [SerializeField] private Button cancelButton;
        [SerializeField] private Button confirmButton;
        [SerializeField] private CanvasGroup confirmGroup;

        private int _designLimit;   // the field's character limit as set in the prefab
        private string _expected;   // what the player has to type: User ID, else the name shown

        protected override void Awake()
        {
            base.Awake();
            _designLimit = userIdInput.characterLimit;
            cancelButton.onClick.AddListener(Hide);
            confirmButton.onClick.AddListener(() => ConfirmAsync().Forget());
            userIdInput.onValueChanged.AddListener(_ => RefreshConfirm());

            if (passwordInput != null)
                passwordInput.onValueChanged.AddListener(_ => RefreshConfirm());
        }

        protected override void OnShown()
        {
            UserSession session = AuthManager.Instance.Session;

            if (diamondsText != null) diamondsText.text = "-";
            SetAvatar(session.Avatar);
            LoadDiamondsAsync().Forget();

            userIdInput.text = string.Empty;
            if (passwordInput != null) passwordInput.text = string.Empty;
            cancelButton.interactable = true;

            // Answer at once from the club count the home screen already fetched, then
            // confirm with the server below. Only with no count at all do the inputs
            // wait hidden, so a player in a club never sees them flash up and vanish.
            _clubCheck = ClubCheck.Checking;
            if (clubGateText != null) clubGateText.gameObject.SetActive(false);

            int? knownClubs = AuthManager.Instance.LastKnownClubCount;
            if (knownClubs.HasValue)
                SetInClub(knownClubs.Value > 0);
            else
                ApplyInputsVisibility();

            CheckClubsAsync().Forget();

            ApplyIdentity();

            // User ID, nickname and the sign-in provider come with the full
            // profile, which may not be loaded yet.
            if (!session.HasFullProfile || string.IsNullOrEmpty(session.PlayerCode))
                LoadProfileAsync().Forget();
        }

        // The inputs only make sense once we know the player isn't in a club: while
        // in one (or still checking) only the club message is shown. Reopening the
        // popup after leaving every club checks again and brings them back.
        private bool InputsAvailable => _clubCheck == ClubCheck.Clear;

        private void ApplyInputsVisibility()
        {
            bool show = InputsAvailable;

            if (inputsGroup != null)
            {
                inputsGroup.SetActive(show);
            }
            else
            {
                userIdInput.gameObject.SetActive(show);
                if (userIdLabel != null) userIdLabel.gameObject.SetActive(show);
            }

            ApplyVerifyMode();      // social line
            UpdatePasswordRow();    // password row
        }

        private async UniTaskVoid CheckClubsAsync()
        {
            bool inClub = await AuthManager.Instance.IsInAnyClubAsync();

            if (this == null || !gameObject.activeSelf) return;

            // Already showing this from the remembered count — nothing to redraw
            // (and no second toast).
            ClubCheck fresh = inClub ? ClubCheck.InClub : ClubCheck.Clear;
            if (fresh == _clubCheck) return;

            SetInClub(inClub);
        }

        /// <param name="toastIfNoLabel">False when the caller shows the message itself
        /// (a V011 answer), so it isn't toasted twice.</param>
        private void SetInClub(bool inClub, bool toastIfNoLabel = true)
        {
            _clubCheck = inClub ? ClubCheck.InClub : ClubCheck.Clear;

            ApplyInputsVisibility();

            if (clubGateText != null)
            {
                clubGateText.gameObject.SetActive(inClub);
                if (inClub) clubGateText.text = Loc.Get("selfex.in_club");
            }
            else if (inClub && toastIfNoLabel)
            {
                // No label in this layout: say it once as a toast, or Confirm would
                // just sit greyed out with no reason given.
                ToastEvents.Show(Loc.Get("selfex.in_club"));
            }

            RefreshConfirm();
        }

        // Username + password accounts re-verify with the password; social ones by
        // signing in with the same provider again. Unknown until the profile is
        // loaded (an app restart keeps no provider), so neither is shown before.
        private bool IdentityKnown =>
            AuthManager.Instance.Session.HasFullProfile ||
            AuthManager.Instance.AccountSocialProvider != null;

        private bool NeedsPassword =>
            IdentityKnown && AuthManager.Instance.AccountSocialProvider == null;

        private void ApplyVerifyMode()
        {
            SocialProvider? provider = AuthManager.Instance.AccountSocialProvider;

            // The password row is revealed in RefreshConfirm, once the User ID matches.

            if (socialVerifyText != null)
            {
                socialVerifyText.gameObject.SetActive(provider != null && InputsAvailable);
                if (provider != null)
                    socialVerifyText.text = Loc.Get("selfex.social_verify",
                        ("provider", provider.Value.ToString()));
            }
        }

        private void ApplyIdentity()
        {
            UserSession session = AuthManager.Instance.Session;
            bool hasId = !string.IsNullOrEmpty(session.PlayerCode);

            // Nickname once set, username until then — the name the main screen shows.
            string displayName = session.DisplayName;
            if (userNameText != null) userNameText.text = displayName;

            _expected = (hasId ? session.PlayerCode : displayName)?.Trim();

            // No ID: the ID line is hidden and the name above is what gets typed.
            if (userIdText != null)
            {
                userIdText.gameObject.SetActive(hasId);
                userIdText.text = hasId ? session.PlayerCode : string.Empty;
            }

            // The field is digits-only in the prefab, which suits a numeric ID but
            // would block typing a name.
            bool digitsOnly = hasId && long.TryParse(_expected, out _);
            var contentType = digitsOnly
                ? TMP_InputField.ContentType.IntegerNumber
                : TMP_InputField.ContentType.Standard;

            if (userIdInput.contentType != contentType)
            {
                userIdInput.contentType = contentType;
                userIdInput.ForceLabelUpdate();
            }

            // Same for the prefab's character limit (0 = none): never shorter than
            // what has to be typed.
            int needed = _expected?.Length ?? 0;
            userIdInput.characterLimit = _designLimit > 0 && _designLimit < needed ? needed : _designLimit;

            if (userIdLabel != null) userIdLabel.Key = hasId ? "account.enter_user_id" : "account.enter_name";

            ApplyVerifyMode();
            RefreshConfirm();
        }

        private async UniTaskVoid LoadProfileAsync()
        {
            await AuthManager.Instance.GetPlayerProfileAsync();   // fills the session

            if (this != null && gameObject.activeSelf && !Busy)
                ApplyIdentity();
        }

        private void SetAvatar(string avatarName)
        {
            if (avatarImage == null || avatars == null) return;

            AvtarData match = avatars.AvtarBadges.Find(a => a.AvtarName == avatarName);
            if (match != null) avatarImage.sprite = match.AvtarImage;
        }

        private async UniTaskVoid LoadDiamondsAsync()
        {
            DiamondData diamonds = await AuthManager.Instance.GetDiamondsAsync();

            if (this != null && diamonds != null && diamondsText != null)
                diamondsText.text = diamonds.Balance.ToString("N0");
        }

        private bool IdMatches() =>
            !string.IsNullOrEmpty(_expected) && userIdInput.text.Trim() == _expected;

        private CanvasGroup _passwordGroupFade;
        private bool _passwordUnlocked;

        /// <summary>
        /// Username accounts: the password row is always there (hiding it left a
        /// hole in the popup) but faded and dead until the User ID typed matches —
        /// first "this is my account", then "prove it". Locked again if the ID is
        /// edited away or the player is still in a club. Focus jumps into the
        /// password the moment it unlocks. Social accounts have no password row.
        /// </summary>
        private void UpdatePasswordRow()
        {
            if (passwordGroup == null) return;

            bool show = NeedsPassword && InputsAvailable;
            if (passwordGroup.activeSelf != show)
                passwordGroup.SetActive(show);

            if (!show) return;

            if (_passwordGroupFade == null)
            {
                _passwordGroupFade = passwordGroup.GetComponent<CanvasGroup>();
                if (_passwordGroupFade == null)
                    _passwordGroupFade = passwordGroup.AddComponent<CanvasGroup>();
            }

            bool unlocked = IdMatches() && _clubCheck != ClubCheck.InClub && !Busy;

            _passwordGroupFade.alpha = unlocked ? 1f : LOCKED_ALPHA;
            _passwordGroupFade.interactable = unlocked;
            _passwordGroupFade.blocksRaycasts = unlocked;

            if (unlocked && !_passwordUnlocked && passwordInput != null)
                passwordInput.ActivateInputField();

            _passwordUnlocked = unlocked;
        }

        private bool PasswordReady() =>
            !NeedsPassword || (passwordInput != null && !string.IsNullOrEmpty(passwordInput.text));

        private bool CanConfirm() =>
            !Busy && IdMatches() && IdentityKnown && PasswordReady() &&
            _clubCheck == ClubCheck.Clear;

        private void RefreshConfirm()
        {
            UpdatePasswordRow();

            bool ready = CanConfirm();

            confirmButton.interactable = ready;
            if (confirmGroup != null) confirmGroup.alpha = ready ? 1f : LOCKED_ALPHA;
        }

        private async UniTaskVoid ConfirmAsync()
        {
            if (!CanConfirm()) return;

            Busy = true;
            cancelButton.interactable = false;
            RefreshConfirm();

            // Step 1: prove it's really the player.
            SocialProvider? provider = AuthManager.Instance.AccountSocialProvider;
            SelfExclusionVerifyResult verified = provider != null
                ? await AuthManager.Instance.VerifySelfExclusionWithProviderAsync(provider.Value)
                : await AuthManager.Instance.VerifySelfExclusionWithPasswordAsync(passwordInput.text);

            if (this == null) return;

            if (!verified.Success)
            {
                Fail(verified.ErrorCode, verified.ErrorMessage);
                return;
            }

            // Step 2: exclude, straight away — the token only lives a few minutes.
            AuthResult result = await AuthManager.Instance.SelfExcludeAsync(verified.VerificationToken);

            if (result.Success)
            {
                SucceedAndExitAsync(Loc.Get("msg.account_deleted"),
                    AuthManager.Instance.CompleteSelfExclusion).Forget();
                return;
            }

            if (this == null) return;

            Fail(result.ErrorCode, result.ErrorMessage);
        }

        private void Fail(string code, string serverMessage)
        {
            // Already excluded (V008): the account is gone either way — finish the
            // same way a success does: log out and wipe this device.
            if (code == "V008")
            {
                SucceedAndExitAsync(Loc.Get("selfex.already_excluded"),
                    AuthManager.Instance.CompleteSelfExclusion).Forget();
                return;
            }

            Busy = false;
            cancelButton.interactable = true;

            // Closed the provider's sign-in: their choice, nothing to say.
            if (code == "CANCELLED")
            {
                RefreshConfirm();
                return;
            }

            string message;
            switch (code)
            {
                case "V011":   // still in a club
                    message = Loc.Get("selfex.in_club");
                    SetInClub(true, toastIfNoLabel: false);
                    break;
                case "A008":   // wrong password
                    message = Loc.Get("incorrect_password");
                    if (passwordInput != null) passwordInput.text = string.Empty;
                    break;
                case "A010":   // provider sign-in failed
                    message = Loc.Get("selfex.provider_failed");
                    break;
                case "A011":   // provider not configured on the server
                    message = Loc.Get("selfex.provider_unavailable");
                    break;
                case "A014":   // different provider or a different account
                    message = Loc.Get("selfex.wrong_account");
                    break;
                case "A002":   // verification expired — the next Confirm starts again
                    message = Loc.Get("selfex.verify_expired");
                    break;
                default:
                    message = Loc.Error(code, serverMessage);
                    break;
            }

            RefreshConfirm();
            ToastEvents.Show(message);
        }
    }
}
