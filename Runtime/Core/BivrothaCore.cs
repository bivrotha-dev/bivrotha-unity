#nullable enable
// Plain C# mobile client (no UnityEngine). Mirrors sdk/react-native and sdk/swift.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Bivrotha.Unity
{
    public enum ConsentStatus { Unknown, Granted, Denied }

    /// <summary>Key/value persistence. Must survive app restarts.</summary>
    public interface IStorage
    {
        string? Get(string key);
        void Set(string key, string value);
        void Remove(string key);
    }

    /// <summary>POSTs a JSON body and returns the HTTP status. Throw when offline.</summary>
    public interface ITransport
    {
        Task<int> PostAsync(string url, string jsonBody);
    }

    /// <summary>One file per key in a directory (use Application.persistentDataPath in Unity).</summary>
    public sealed class FileStorage : IStorage
    {
        readonly string dir;
        public FileStorage(string directory) { dir = directory; }
        public string? Get(string key) { var p = Path.Combine(dir, key); return File.Exists(p) ? File.ReadAllText(p) : null; }
        public void Set(string key, string value)
        {
            Directory.CreateDirectory(dir);
            var p = Path.Combine(dir, key);
            File.WriteAllText(p + ".tmp", value);
            if (File.Exists(p)) File.Delete(p);
            File.Move(p + ".tmp", p);
        }
        public void Remove(string key) => File.Delete(Path.Combine(dir, key));
    }

    public sealed class BivrothaOptions
    {
        public string PropertyKey = "";
        public string Endpoint = "https://edge.bivrotha.com";
        public IStorage Storage = null!;
        public ITransport Transport = null!;
        public int BatchSize = 20;
        public int MaxQueue = 500;
        public string? Locale;
        public Func<DateTimeOffset>? Now;
    }

    /// <summary>
    /// Consent starts Unknown: events wait in memory only, nothing touches disk or network.
    /// Denied drops events; Granted persists the queue to storage and sends batches.
    /// Revoking (Granted to anything else) purges storage and sends only a consent.revoke notice.
    /// </summary>
    public sealed class BivrothaClient
    {
        public const string SdkVersion = "0.2.0";
        const string QKey = "bvr_q", AKey = "bvr_aid";

        readonly BivrothaOptions o;
        readonly string endpoint;
        readonly object gate = new object();
        // Queued events are stored pre-serialised, one JSON object per line, so no parser is needed.
        List<string> mem = new List<string>();
        string anon = Uuid.V7(DateTimeOffset.UtcNow);
        string? accountId;
        bool sending;

        public BivrothaClient(BivrothaOptions options)
        {
            o = options ?? throw new ArgumentNullException(nameof(options));
            if (o.Storage == null || o.Transport == null) throw new ArgumentException("Storage and Transport are required");
            endpoint = o.Endpoint.TrimEnd('/');
        }

        public ConsentStatus Consent { get; private set; } = ConsentStatus.Unknown;

        public async Task SetConsentAsync(ConsentStatus s)
        {
            var was = Consent;
            Consent = s;
            if (s == ConsentStatus.Granted && was != ConsentStatus.Granted)
            {
                var saved = o.Storage.Get(AKey);
                if (!string.IsNullOrEmpty(saved)) anon = saved!;
                else o.Storage.Set(AKey, anon);
                List<string> pending;
                lock (gate) { pending = mem; mem = new List<string>(); Save(Load().Concat(pending).ToList()); }
                await FlushAsync().ConfigureAwait(false);
            }
            else if (s != ConsentStatus.Granted && was == ConsentStatus.Granted)
            {
                lock (gate) mem.Clear();
                o.Storage.Remove(QKey);
                o.Storage.Remove(AKey);
                // revoke notice carries no profile data and is never stored
                try { await PostAsync(new List<string> { Make("consent.revoke", null) }).ConfigureAwait(false); } catch { }
            }
            if (s == ConsentStatus.Denied) lock (gate) mem.Clear();
        }

        public async Task TrackAsync(string name, IDictionary<string, object?>? attrs = null)
        {
            if (Consent == ConsentStatus.Denied) return;
            var e = Make(name, attrs);
            int count;
            lock (gate)
            {
                if (Consent == ConsentStatus.Unknown) { mem.Add(e); Trim(mem); return; }
                var q = Load(); q.Add(e); Trim(q); Save(q); count = q.Count;
            }
            if (count >= o.BatchSize) await FlushAsync().ConfigureAwait(false);
        }

        public Task IdentifyAsync(string account)
        {
            accountId = account;
            return TrackAsync("identify");
        }

        public void Reset()
        {
            accountId = null;
            anon = Uuid.V7(DateTimeOffset.UtcNow);
            lock (gate) mem.Clear();
            o.Storage.Remove(QKey);
            if (Consent == ConsentStatus.Granted) o.Storage.Set(AKey, anon);
        }

        /// <summary>Sends queued batches until empty or a transient failure; at-least-once, eventId dedupes.</summary>
        public async Task FlushAsync()
        {
            lock (gate) { if (Consent != ConsentStatus.Granted || sending) return; sending = true; }
            try
            {
                for (;;)
                {
                    List<string> batch;
                    lock (gate) batch = Load().Take(o.BatchSize).ToList();
                    if (batch.Count == 0) return;
                    int status;
                    try { status = await PostAsync(batch).ConfigureAwait(false); }
                    catch { return; } // offline: keep on disk, retry on next flush
                    var permanent = status >= 400 && status < 500 && status != 408 && status != 429;
                    if ((status < 200 || status >= 300) && !permanent) return;
                    lock (gate) Save(Load().Skip(batch.Count).ToList());
                }
            }
            finally { lock (gate) sending = false; }
        }

        void Trim(List<string> q) { if (q.Count > o.MaxQueue) q.RemoveRange(0, q.Count - o.MaxQueue); }

        Task<int> PostAsync(List<string> events) =>
            o.Transport.PostAsync($"{endpoint}/v1/batch?k={Uri.EscapeDataString(o.PropertyKey)}", "{\"events\":[" + string.Join(",", events) + "]}");

        List<string> Load() =>
            (o.Storage.Get(QKey) ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        void Save(List<string> q) => o.Storage.Set(QKey, string.Join("\n", q));

        string Make(string name, IDictionary<string, object?>? attrs)
        {
            var now = o.Now?.Invoke() ?? DateTimeOffset.UtcNow;
            var subject = new Dictionary<string, object?> { ["propertyIdScoped"] = anon };
            if (accountId != null) subject["accountId"] = accountId;
            var context = new Dictionary<string, object?>();
            if (o.Locale != null) context["locale"] = o.Locale;
            return Json.Write(new Dictionary<string, object?>
            {
                ["eventId"] = Uuid.V7(now), ["eventName"] = name, ["schemaVersion"] = 1,
                ["occurredAt"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["subject"] = subject,
                // the edge rejects events without a purpose; events only leave after analytics consent
                ["purposes"] = new[] { "PURPOSE_ANALYTICS" },
                // context is a closed proto message on the edge: unknown keys reject the whole event
                ["context"] = context,
                ["attributes"] = attrs ?? new Dictionary<string, object?>(),
                ["provenance"] = new Dictionary<string, object?> { ["sdk"] = "bivrotha-unity", ["sdkVersion"] = SdkVersion },
            });
        }
    }

    public static class Uuid
    {
        static readonly Random Rng = new Random();
        public static string V7(DateTimeOffset now)
        {
            var b = new byte[16];
            lock (Rng) Rng.NextBytes(b);
            var ms = (ulong)now.ToUnixTimeMilliseconds();
            for (var i = 0; i < 6; i++) b[i] = (byte)(ms >> (8 * (5 - i)));
            b[6] = (byte)(b[6] & 0x0f | 0x70);
            b[8] = (byte)(b[8] & 0x3f | 0x80);
            var h = string.Concat(b.Select(x => x.ToString("x2")));
            return $"{h.Substring(0, 8)}-{h.Substring(8, 4)}-{h.Substring(12, 4)}-{h.Substring(16, 4)}-{h.Substring(20)}";
        }
    }

    /// <summary>Minimal single-line JSON writer for event payloads.</summary>
    public static class Json
    {
        public static string Write(object? v) { var sb = new StringBuilder(); W(sb, v); return sb.ToString(); }

        static void W(StringBuilder sb, object? v)
        {
            switch (v)
            {
                case null: sb.Append("null"); break;
                case string s: Str(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case double d when double.IsNaN(d) || double.IsInfinity(d): sb.Append("null"); break;
                case float f when float.IsNaN(f) || float.IsInfinity(f): sb.Append("null"); break;
                case IFormattable n when v is sbyte || v is byte || v is short || v is ushort || v is int || v is uint || v is long || v is ulong || v is float || v is double || v is decimal:
                    sb.Append(n.ToString(v is double || v is float ? "R" : null, CultureInfo.InvariantCulture)); break;
                case IDictionary m:
                    sb.Append('{');
                    var first = true;
                    foreach (DictionaryEntry kv in m)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Str(sb, Convert.ToString(kv.Key, CultureInfo.InvariantCulture) ?? "");
                        sb.Append(':');
                        W(sb, kv.Value);
                    }
                    sb.Append('}');
                    break;
                case IEnumerable list:
                    sb.Append('[');
                    var f2 = true;
                    foreach (var x in list) { if (!f2) sb.Append(','); f2 = false; W(sb, x); }
                    sb.Append(']');
                    break;
                default: Str(sb, Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""); break;
            }
        }

        static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x2028 || c == 0x2029) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
