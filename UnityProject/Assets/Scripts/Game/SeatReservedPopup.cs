using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ClubPoker.Core;

namespace ClubPoker.Game
{
    /// <summary>
    /// "A seat is reserved for you at the current table, confirm to buy in?" with
    /// a countdown and Cancel / Confirm. Opened by <see cref="ClubWaitingListBar"/>
    /// when the server offers a waiting-list seat on a club table.
    ///
    /// The countdown is local: table:seat_available doesn't carry how long the
    /// seat is held yet, so it runs for <see cref="RESERVE_SECONDS"/>.
    /// </summary>
    public class SeatReservedPopup : MonoBehaviour
    {
        [SerializeField] private TextMeshProUGUI messageText;
        [SerializeField] private TextMeshProUGUI countdownText;
        [SerializeField] private Button confirmButton;
        [SerializeField] private Button cancelButton;

        private const int RESERVE_SECONDS = 60;

        private Action _onConfirm;
        private Action _onCancel;
        private Action _onTimeout;
        private float _endsAt;
        private int _shownSeconds = -1;

        private void Awake()
        {
            if (confirmButton != null)
                confirmButton.onClick.AddListener(OnConfirmTapped);

            if (cancelButton != null)
                cancelButton.onClick.AddListener(OnCancelTapped);
        }

        private void OnDestroy()
        {
            if (confirmButton != null)
                confirmButton.onClick.RemoveListener(OnConfirmTapped);

            if (cancelButton != null)
                cancelButton.onClick.RemoveListener(OnCancelTapped);
        }

        public void Show(Action onConfirm, Action onCancel, Action onTimeout)
        {
            _onConfirm = onConfirm;
            _onCancel = onCancel;
            _onTimeout = onTimeout;

            _endsAt = Time.unscaledTime + RESERVE_SECONDS;
            _shownSeconds = -1;

            if (messageText != null)
                messageText.text = Loc.Get("waitlist.seat_reserved");

            gameObject.SetActive(true);
            UpdateCountdown();
        }

        /// <summary>Close without running any callback.</summary>
        public void Hide()
        {
            _onConfirm = null;
            _onCancel = null;
            _onTimeout = null;

            if (gameObject.activeSelf)
                gameObject.SetActive(false);
        }

        private void Update()
        {
            if (UpdateCountdown() > 0)
                return;

            Action timeout = _onTimeout;
            Hide();
            timeout?.Invoke();
        }

        private int UpdateCountdown()
        {
            int remaining = Mathf.Max(0, Mathf.CeilToInt(_endsAt - Time.unscaledTime));

            if (remaining != _shownSeconds)
            {
                _shownSeconds = remaining;

                if (countdownText != null)
                    countdownText.text = Loc.Get("waitlist.countdown", ("seconds", remaining));
            }

            return remaining;
        }

        private void OnConfirmTapped()
        {
            Action confirm = _onConfirm;
            Hide();
            confirm?.Invoke();
        }

        private void OnCancelTapped()
        {
            Action cancel = _onCancel;
            Hide();
            cancel?.Invoke();
        }
    }
}
