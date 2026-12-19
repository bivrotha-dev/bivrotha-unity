#nullable enable
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

namespace Bivrotha.Unity
{
    /// <summary>ITransport over UnityWebRequest. Network errors throw, so events stay queued. Also an IHeaderBodyTransport: extra headers (the app id) go out, and the answer body and Retry-After reach the retry loop.</summary>
    public sealed class UnityWebRequestTransport : IHeaderBodyTransport
    {
        public Task<int> PostAsync(string url, string jsonBody) => PostAsync(url, jsonBody, new Dictionary<string, string>());

        public async Task<int> PostAsync(string url, string jsonBody, IDictionary<string, string> headers) =>
            (await SendAsync(url, jsonBody, headers).ConfigureAwait(false)).Status;

        public Task<TransportAnswer> SendAsync(string url, string jsonBody) => SendAsync(url, jsonBody, new Dictionary<string, string>());

        public Task<TransportAnswer> SendAsync(string url, string jsonBody, IDictionary<string, string> headers)
        {
            var tcs = new TaskCompletionSource<TransportAnswer>();
            var req = new UnityWebRequest(url, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 10,
            };
            req.SetRequestHeader("content-type", "application/json");
            foreach (var h in headers) req.SetRequestHeader(h.Key, h.Value);
            req.SendWebRequest().completed += _ =>
            {
                if (req.result == UnityWebRequest.Result.ConnectionError) tcs.SetException(new System.Exception(req.error));
                else tcs.SetResult(new TransportAnswer((int)req.responseCode, req.downloadHandler.text ?? "", req.GetResponseHeader("Retry-After")));
                req.Dispose();
            };
            return tcs.Task;
        }
    }

    /// <summary>IFetcher over UnityWebRequest GET (flags, remote config).</summary>
    public sealed class UnityWebRequestFetcher : IHeaderFetcher
    {
        public Task<(int Status, string Body)> GetAsync(string url) => GetAsync(url, new Dictionary<string, string>());

        public Task<(int Status, string Body)> GetAsync(string url, IDictionary<string, string> headers)
        {
            var tcs = new TaskCompletionSource<(int, string)>();
            var req = UnityWebRequest.Get(url);
            req.timeout = 10;
            foreach (var h in headers) req.SetRequestHeader(h.Key, h.Value);
            req.SendWebRequest().completed += _ =>
            {
                if (req.result == UnityWebRequest.Result.ConnectionError)
                    tcs.SetException(new System.Exception(req.error));
                else tcs.SetResult(((int)req.responseCode, req.downloadHandler.text ?? ""));
                req.Dispose();
            };
            return tcs.Task;
        }
    }

    /// <summary>IRequester over UnityWebRequest (recommend POST, preferences PUT/DELETE).</summary>
    public sealed class UnityWebRequestRequester : IHeaderRequester
    {
        public Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody) =>
            SendAsync(method, url, jsonBody, new Dictionary<string, string>());

        public Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody, IDictionary<string, string> headers)
        {
            var tcs = new TaskCompletionSource<(int, string)>();
            var req = new UnityWebRequest(url, method) { downloadHandler = new DownloadHandlerBuffer(), timeout = 10 };
            foreach (var h in headers) req.SetRequestHeader(h.Key, h.Value);
            if (jsonBody != null)
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                req.SetRequestHeader("content-type", "application/json");
            }
            req.SendWebRequest().completed += _ =>
            {
                if (req.result == UnityWebRequest.Result.ConnectionError)
                    tcs.SetException(new System.Exception(req.error));
                else tcs.SetResult(((int)req.responseCode, req.downloadHandler.text ?? ""));
                req.Dispose();
            };
            return tcs.Task;
        }
    }

    /// <summary>
    /// Drop on a GameObject in your first scene. Persists to Application.persistentDataPath/bivrotha,
    /// emits session_start/session_end and scene_loaded, and flushes when the app is paused or quits.
    /// Feed your consent dialog result to SetConsent.
    /// </summary>
    public sealed class BivrothaBehaviour : MonoBehaviour
    {
        [SerializeField] string propertyKey = "";
        [SerializeField] string endpoint = "https://edge.bivrotha.com";
        [Tooltip("Sent as X-Bivrotha-App on every request. Empty = Application.identifier.")]
        [SerializeField] string appId = "";

        [SerializeField] bool trackSessions = true;
        [SerializeField] bool trackScenes = true;
        [SerializeField] int sessionTimeoutMinutes = 30;

        public static BivrothaClient? Client { get; private set; }
        public static SessionTracker? Session { get; private set; }

        void Awake()
        {
            if (Client != null) { Destroy(gameObject); return; }
            DontDestroyOnLoad(gameObject);
            Client = new BivrothaClient(new BivrothaOptions
            {
                PropertyKey = propertyKey,
                Endpoint = endpoint,
                Storage = new FileStorage(System.IO.Path.Combine(Application.persistentDataPath, "bivrotha")),
                Transport = new UnityWebRequestTransport(),
                Fetcher = new UnityWebRequestFetcher(),
                Requester = new UnityWebRequestRequester(),
                Locale = Application.systemLanguage.ToString(),
                AppId = string.IsNullOrEmpty(appId) ? Application.identifier : appId,
            });
            Session = new SessionTracker(Client) { Timeout = System.TimeSpan.FromMinutes(sessionTimeoutMinutes) };
            if (trackSessions) _ = Session.Start();
            if (trackScenes) SceneManager.sceneLoaded += OnSceneLoaded;
            Application.deepLinkActivated += OnDeepLink;
            // cold start via a deep link
            if (!string.IsNullOrEmpty(Application.absoluteURL)) OnDeepLink(Application.absoluteURL);
        }

        static void OnDeepLink(string url) => _ = Client?.OpenUrlAsync(url);

        void OnDestroy()
        {
            if (trackScenes) SceneManager.sceneLoaded -= OnSceneLoaded;
            Application.deepLinkActivated -= OnDeepLink;
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode) => _ = Session?.SceneLoaded(scene.name, mode.ToString().ToLowerInvariant());

        void OnApplicationPause(bool paused)
        {
            if (Session == null) return;
            if (!trackSessions) { if (paused) _ = Client?.FlushAsync(); return; }
            _ = paused ? Session.Pause() : Session.Resume();
        }

        void OnApplicationQuit()
        {
            if (trackSessions && Session != null) _ = Session.Quit();
            else _ = Client?.FlushAsync();
        }

        public static Task SetConsent(ConsentStatus s) => Client?.SetConsentAsync(s) ?? Task.CompletedTask;
        public static Task Track(string name, IDictionary<string, object?>? attrs = null) => Client?.TrackAsync(name, attrs) ?? Task.CompletedTask;
        public static Task Identify(string accountId) => Client?.IdentifyAsync(accountId) ?? Task.CompletedTask;

        public static Task Screen(string name, IDictionary<string, object?>? attrs = null) =>
            Client?.ScreenAsync(name, attrs) ?? Task.CompletedTask;
        public static Task SetPushToken(string token, string provider) =>
            Client?.SetPushTokenAsync(token, provider) ?? Task.CompletedTask;
        public static Task<string> Variant(string key, string fallback = "control") =>
            Client?.VariantAsync(key, fallback: fallback) ?? Task.FromResult(fallback);
    }
}
