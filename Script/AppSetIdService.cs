using System;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Retrieves the Google Play App Set ID on Android via native Java helper.
/// Returns null on non-Android platforms or on failure.
/// </summary>
public static class AppSetIdService
{
    public static async Task<string> GetAppSetIdAsync(int timeoutMs = 3000)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            var tcs = new TaskCompletionSource<string>();

            // Run on background thread since Tasks.await() in Java is blocking.
            // Must attach thread to JVM for AndroidJavaClass to work off main thread.
            new System.Threading.Thread(() =>
            {
                try
                {
                    AndroidJNI.AttachCurrentThread();
                    using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                    using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                    using var helper = new AndroidJavaClass("com.shogunstudios.sinkaron.AppSetIdHelper");
                    var result = helper.CallStatic<string>("getAppSetId", activity);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[AppSetIdService] Native call failed: {ex.Message}");
                    tcs.TrySetResult(null);
                }
                finally
                {
                    AndroidJNI.DetachCurrentThread();
                }
            }).Start();

            if (await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)) == tcs.Task)
                return tcs.Task.Result;

            Debug.LogWarning("[AppSetIdService] Timed out getting App Set ID");
            return null;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[AppSetIdService] Failed to get App Set ID: {ex.Message}");
            return null;
        }
#else
        await Task.CompletedTask;
        return null;
#endif
    }
}
