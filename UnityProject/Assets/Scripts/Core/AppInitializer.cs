using System;
using UnityEngine;
using Cysharp.Threading.Tasks;

namespace ClubPoker.Core
{
    public class AppInitializer : MonoBehaviour
    {
        // Same dark as the "Made with Unity" splash background (Player Settings ▸
        // Splash Image ▸ Background), so nothing changes colour on the way to Splash.
        private static readonly Color LaunchBackground = new Color(0.1372549f, 0.1215686f, 0.1254902f, 1f);

        private void Awake()
        {
            PaintLaunchBackground();
        }

        /// <summary>
        /// Bootstrap has no UI; while it loads config its camera is all that's on
        /// screen. It was set to clear with the skybox, so right after the Unity
        /// logo the screen flashed blue-grey before Splash (CP flicker on launch).
        /// A flat colour matching the logo screen hides the hand-over. Set here so
        /// it holds whatever the scene's camera was saved with.
        /// </summary>
        private static void PaintLaunchBackground()
        {
            foreach (Camera cam in Camera.allCameras)
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = LaunchBackground;
            }
        }

        private async void Start()
        {
            Debug.Log("[AppInitializer] App started");
            DisableShowWhenLocked();

            //  - Load config
            await ConfigManager.Instance.LoadConfigAsync();

            // //  - Validate config
            // await ConfigValidator.Instance.ValidateAsync();

            //  - Initialize feature flags
            await FeatureFlagManager.Instance.InitializeAsync();

            //  - Load Splash scene
            Debug.Log("[AppInitializer] Initialization complete - Loading Splash");
            GameSceneManager.Instance.LoadScene("Scene_Splash");
        }

        private void DisableShowWhenLocked()
        {
            #if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (AndroidJavaClass unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (AndroidJavaObject currentActivity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
                {
                    // The runnable runs later on the UI thread, after these usings have
                    // disposed currentActivity — so it looks the activity up again itself.
                    currentActivity.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                    {
                        try
                        {
                            using (AndroidJavaClass player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                            using (AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                            using (AndroidJavaObject window = activity.Call<AndroidJavaObject>("getWindow"))
                            {
                                // Android Constant Values
                                // 524288 = FLAG_SHOW_WHEN_LOCKED
                                // 4194304 = FLAG_TURN_SCREEN_ON
                                const int FLAG_SHOW_WHEN_LOCKED = 524288;
                                const int FLAG_TURN_SCREEN_ON = 4194304;

                                // Explicitly strip these flags from the window object
                                window.Call("clearFlags", FLAG_SHOW_WHEN_LOCKED);
                                window.Call("clearFlags", FLAG_TURN_SCREEN_ON);
                            }
                        }
                        catch (System.Exception e)
                        {
                            Debug.LogError("Failed to clear Android window flags: " + e.Message);
                        }
                    }));
                }
            }
            catch (System.Exception e)
            {
                Debug.LogError("Failed to clear Android window flags: " + e.Message);
            }
            #endif
        }
    }
}