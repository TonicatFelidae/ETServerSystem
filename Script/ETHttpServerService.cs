using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json;

namespace ETServerSystem
{
    /// <summary>
    /// What the last failed request said. The server's refusal envelope is
    /// <c>{ statusCode, errorCode, message }</c>; a transport failure has
    /// <see cref="HttpStatus"/> 0 and no code.
    /// </summary>
    public sealed class ServerFailure
    {
        public string Path;
        public long HttpStatus;
        /// <summary>The server registry code, 0 when the answer carried none.</summary>
        public int ErrorCode;
        public string Message;
    }

    public class ETHttpServerService : IETHttpServerService
    {
        /// <summary>
        /// The most recent failure of this service's GET/POST/PUT/DELETE, null
        /// after a success. Lets a caller that only got a null back still show
        /// the server's error code. Read it right after the call that failed.
        /// </summary>
        public ServerFailure LastFailure { get; protected set; }

        [Serializable]
        private class FailureEnvelope
        {
            public int errorCode;
            public string message;
        }

        /// <summary>For subclasses that issue their own requests: file the failure the same way.</summary>
        protected void RecordFailure(string path, UnityWebRequest request)
        {
            var failure = new ServerFailure { Path = path, HttpStatus = request.responseCode };
            var body = request.downloadHandler?.text;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    var env = JsonConvert.DeserializeObject<FailureEnvelope>(body, jsonSettings);
                    failure.ErrorCode = env?.errorCode ?? 0;
                    failure.Message = env?.message;
                }
                catch (JsonException)
                {
                }
            }
            LastFailure = failure;
        }

        protected readonly string baseUrl;
        protected readonly JsonSerializerSettings jsonSettings;
        protected readonly IDeviceIdProvider deviceIdProvider;
        protected readonly IEncryptionProvider encryptionProvider;
        protected readonly IAuthTokenProvider authTokenProvider;

        private static readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        protected bool _writesSuspended;

        public ETHttpServerService(string baseUrl, IDeviceIdProvider deviceIdProvider, IEncryptionProvider encryptionProvider = null, IAuthTokenProvider authTokenProvider = null)
        {
            this.baseUrl = baseUrl.TrimEnd('/');
            this.deviceIdProvider = deviceIdProvider;
            this.encryptionProvider = encryptionProvider;
            this.authTokenProvider = authTokenProvider;

            jsonSettings = new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                Formatting = Formatting.Indented,
                NullValueHandling = NullValueHandling.Include
            };
        }

        protected string DeviceId => deviceIdProvider != null ? deviceIdProvider.GetDeviceId() : SystemInfo.deviceUniqueIdentifier;

        public void SuspendWrites()
        {
            _writesSuspended = true;
        }

        public void ResumeWrites()
        {
            _writesSuspended = false;
        }

        public bool AreWritesSuspended()
        {
            return _writesSuspended;
        }

        /// <summary>
        /// Attaches the auth headers every request carries: the legacy x-device-id
        /// (still read by the routes not yet on token auth) and, when a token
        /// provider is present and logged in, Authorization: Bearer. Sending both
        /// is safe — a token-only route ignores the device id and a device-id route
        /// ignores the bearer — so the layer needs no per-route knowledge.
        /// </summary>
        protected void ApplyAuthHeaders(UnityWebRequest request)
        {
            request.SetRequestHeader("x-device-id", DeviceId);
            var token = authTokenProvider?.GetAccessToken();
            if (!string.IsNullOrEmpty(token))
                request.SetRequestHeader("Authorization", "Bearer " + token);
        }

        /// <summary>
        /// Builds and sends a request, attaching auth headers. On a 401 (expired
        /// access token) it refreshes once via the token provider and retries the
        /// rebuilt request a single time; on a 403 it signals the ban to the
        /// provider. The completed request is returned for the caller to inspect
        /// and dispose (wrap in `using`).
        /// </summary>
        protected async Task<UnityWebRequest> SendWithAuthAsync(Func<UnityWebRequest> build)
        {
            var request = build();
            ApplyAuthHeaders(request);
            await SendOnceAsync(request);

            if (request.responseCode == 401 && authTokenProvider != null)
            {
                var refreshed = await authTokenProvider.TryRefreshAsync();
                if (refreshed)
                {
                    request.Dispose();
                    request = build();
                    ApplyAuthHeaders(request);
                    await SendOnceAsync(request);
                }
            }

            if (request.responseCode == 403)
                authTokenProvider?.OnAuthRejected(request.downloadHandler?.text);

            return request;
        }

        private static async Task SendOnceAsync(UnityWebRequest request)
        {
            var operation = request.SendWebRequest();
            while (!operation.isDone)
                await Task.Yield();
        }

        public async Task<T> GetFromServerAsync<T>(string path, string caller = "Unknown") where T : new()
        {
            var url = $"{baseUrl}/{path}";
            using var request = await SendWithAuthAsync(() => UnityWebRequest.Get(url));

            if (request.result != UnityWebRequest.Result.Success)
            {
                RecordFailure(path, request);
                Debug.LogError($"[ETHttpServerService] GET {path} failed (caller: {caller}): {request.error}");
                return new T();
            }
            LastFailure = null;

            var responseText = request.downloadHandler.text;

            OnGetResponseReceived(path, responseText);

            var result = JsonConvert.DeserializeObject<T>(responseText, jsonSettings);
            return result ?? new T();
        }

        protected virtual void OnGetResponseReceived(string path, string responseText)
        {
        }

        public async Task PutToServerAsync<T>(string path, T body, string caller = "Unknown", bool encrypt = false)
        {
            if (_writesSuspended)
            {
                Debug.LogWarning($"[ETHttpServerService] PUT {path} suspended — initial load failed this session; not pushing a possibly-empty state that would wipe server data (caller: {caller}).");
                return;
            }
            await _writeLock.WaitAsync();
            try
            {
                var url = $"{baseUrl}/{path}";
                var json = JsonConvert.SerializeObject(body, jsonSettings);

                string payload;
                if (encrypt && encryptionProvider != null)
                {
                    var encrypted = encryptionProvider.Encrypt(json);
                    var wrapper = new { data = encrypted };
                    payload = JsonConvert.SerializeObject(wrapper);
                }
                else
                {
                    payload = json;
                }
                var bodyBytes = Encoding.UTF8.GetBytes(payload);

                using var request = await SendWithAuthAsync(() =>
                {
                    var req = new UnityWebRequest(url, "PUT");
                    req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json");
                    return req;
                });

                if (request.result != UnityWebRequest.Result.Success)
                {
                    RecordFailure(path, request);
                    var responseBody = request.downloadHandler?.text ?? "(no body)";
                    Debug.LogError($"[ETHttpServerService] PUT {path} failed (caller: {caller}): {request.error}\nHTTP {request.responseCode} Response: {responseBody}");
                    return;
                }
                LastFailure = null;

                Debug.Log($"[ETHttpServerService] PUT {path} (caller: {caller}) - {json.Length} bytes");
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<TResponse> PostToServerAsync<TResponse, TRequest>(string path, TRequest body, string caller = "Unknown") where TResponse : class, new()
        {
            await _writeLock.WaitAsync();
            try
            {
                var url = $"{baseUrl}/{path}";
                var json = body != null ? JsonConvert.SerializeObject(body, jsonSettings) : "{}";
                var bodyBytes = Encoding.UTF8.GetBytes(json);

                using var request = await SendWithAuthAsync(() =>
                {
                    var req = new UnityWebRequest(url, "POST");
                    req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json");
                    return req;
                });

                if (request.result != UnityWebRequest.Result.Success)
                {
                    RecordFailure(path, request);
                    Debug.LogError($"[ETHttpServerService] POST {path} failed (caller: {caller}): {request.error}");
                    return null;
                }
                LastFailure = null;

                var responseText = request.downloadHandler.text;

                OnPostResponseReceived(path, responseText);

                var result = JsonConvert.DeserializeObject<TResponse>(responseText, jsonSettings);
                return result ?? new TResponse();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        protected virtual void OnPostResponseReceived(string path, string responseText)
        {
        }

        public async Task DeleteFromServerAsync(string path, string caller = "Unknown")
        {
            var url = $"{baseUrl}/{path}";
            using var request = await SendWithAuthAsync(() => UnityWebRequest.Delete(url));

            if (request.result != UnityWebRequest.Result.Success)
            {
                RecordFailure(path, request);
                Debug.LogError($"[ETHttpServerService] DELETE {path} failed (caller: {caller}): {request.error}");
                return;
            }
            LastFailure = null;

            Debug.Log($"[ETHttpServerService] DELETE {path} (caller: {caller}) succeeded");
        }
    }
}
