#nullable enable
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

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
    /// Drop on a GameObject in your first scene. Persists to Application.persistentDataPath/bivrotha
    /// and flushes when the app is paused or quits. Feed your consent dialog result to SetConsent.
    /// </summary>
    public sealed class BivrothaBehaviour : MonoBehaviour
    {
        [SerializeField] string propertyKey = "";
        [SerializeField] string endpoint = "https://edge.bivrotha.net";

        public static BivrothaClient? Client { get; private set; }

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
        }

        void OnApplicationPause(bool paused) { if (paused) _ = Client?.FlushAsync(); }
        void OnApplicationQuit() => _ = Client?.FlushAsync();

        public static Task SetConsent(ConsentStatus s) => Client?.SetConsentAsync(s) ?? Task.CompletedTask;
        public static Task Track(string name, IDictionary<string, object?>? attrs = null) => Client?.TrackAsync(name, attrs) ?? Task.CompletedTask;
        public static Task Identify(string accountId) => Client?.IdentifyAsync(accountId) ?? Task.CompletedTask;
    }
}
