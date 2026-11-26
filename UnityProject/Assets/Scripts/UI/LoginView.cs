
using System.Collections;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using DG.Tweening;
using Cysharp.Threading.Tasks;
using ClubPoker.Auth;
using ClubPoker.Core;

namespace ClubPoker.UI
{
    public class LoginView : MonoBehaviour
    {
        #region Serialized Fields

        [Header("Background")]
        [SerializeField] private RectTransform backgroundImage;

        [Header("Input Fields")]
        [SerializeField] private TMP_InputField emailInput;
        [SerializeField] private TMP_InputField passwordInput;

        [Header("Password Toggle")]
        [SerializeField] private Button showHideButton;
        [SerializeField] private Image  showHideIcon;
        [SerializeField] private Sprite showIcon;
        [SerializeField] private Sprite hideIcon;

        [Header("Error Display")]
        [SerializeField] private TextMeshProUGUI passwordErrorText;

        [Header("Buttons")]
        [SerializeField] private Button loginButton;
        [SerializeField] private Button guestButton;
        [SerializeField] private Button registerButton;

        [Header("Social Login")]
        [SerializeField] private Button googleButton;
        [SerializeField] private Button facebookButton;
        [Tooltip("Shown on iOS builds only (App Store requires it next to Google/Facebook).")]
        [SerializeField] private Button appleButton;

        [Header("Forgot Password")]
        [SerializeField] private Button             forgotPasswordButton;
        [SerializeField] private ForgotPasswordView forgotPasswordView;

        [Header("Language")]
        [SerializeField] private Button        languageButton;
        [SerializeField] private LanguagePopup languagePopup;

        [Header("Remember Me")]
        [SerializeField] private Toggle rememberMeToggle;

        [Header("Lockout")]
        [SerializeField] private GameObject lockoutPanel;
        [SerializeField] private TextMeshProUGUI lockoutText;

        [Header("Version Info")]
        [SerializeField] private TextMeshProUGUI versionText;

        [Header("Loading")]
        [SerializeField] private GameObject loadingOverlay;


        #endregion

        #region Constants

        private const float ERROR_SHAKE_DURATION = 0.4f;
        private const float ERROR_SHAKE_STRENGTH  = 12f;
        private const int   ERROR_SHAKE_VIBRATO   = 20;
        private const float ERROR_VISIBLE_SECONDS = 4f;

        #endregion

        #region Private Fields

        private Coroutine _lockoutCoroutine;
        private Coroutine _errorHideCoroutine;
        private bool _isPasswordVisible = false;
        private bool _passwordPrefilled = false;

        #endregion

        #region Unity Lifecycle

        private void Start()
        {
            ResetView();
            BindButtons();
            UpdateVersionText();
            Loc.OnLanguageChanged += UpdateVersionText;
            PrefillRememberedLogin();
            ShowLogoutReasonAsync().Forget();

            // AnimateBackground();
        }

        // Logged out by the server (another device, password reset): say why. One
        // frame late so the scene's toast has finished its own Start first.
        private async UniTaskVoid ShowLogoutReasonAsync()
        {
            await UniTask.DelayFrame(1);

            string message = AuthManager.Instance != null
                ? AuthManager.Instance.TakePendingLoginMessage()
                : null;

            if (this != null && !string.IsNullOrEmpty(message))
                ShowGeneralError(message);
        }

        // Session expired or logged out after a Remember Password login: fill the
        // email or username and the masked password. Not focused — that would pop
        // the keyboard the moment the screen opens. (A still-valid session never
        // gets here; Splash goes straight to the menu.)
        private void PrefillRememberedLogin()
        {
            string login = AuthManager.Instance != null ? AuthManager.Instance.RememberedLogin : null;
            if (string.IsNullOrEmpty(login)) return;

            emailInput.SetTextWithoutNotify(login);
            rememberMeToggle.isOn = true;

            string password = AuthManager.Instance.RememberedPassword;
            if (string.IsNullOrEmpty(password)) return;

            passwordInput.SetTextWithoutNotify(password);
            _passwordPrefilled = true;
        }

        // A saved password belongs to the saved login: another account starts blank.
        private void OnEmailEdited()
        {
            ClearErrors();

            if (_passwordPrefilled)
                passwordInput.text = string.Empty;
        }

        private void OnPasswordEdited(string text)
        {
            ClearErrors();

            // Cleared out → whatever is typed next is the player's own, so changing
            // the login shouldn't wipe it.
            if (string.IsNullOrEmpty(text))
                _passwordPrefilled = false;
        }

        private void OnDestroy()
        {
            Loc.OnLanguageChanged -= UpdateVersionText;

            if (_lockoutCoroutine != null)
                StopCoroutine(_lockoutCoroutine);
        }

        #endregion

        // No keyboard push on Login: the form stays put while typing (client request).


        #region Setup

        private void BindButtons()
        {
            loginButton.onClick.AddListener(OnLoginClicked);
            guestButton.onClick.AddListener(OnGuestClicked);
            registerButton.onClick.AddListener(OnRegisterClicked);
            showHideButton.onClick.AddListener(OnShowHideClicked);
            forgotPasswordButton.onClick.AddListener(OnForgotPasswordClicked);
            googleButton.onClick.AddListener(() => OnSocialClicked(SocialProvider.Google));
            facebookButton.onClick.AddListener(() => OnSocialClicked(SocialProvider.Facebook));
            appleButton.onClick.AddListener(() => OnSocialClicked(SocialProvider.Apple));

            if (languageButton != null && languagePopup != null)
                languageButton.onClick.AddListener(languagePopup.Show);

            // Sign in with Apple is iOS only. Checks the build target, so it
            // also shows in the Editor while the target is iOS.
#if UNITY_IOS
            appleButton.gameObject.SetActive(true);
#else
            appleButton.gameObject.SetActive(false);
#endif

            // Clear errors as the user types
            emailInput.onValueChanged.AddListener(_ => OnEmailEdited());
            passwordInput.onValueChanged.AddListener(OnPasswordEdited);

            // Enter / keyboard Done: email → password → log in.
            emailInput.onSubmit.AddListener(_ => FocusField(passwordInput));
            passwordInput.onSubmit.AddListener(_ =>
            {
                // Respects loading / lockout, which disable the button.
                if (loginButton.interactable) OnLoginClicked();
            });
        }

        private static void FocusField(TMP_InputField field)
        {
            field.Select();
            field.ActivateInputField();
        }

        private void ResetView()
        {
            ClearErrors();
            SetLoading(false);
            lockoutPanel.SetActive(false);
            emailInput.text    = string.Empty;
            passwordInput.text = string.Empty;

            _isPasswordVisible  = false;
            showHideIcon.sprite = hideIcon;
            passwordInput.contentType = TMP_InputField.ContentType.Password;
        }

        private void AnimateBackground()
        {
            // Start slightly zoomed in
            backgroundImage.localScale = Vector3.one * 1.05f;

            // Slowly zoom in further while panning slightly
            backgroundImage
                .DOScale(1.12f, 8f)
                .SetEase(Ease.InOutSine)
                .SetLoops(-1, LoopType.Yoyo);

            backgroundImage
                .DOAnchorPos(new Vector2(20f, 15f), 8f)
                .SetEase(Ease.InOutSine)
                .SetLoops(-1, LoopType.Yoyo);
        }
        #endregion

        private void UpdateVersionText()
        {
            versionText.text = Loc.Get("version", ("version", Application.version));
        }
        #region Button Handlers

        private async void OnLoginClicked()
        {
            if (!ValidateInputs()) return;

            SetLoading(true);
            ClearErrors();

            LoginResult result = await AuthManager.Instance.LoginAsync(
                emailInput.text.Trim(),
                passwordInput.text,
                rememberMeToggle.isOn);

            SetLoading(false);

            if (result.Success)
            {
                GameSceneManager.Instance.LoadScene("Scene_MainMenu");
                return;
            }

            HandleLoginError(result);
        }

        private async void OnGuestClicked()
        {
            SetLoading(true);

            AuthResult result = await AuthManager.Instance.LoginAsGuestAsync();

            SetLoading(false);

            if (result.Success)
            {
                GameSceneManager.Instance.LoadScene("Scene_MainMenu");
                return;
            }

            ShowGeneralError(Loc.Error(result.ErrorCode, result.ErrorMessage));
        }

        private async void OnSocialClicked(SocialProvider provider)
        {
            SetLoading(true);
            ClearErrors();

            LoginResult result = await AuthManager.Instance.SocialLoginAsync(provider);

            SetLoading(false);

            if (result.Success)
            {
                // No nickname prompt for social sign-ups (unlike Register): the
                // server names the player from their Google / Facebook / Apple name.
                GameSceneManager.Instance.LoadScene("Scene_MainMenu");
                return;
            }

            // Player closed Google / Facebook's own screen — nothing to report.
            if (result.ErrorCode == "CANCELLED") return;

            ShowGeneralError(Loc.Error(result.ErrorCode, result.ErrorMessage));
        }

        private void OnRegisterClicked()
        {
            GameSceneManager.Instance.LoadSceneWithFade("Scene_Register");
        }

        private void OnForgotPasswordClicked()
        {
            ClearErrors();

            // Carry over whatever email was typed; after a reset, fill in the
            // email the code went to so the player only types the new password.
            // The popup shows the success message itself.
            forgotPasswordView.Open(emailInput.text.Trim(), email =>
            {
                emailInput.text    = email;
                passwordInput.text = string.Empty;
            });
        }

        private void OnShowHideClicked()
        {
            _isPasswordVisible = !_isPasswordVisible;

            passwordInput.contentType = _isPasswordVisible
                ? TMP_InputField.ContentType.Standard
                : TMP_InputField.ContentType.Password;

            passwordInput.ForceLabelUpdate();

            showHideIcon.sprite = _isPasswordVisible ? showIcon : hideIcon;
        }
        #endregion

        #region Error Handling

        private void HandleLoginError(LoginResult result)
        {
            switch (result.ErrorCode)
            {
                case "A006":
                    // Wrong password — shake field, show inline error
                    ShowPasswordError(Loc.Get("incorrect_password"));
                    ShakeInput(passwordInput);
                    break;

                case "A007":
                    // Account locked — show countdown timer
                    int seconds = result.LockoutRemainingSeconds ?? 60;
                    ShowLockout(seconds);
                    break;

                case AuthManager.AccountExcludedCode:
                    // Self-excluded or banned. AuthManager already forgot the saved
                    // login; empty the form too, so nothing invites another try.
                    // The server's text says excluded vs banned — show it as sent.
                    emailInput.SetTextWithoutNotify(string.Empty);
                    passwordInput.SetTextWithoutNotify(string.Empty);
                    _passwordPrefilled = false;
                    rememberMeToggle.isOn = false;
                    ShowGeneralError(string.IsNullOrEmpty(result.ErrorMessage)
                        ? Loc.Error(result.ErrorCode, null)
                        : result.ErrorMessage);
                    break;
                case "N001":
                    // N001 = no usable answer from the server: no internet OR the
                    // server is down/unreachable. Only blame the player's
                    // connection when the phone really has none.
                    ShakeField(loginButton.GetComponent<RectTransform>());
                    ShowGeneralError(Application.internetReachability == NetworkReachability.NotReachable
                        ? Loc.Get("no_internet")
                        : Loc.Get("server_unreachable"));
                    break;
                default:
                    ShowGeneralError(Loc.Error(result.ErrorCode, result.ErrorMessage));
                    break;
            }
        }

        private void ShowPasswordError(string message) => ShowError(message);

        private void ShowLockout(int remainingSeconds)
        {
            lockoutPanel.SetActive(true);
            SetButtonsInteractable(false);

            if (_lockoutCoroutine != null)
                StopCoroutine(_lockoutCoroutine);

            _lockoutCoroutine = StartCoroutine(LockoutCountdown(remainingSeconds));
        }

        // Not tied to a field (network, social login, guest, server) — shared toast.
        // Needs the ToastMessage prefab in the scene.
        private static void ShowGeneralError(string message) => ToastEvents.Show(message);

        // Shows the error, then hides it on its own after ERROR_VISIBLE_SECONDS.
        // A new error restarts the timer.
        private void ShowError(string message)
        {
            passwordErrorText.text = message;
            passwordErrorText.gameObject.SetActive(true);

            StopErrorHideTimer();
            _errorHideCoroutine = StartCoroutine(HideErrorAfterDelay());
        }

        private IEnumerator HideErrorAfterDelay()
        {
            yield return new WaitForSeconds(ERROR_VISIBLE_SECONDS);
            _errorHideCoroutine = null;
            ClearErrors();
        }

        private void StopErrorHideTimer()
        {
            if (_errorHideCoroutine != null)
                StopCoroutine(_errorHideCoroutine);
            _errorHideCoroutine = null;
        }

        private void ClearErrors()
        {
            StopErrorHideTimer();
            passwordErrorText.gameObject.SetActive(false);
            passwordErrorText.text = string.Empty;
        }

        #endregion

        #region Lockout Countdown

        private IEnumerator LockoutCountdown(int seconds)
        {
            int remaining = seconds;

            while (remaining > 0)
            {
                int minutes = remaining / 60;
                int secs    = remaining % 60;
                lockoutText.text = Loc.Get("too_many_attempts", ("time", $"{minutes:00}:{secs:00}"));
                yield return new WaitForSeconds(1f);
                remaining--;
            }

            lockoutPanel.SetActive(false);
            SetButtonsInteractable(true);
            ClearErrors();
            lockoutText.text  = string.Empty;
            _lockoutCoroutine = null;
        }

        #endregion

        #region Validation

        private bool ValidateInputs()
        {
            bool valid = true;

            // Email or username. Only an email ('@') is format-checked — usernames
            // are left to the server, since older accounts predate today's rules.
            string login = emailInput.text.Trim();

            if (string.IsNullOrEmpty(login))
            {
                ShakeInput(emailInput);
                valid = false;
            }
            else if (login.Contains("@") && !Regex.IsMatch(login, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
            {
                ShowPasswordError(Loc.Get("invalid_email"));
                ShakeInput(emailInput);
                valid = false;
            }
            else if (login.Contains(" "))
            {
                ShowPasswordError(Loc.Get("username_no_spaces"));
                ShakeInput(emailInput);
                valid = false;
            }

            if (string.IsNullOrWhiteSpace(passwordInput.text))
            {
                ShakeInput(passwordInput);
                valid = false;
            }

            return valid;
        }
        #endregion

        #region UI Helpers

        private void SetLoading(bool isLoading)
        {
            if (loadingOverlay != null)
                loadingOverlay.SetActive(isLoading);

            SetButtonsInteractable(!isLoading);
        }

        private void SetButtonsInteractable(bool interactable)
        {
            loginButton.interactable    = interactable;
            guestButton.interactable    = interactable;
            registerButton.interactable = interactable;
            googleButton.interactable   = interactable;
            facebookButton.interactable = interactable;
            appleButton.interactable    = interactable;
        }

        // Shake the field's whole row: PasswordContainer holds the show/hide
        // button and error text, which stayed still when only the input shook.
        // A field placed straight in the form's layout (EmailInput here) has no
        // row of its own, so it shakes by itself — never the whole form.
        private void ShakeInput(TMP_InputField input)
        {
            var parent = input.transform.parent as RectTransform;

            bool hasRow = parent != null && parent.GetComponent<LayoutGroup>() == null;

            ShakeField(hasRow ? parent : (RectTransform)input.transform);
        }

        private void ShakeField(RectTransform rectTransform)
        {
            // Finish any shake still running first. Starting one mid-shake captures
            // the offset position as "home", so repeated taps walk the field away.
            rectTransform.DOComplete();

            rectTransform.DOShakeAnchorPos(
                ERROR_SHAKE_DURATION,
                ERROR_SHAKE_STRENGTH,
                ERROR_SHAKE_VIBRATO,
                randomness: 0f,
                snapping: false,
                fadeOut: true)
                // The fields are placed by FormPanel's VerticalLayoutGroup. The tween
                // ends on the position it captured at start, which is stale if the
                // layout moved meanwhile (error text, keyboard) — hand placement back
                // to the layout group.
                .OnComplete(() => RestoreLayout(rectTransform));
        }

        private static void RestoreLayout(RectTransform rectTransform)
        {
            if (rectTransform != null && rectTransform.parent is RectTransform parent)
                LayoutRebuilder.MarkLayoutForRebuild(parent);
        }

        #endregion
    }
}