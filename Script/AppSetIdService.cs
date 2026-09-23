using System;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// Google Play App Set ID on Android — the id every app of one developer
/// shares on a handset. Talks to Play Services straight through JNI, the way
/// the sibling apps do, so a consumer needs only the
/// <c>play-services-appset</c> Gradle dependency and no Java helper class of
/// its own. Null on other platforms, in the editor, on a device without Play
/// Services, or when nothing answers within the timeout.
/// </summary>
public static class AppSetIdService
{
    public static async Task<string> GetAppSetIdAsync(int timeoutMs = 3000)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        var tcs = new TaskCompletionSource<string>();
        try
        {
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var appSet = new AndroidJavaClass("com.google.android.gms.appset.AppSet");
            using var client = appSet.CallStatic<AndroidJavaObject>("getClient", activity);
            using var task = client.Call<AndroidJavaObject>("getAppSetIdInfo");
            // Play Services keeps the Task and both listeners alive; the wrappers
            // disposed here only drop our local references.
            task.Call<AndroidJavaObject>("addOnSuccessListener", new OnSuccessListener(info =>
            {
                string id = null;
                try { id = info?.Call<string>("getId"); }
                catch (Exception ex) { Debug.LogWarning($"[AppSetIdService] getId failed: {ex.Message}"); }
                tcs.TrySetResult(string.IsNullOrEmpty(id) ? null : id);
            }));
            task.Call<AndroidJavaObject>("addOnFailureListener", new OnFailureListener(error =>
            {
                string message = null;
                try { message = error?.Call<string>("getMessage"); } catch { }
                Debug.LogWarning($"[AppSetIdService] Play Services answered with a failure: {message}");
                tcs.TrySetResult(null);
            }));
        }
        catch (Exception ex)
        {
            // Typically play-services-appset missing from the build.
            Debug.LogWarning($"[AppSetIdService] Could not ask Play Services: {ex.Message}");
            return null;
        }

        if (await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)) == tcs.Task)
            return tcs.Task.Result;
        Debug.LogWarning($"[AppSetIdService] No answer within {timeoutMs}ms");
        return null;
#else
        await Task.CompletedTask;
        return null;
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private sealed class OnSuccessListener : AndroidJavaProxy
    {
        private readonly Action<AndroidJavaObject> _onSuccess;

        public OnSuccessListener(Action<AndroidJavaObject> onSuccess)
            : base("com.google.android.gms.tasks.OnSuccessListener")
        {
            _onSuccess = onSuccess;
        }

        // Called by Play Services on its main-thread executor.
        public void onSuccess(AndroidJavaObject result) => _onSuccess(result);
    }

    private sealed class OnFailureListener : AndroidJavaProxy
    {
        private readonly Action<AndroidJavaObject> _onFailure;

        public OnFailureListener(Action<AndroidJavaObject> onFailure)
            : base("com.google.android.gms.tasks.OnFailureListener")
        {
            _onFailure = onFailure;
        }

        public void onFailure(AndroidJavaObject exception) => _onFailure(exception);
    }
#endif
}
