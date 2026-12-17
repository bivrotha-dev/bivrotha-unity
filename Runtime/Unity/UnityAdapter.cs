#nullable enable
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

namespace Bivrotha.Unity
{
    /// <summary>ITransport over UnityWebRequest. Network errors throw, so events stay queued.</summary>
    public sealed class UnityWebRequestTransport : ITransport
    {
        public Task<int> PostAsync(string url, string jsonBody)
        {
            var tcs = new TaskCompletionSource<int>();
            var req = new UnityWebRequest(url, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 10,
            };
            req.SetRequestHeader("content-type", "application/json");
            req.SendWebRequest().completed += _ =>
            {
                if (req.result == UnityWebRequest.Result.ConnectionError) tcs.SetException(new System.Exception(req.error));
                else tcs.SetResult((int)req.responseCode);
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
                Locale = Application.systemLanguage.ToString(),
            });
            Session = new SessionTracker(Client) { Timeout = System.TimeSpan.FromMinutes(sessionTimeoutMinutes) };
            if (trackSessions) _ = Session.Start();
            if (trackScenes) SceneManager.sceneLoaded += OnSceneLoaded;
        }

        void OnDestroy() { if (trackScenes) SceneManager.sceneLoaded -= OnSceneLoaded; }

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
    }
}
