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

    /// <summary>What a batch send got back: the status, and the body and Retry-After header when the transport reads them.</summary>
    public readonly struct TransportAnswer
    {
        public int Status { get; }
        public string Body { get; }
        public string? RetryAfterHeader { get; }
        public TransportAnswer(int status, string body = "", string? retryAfterHeader = null) { Status = status; Body = body; RetryAfterHeader = retryAfterHeader; }
    }

    /// <summary>
    /// An ITransport that also returns the answer body and Retry-After header, so the retry loop can
    /// follow the body's retryable and retryAfter. A plain ITransport still works: the status alone decides.
    /// </summary>
    public interface IBodyTransport : ITransport
    {
        Task<TransportAnswer> SendAsync(string url, string jsonBody);
    }

    /// <summary>An ITransport that can send extra headers (the app id). Others still work but cannot carry X-Bivrotha-App.</summary>
    public interface IHeaderTransport : ITransport
    {
        Task<int> PostAsync(string url, string jsonBody, IDictionary<string, string> headers);
    }

    /// <summary>An IBodyTransport that also sends extra headers (the app id): the batch send carries X-Bivrotha-App and still reads the answer.</summary>
    public interface IHeaderBodyTransport : IBodyTransport, IHeaderTransport
    {
        Task<TransportAnswer> SendAsync(string url, string jsonBody, IDictionary<string, string> headers);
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

    /// <summary>GETs a URL and returns (status, body). Throw when offline.</summary>
    public interface IFetcher
    {
        Task<(int Status, string Body)> GetAsync(string url);
    }

    /// <summary>An IFetcher that can send extra headers (the app id). Others still work but cannot carry X-Bivrotha-App.</summary>
    public interface IHeaderFetcher : IFetcher
    {
        Task<(int Status, string Body)> GetAsync(string url, IDictionary<string, string> headers);
    }

    /// <summary>Any-method request with an optional JSON body (recommend, preferences).</summary>
    public interface IRequester
    {
        Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody);
    }

    /// <summary>
    /// An IRequester that can send extra headers (the visitor token). Requesters without it still work;
    /// they just cannot carry X-Bivrotha-Visitor.
    /// </summary>
    public interface IHeaderRequester : IRequester
    {
        Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody, IDictionary<string, string> headers);
    }

    /// <summary>
    /// A refused edge call. <see cref="Code"/> is the edge's error code when it sent one, e.g. 403
    /// "server_only" (a public key named a known user without a visitor token).
    /// </summary>
    public class BivrothaException : InvalidOperationException
    {
        public int Status { get; }
        public string? Code { get; }
        /// <summary>The body's own answer, else true for 408, 429 and 5xx.</summary>
        public bool Retryable { get; }
        /// <summary>Seconds to wait: the body's retryAfter, else the Retry-After header; null when neither.</summary>
        public int? RetryAfter { get; }
        public BivrothaException(string what, int status, string? code, bool? retryable = null, int? retryAfter = null)
            : base($"{what}: status {status}" + (code == null ? "" : $" {code}"))
        {
            Status = status; Code = code; RetryAfter = retryAfter;
            Retryable = retryable ?? (status == 408 || status == 429 || status >= 500);
        }

        /// <summary>The error for a non-2xx answer; body is the raw response text (non-JSON text is fine).</summary>
        public static BivrothaException From(string what, int status, string body, string? retryAfterHeader = null)
        {
            string? code = null;
            bool? retryable = null;
            int? wait = null;
            try
            {
                if (JsonReader.Parse(body) is Dictionary<string, object?> m)
                {
                    if (m.TryGetValue("error", out var e)) code = e as string;
                    if (m.TryGetValue("retryable", out var r) && r is bool b) retryable = b;
                    if (m.TryGetValue("retryAfter", out var w) && w is double d && d > 0) wait = (int)d;
                }
            }
            catch (Exception) { } // not JSON: the status decides
            if (wait == null && int.TryParse(retryAfterHeader?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) && h > 0) wait = h;
            if (status == 429 && code == "quota_exceeded") return QuotaExceededException.Of(what, status, wait, body);
            return new BivrothaException(what, status, code, retryable, wait);
        }
    }

    /// <summary>A 429 quota_exceeded (OP-45): the plan's quota is used up until <see cref="ResetsAt"/>. Never retryable, whatever an older server's body says.</summary>
    public sealed class QuotaExceededException : BivrothaException
    {
        public string Meter { get; }
        /// <summary>"plan" or "dev_allowance".</summary>
        public string Scope { get; }
        public int Limit { get; }
        public int Used { get; }
        /// <summary>RFC 3339 time the quota is back.</summary>
        public string ResetsAt { get; }
        public string UpgradeUrl { get; }
        public QuotaExceededException(string what, int status, int? retryAfter, string meter, string scope, int limit, int used, string resetsAt, string upgradeUrl)
            : base(what, status, "quota_exceeded", false, retryAfter)
        {
            Meter = meter; Scope = scope; Limit = limit; Used = used; ResetsAt = resetsAt; UpgradeUrl = upgradeUrl;
        }

        internal static QuotaExceededException Of(string what, int status, int? wait, string body)
        {
            var m = JsonReader.Parse(body) as Dictionary<string, object?> ?? new Dictionary<string, object?>();
            string S(string k) => m.TryGetValue(k, out var v) && v is string s ? s : "";
            int N(string k) => m.TryGetValue(k, out var v) && v is double d ? (int)d : 0;
            return new QuotaExceededException(what, status, wait, S("meter"), S("scope"), N("limit"), N("used"), S("resetsAt"), S("upgradeUrl"));
        }
    }

    /// <summary>
    /// One entry of the <c>sizes</c> preference (PF-72): a size in one garment domain. At most 100
    /// entries, none twice. Domain is shoes (or footwear), tops, bottoms, dresses or outerwear; Value is
    /// the size as written in its system (1 to 32 characters); System is us, uk, eu, fr, it, jp, au,
    /// intl, alpha, cm, in or mondopoint (without one the catalog's or org's system is assumed); Scale
    /// is mens, womens, kids or unisex. Width and Length are kept, not compared.
    /// </summary>
    public sealed class SizeEntry
    {
        public string Domain { get; set; } = "";
        public string Value { get; set; } = "";
        public string? System { get; set; }
        public string? Scale { get; set; }
        public string? Width { get; set; }
        public string? Length { get; set; }

        public Dictionary<string, object?> ToWire()
        {
            var o = new Dictionary<string, object?> { ["domain"] = Domain, ["value"] = Value };
            if (System != null) o["system"] = System;
            if (Scale != null) o["scale"] = Scale;
            if (Width != null) o["width"] = Width;
            if (Length != null) o["length"] = Length;
            return o;
        }
    }

    public sealed class BivrothaOptions
    {
        public string PropertyKey = "";
        public string Endpoint = "https://edge.bivrotha.com";
        public IStorage Storage = null!;
        public ITransport Transport = null!;
        /// <summary>Needed for remote config and reads; without it they fail closed.</summary>
        public IFetcher? Fetcher;
        /// <summary>Needed for recommendations and preferences; without it they fail closed.</summary>
        public IRequester? Requester;
        /// <summary>
        /// Shared-device protection (ID-4): at most this many accounts are linked to one anonymous
        /// id; an account beyond the cap gets a fresh anonymous id first. 0 = no cap. A remote
        /// maxAccountsPerDevice from RefreshConfigAsync wins.
        /// </summary>
        public int MaxAccountsPerDevice = 3;
        public int BatchSize = 20;
        public int MaxQueue = 500;
        public string? Locale;
        public Func<DateTimeOffset>? Now;
        /// <summary>
        /// The app's bundle id or package name (Application.identifier in Unity; BivrothaBehaviour fills it in).
        /// Sent as X-Bivrotha-App on every request (EV-70) when the Transport, Fetcher and Requester
        /// are IHeaderTransport, IHeaderFetcher and IHeaderRequester (the UnityWebRequest ones are).
        /// </summary>
        public string? AppId;
        /// <summary>The typed app context events carry (EV-21). BivrothaBehaviour fills it from the engine; never put personal data in it.</summary>
        public BivrothaAppContext? Context;
        /// <summary>The host app's own session id, sent as context.sessionId as given. Null: the SDK rolls its own (EV-22).</summary>
        public Func<string>? SessionId;
        /// <summary>Write proof (EV-23): returns the visitor token your backend minted for this anonymous id, or null.</summary>
        public Func<string, Task<string?>>? VisitorTokenProvider;
        /// <summary>Inactivity after which events get a new session id. The property's sessionTimeoutSeconds (sdk-config) overrides it.</summary>
        public TimeSpan SessionTimeout = TimeSpan.FromMinutes(30);
        /// <summary>Returns the W3C traceparent for the event being tracked (your tracer's active span), or null. Asked once per event; an invalid value is not sent (DX-107).</summary>
        public Func<string?>? Traceparent;
        /// <summary>
        /// App life-cycle events the SDK sends itself (EV-48): BivrothaBehaviour sends app_installed / app_updated,
        /// the cold app_opened, a warm one on every return to the foreground and app_backgrounded. False leaves
        /// them to your own TrackAsync calls (and TrackInstallOrUpdateAsync).
        /// </summary>
        public bool AutoLifecycle = true;
    }

    /// <summary>
    /// The typed context of every event (context.surface, app, os, device, screen, network, campaign).
    /// Empty fields are left out. The wire names are the edge's closed Context message: nothing else is sent.
    /// </summary>
    public sealed class BivrothaAppContext
    {
        /// <summary>app, ios, android, world or any word of 1 to 32 characters of a-z, 0-9, _ and -.</summary>
        public string? Surface;
        public string? AppName, AppVersion, AppBuild, AppNamespace;
        /// <summary>Where the app was installed from (a store name); never a user id.</summary>
        public string? InstallSource;
        public string? OsName, OsVersion;
        public string? DeviceModel, DeviceManufacturer;
        /// <summary>mobile, tablet, desktop or console.</summary>
        public string? DeviceType;
        public int ScreenWidth, ScreenHeight;
        public double ScreenDensity;
    }

    /// <summary>
    /// Consent starts Unknown: events wait in memory only, nothing touches disk or network.
    /// Denied drops events; Granted persists the queue to storage and sends batches.
    /// Revoking (Granted to anything else) purges storage and sends only a consent.revoke notice.
    /// </summary>
    public sealed class BivrothaClient
    {
        public const string SdkVersion = "0.5.0";
        const string QKey = "bvr_q", AKey = "bvr_aid", PzKey = "bvr_pz", AccKey = "bvr_acc", VerKey = "bvr_app_ver", BuildKey = "bvr_app_build";
        int? remoteCap;

        readonly BivrothaOptions o;
        readonly string endpoint;
        readonly object gate = new object();
        // Queued events are stored pre-serialised, one JSON object per line, so no parser is needed.
        List<string> mem = new List<string>();
        string anon = Uuid.V7(DateTimeOffset.UtcNow);
        string? accountId;
        bool sending, quotaWarned;
        DateTimeOffset retryNotBefore = DateTimeOffset.MinValue;
        string? screenName, groupId;
        bool killed, personalizationOn;
        int? remoteSessionTimeout;
        string? sessionId;
        DateTimeOffset sessionAt;
        string? networkType;
        Dictionary<string, object?>? campaign;
        (string Version, string Build)? pendingVersion;
        (string Token, string Provider)? lastPush;

        public BivrothaClient(BivrothaOptions options)
        {
            o = options ?? throw new ArgumentNullException(nameof(options));
            if (o.Storage == null || o.Transport == null) throw new ArgumentException("Storage and Transport are required");
            // Credential kind by prefix (DX-11): never print the key.
            if (o.PropertyKey.StartsWith("bvk_", StringComparison.Ordinal) || o.PropertyKey.StartsWith("bvpat_", StringComparison.Ordinal))
                throw new BivrothaException("a secret key was passed to a client SDK; use the public bvp_ key and rotate this secret", 0, "secret_key_in_client");
            if (!o.PropertyKey.StartsWith("bvp_", StringComparison.Ordinal))
                Console.Error.WriteLine("bivrotha: propertyKey should start with bvp_");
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
                if (o.Storage.Get(PzKey) != null) personalizationOn = true;
                else if (personalizationOn) o.Storage.Set(PzKey, "1");
                StoreVersion();
                List<string> pending;
                lock (gate) { pending = mem; mem = new List<string>(); Save(Load().Concat(pending).ToList()); }
                await FlushAsync().ConfigureAwait(false);
            }
            else if (s != ConsentStatus.Granted && was == ConsentStatus.Granted)
            {
                lock (gate) mem.Clear();
                o.Storage.Remove(QKey);
                o.Storage.Remove(AKey);
                o.Storage.Remove(PzKey);
                o.Storage.Remove(AccKey);
                o.Storage.Remove(VerKey);
                o.Storage.Remove(BuildKey);
                pendingVersion = null;
                personalizationOn = false;
                // revoke notice carries no profile data and is never stored
                try { await PostAsync(new List<string> { Make("consent.revoke", null) }).ConfigureAwait(false); } catch { }
            }
            if (s == ConsentStatus.Denied) lock (gate) mem.Clear();
        }

        /// <param name="traceparent">This event's W3C traceparent; wins over <see cref="BivrothaOptions.Traceparent"/>. An invalid one is not sent.</param>
        /// <param name="surface">This event's <c>context.surface</c> (1 to 32 characters of a-z, 0-9, _ and -); wins over <see cref="BivrothaAppContext.Surface"/>.</param>
        public async Task TrackAsync(string name, IDictionary<string, object?>? attrs = null, string? traceparent = null, string? surface = null)
        {
            if (Consent == ConsentStatus.Denied || killed) return; // kill switch: not even held
            var e = Make(name, attrs, traceparent, surface);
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
            if (account != accountId) DeviceAccount(account);
            accountId = account;
            return TrackAsync("identify");
        }

        /// <summary>Accounts linked to this device; past the cap: a fresh anonymous id (ID-4).</summary>
        void DeviceAccount(string id)
        {
            var granted = Consent == ConsentStatus.Granted;
            var list = granted
                ? (o.Storage.Get(AccKey) ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList()
                : new List<string>();
            if (list.Contains(id)) return;
            var cap = remoteCap ?? o.MaxAccountsPerDevice;
            if (cap > 0 && list.Count >= cap)
            {
                anon = Uuid.V7(DateTimeOffset.UtcNow);
                if (granted) o.Storage.Set(AKey, anon);
                list = list.Skip(list.Count - cap + 1).ToList(); // forget the oldest: stays at the cap
            }
            list.Add(id);
            if (granted) o.Storage.Set(AccKey, string.Join("\n", list));
        }

        /// <summary>Sets context.network.type: wifi, cellular, ethernet, offline or other (null: not known). Anything else is sent as other.</summary>
        public void SetNetworkType(string? type) =>
            networkType = string.IsNullOrEmpty(type) ? null : (type == "wifi" || type == "cellular" || type == "ethernet" || type == "offline" ? type : "other");

        /// <summary>The campaign of a deep link or install referrer (the utm_* of <see cref="Attribution"/>), sent as context.campaign until the session rolls. A later one replaces it.</summary>
        public void SetCampaign(IDictionary<string, object?> attrs)
        {
            var c = new Dictionary<string, object?>();
            foreach (var (dst, src) in new[] { ("source", "utm_source"), ("medium", "utm_medium"), ("name", "utm_campaign"), ("term", "utm_term"), ("content", "utm_content") })
                if (attrs.TryGetValue(src, out var v) && v is string sv && sv.Length > 0) c[dst] = sv.Length > 128 ? sv.Substring(0, 128) : sv;
            if (c.Count > 0) campaign = c;
        }

        string SubjectId => accountId ?? anon;
        string K => Uri.EscapeDataString(o.PropertyKey);
        bool CanPersonalize => Consent == ConsentStatus.Granted && personalizationOn;

        /// <summary>Profile features matching any glob ("affinity:*"); empty without personalization.</summary>
        public async Task<Dictionary<string, double>> FeaturesAsync(IList<string> patterns)
        {
            var out_ = new Dictionary<string, double>();
            if (!CanPersonalize || o.Fetcher == null) return out_;
            var url = $"{endpoint}/v1/profiles/{Uri.EscapeDataString(SubjectId)}/features?k={K}&purpose=personalization"
                + string.Concat(patterns.Select(p => "&keys=" + Uri.EscapeDataString(p)));
            var (status, body) = await GetWire(o.Fetcher, url).ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"features: status {status}");
            var doc = JsonReader.Parse(body) as Dictionary<string, object?>;
            if (doc == null || !(doc.TryGetValue("features", out var fs) && fs is List<object?> list)) return out_;
            foreach (var f in list.OfType<Dictionary<string, object?>>())
            {
                if (!(f.TryGetValue("key", out var k) && k is string key)) continue;
                // protojson omits zero-valued doubles
                if (patterns.Any(p => GlobMatch(p, key)))
                    out_[key] = f.TryGetValue("value", out var v) && v is double d ? d : 0;
            }
            return out_;
        }

        /// <summary>'affinity:*' style glob: '*' matches any run of characters.</summary>
        public static bool GlobMatch(string pattern, string s) =>
            System.Text.RegularExpressions.Regex.IsMatch(s,
                "^" + string.Join(".*", pattern.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$");

        /// <summary>
        /// The one recommend body (docs/recommendations.md); keys are sent as-is. Without consent
        /// nothing is sent ({fallback: no_consent, items: []}); without personalization the subject
        /// is left out, so the edge answers non-personally.
        /// </summary>
        public async Task<Dictionary<string, object?>> RecommendationsAsync(IDictionary<string, object?>? body = null)
        {
            if (Consent != ConsentStatus.Granted || o.Requester == null)
                return new Dictionary<string, object?> { ["fallback"] = "no_consent", ["items"] = new List<object?>() };
            var b = Copy(body);
            if (personalizationOn) b["subject"] = SubjectId;
            var (status, res) = await SendWire(o.Requester, "POST", $"{endpoint}{Routes.Recommend}?k={K}", Json.Write(b))
                .ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"recommend: status {status}");
            return JsonReader.Parse(res) as Dictionary<string, object?> ?? Copy(null);
        }

        /// <summary>
        /// What players like this one went on to do (POST /v1/lookalike, docs/lookalikes.md): aggregates
        /// over at least 50 similar past users, never ids. <paramref name="context"/> is the first request
        /// and session (referrer, utm, userAgent, landingUrl, localHour, events); <paramref name="options"/>
        /// may hold subject, consent, scope, outcomes and explain. Nothing is attached for you.
        /// </summary>
        public Task<Dictionary<string, object?>> LookalikeAsync(IDictionary<string, object?>? context = null,
            IDictionary<string, object?>? options = null)
        {
            var b = Copy(options);
            b["context"] = context;
            return PostJsonAsync(Routes.Lookalike, b, "lookalike");
        }

        /// <summary>Similarity to a seed (segment, audience, list, best_customers): score, percentile.</summary>
        public Task<Dictionary<string, object?>> LookalikeScoreAsync(string seed, IDictionary<string, object?>? options = null)
        {
            if (string.IsNullOrEmpty(seed)) throw new ArgumentException("seed is required", nameof(seed));
            var b = new Dictionary<string, object?> { ["seed"] = seed };
            foreach (var kv in Copy(options)) b[kv.Key] = kv.Value;
            return PostJsonAsync(Routes.LookalikeScore, b, "lookalikeScore");
        }

        volatile string? visitorToken;

        /// <summary>
        /// Sets the visitor token (PRO-6) your server minted for this player's anonymous id with
        /// POST /v1/visitor-tokens. It is sent as X-Bivrotha-Visitor on lookalike calls when the
        /// Requester is an IHeaderRequester (UnityWebRequestRequester is). Null clears it.
        /// </summary>
        public void SetVisitorToken(string? token) => visitorToken = token;

        Dictionary<string, string> Headers(string? visitor = null)
        {
            var h = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(o.AppId)) h["X-Bivrotha-App"] = o.AppId!;
            if (visitor != null) h["X-Bivrotha-Visitor"] = visitor;
            return h;
        }

        Task<int> PostWire(string url, string body, string? visitor = null)
        {
            var h = Headers(visitor);
            return h.Count > 0 && o.Transport is IHeaderTransport ht ? ht.PostAsync(url, body, h) : o.Transport.PostAsync(url, body);
        }

        Task<(int Status, string Body)> GetWire(IFetcher f, string url)
        {
            var h = Headers();
            return h.Count > 0 && f is IHeaderFetcher hf ? hf.GetAsync(url, h) : f.GetAsync(url);
        }

        Task<(int Status, string Body)> SendWire(IRequester r, string method, string url, string? body, string? visitor = null)
        {
            var h = Headers(visitor);
            return h.Count > 0 && r is IHeaderRequester hr ? hr.SendAsync(method, url, body, h) : r.SendAsync(method, url, body);
        }

        async Task<Dictionary<string, object?>> PostJsonAsync(string route, Dictionary<string, object?> fields, string what)
        {
            if (o.Requester == null) throw new InvalidOperationException($"{what}: no Requester configured");
            var body = fields.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
            var url = $"{endpoint}{route}?k={K}";
            var (status, res) = await SendWire(o.Requester, "POST", url, Json.Write(body), visitorToken)
                .ConfigureAwait(false);
            if (status < 200 || status >= 300)
            {
                throw BivrothaException.From(what, status, res);
            }
            return JsonReader.Parse(res) as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        }

        /// <summary>
        /// Re-ranks candidate item ids for this user; empty without personalization. To rank by attributes, call
        /// RecommendationsAsync with "candidates": [{id, brand, size, category, price}]; its "removed" lists
        /// {id, reason} for candidates left out.
        /// </summary>
        public async Task<List<object?>> RecommendAsync(IList<string> candidateIds, int limit = 6)
        {
            if (!CanPersonalize) return new List<object?>();
            var r = await RecommendationsAsync(new Dictionary<string, object?>
                { ["candidateIds"] = candidateIds.Cast<object?>().ToList(), ["limit"] = limit }).ConfigureAwait(false);
            return r.TryGetValue("items", out var items) && items is List<object?> l ? l : new List<object?>();
        }

        /// <summary>
        /// The user's profile document (GET /v1/profiles/{subject}): only granted purposes, never
        /// identifiers. Null without personalization consent or a fetcher.
        /// </summary>
        public async Task<Dictionary<string, object?>?> ProfileAsync(IList<string>? include = null,
            IList<string>? keys = null, bool explain = false)
        {
            if (!CanPersonalize || o.Fetcher == null) return null;
            var url = $"{endpoint}/v1/profiles/{Uri.EscapeDataString(SubjectId)}?k={K}&purpose=personalization";
            if (include != null && include.Count > 0) url += "&include=" + Uri.EscapeDataString(string.Join(",", include));
            if (keys != null && keys.Count > 0) url += "&keys=" + Uri.EscapeDataString(string.Join(",", keys));
            if (explain) url += "&explain=1";
            var (status, body) = await GetWire(o.Fetcher, url).ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"profile: status {status}");
            return JsonReader.Parse(body) as Dictionary<string, object?>;
        }

        /// <summary>The user's stated preferences; only analytics consent is needed. Null before it.</summary>
        public Task<Dictionary<string, object?>?> GetPreferencesAsync() => PrefsAsync("GET", null);

        /// <summary>Sets preferences; a null value clears one key.</summary>
        public Task<Dictionary<string, object?>?> SetPreferencesAsync(IDictionary<string, object?> values) =>
            PrefsAsync("PUT", Json.Write(new Dictionary<string, object?> { ["values"] = Copy(values) }));

        /// <summary>Sets the <c>sizes</c> preference: the person's sizes per garment domain and sizing system.</summary>
        public Task<Dictionary<string, object?>?> SetSizesAsync(IEnumerable<SizeEntry> sizes) =>
            SetPreferencesAsync(new Dictionary<string, object?> { ["sizes"] = sizes.Select(s => (object?)s.ToWire()).ToList() });

        /// <summary>Clears every stated preference.</summary>
        public Task<Dictionary<string, object?>?> ClearPreferencesAsync() => PrefsAsync("DELETE", null);

        async Task<Dictionary<string, object?>?> PrefsAsync(string method, string? body)
        {
            if (Consent != ConsentStatus.Granted || o.Requester == null) return null;
            var url = $"{endpoint}/v1/profiles/{Uri.EscapeDataString(SubjectId)}/preferences?k={K}";
            var (status, res) = await SendWire(o.Requester, method, url, body).ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"preferences: status {status}");
            return JsonReader.Parse(res) as Dictionary<string, object?>;
        }

        /// <summary>
        /// Native in-app channel: unread journey messages, newest first. Sending already required the
        /// journey's consent purpose, so reading needs only consent (a stable id). Empty before it.
        /// </summary>
        public async Task<List<Dictionary<string, object?>>> MessagesAsync(int? limit = null)
        {
            if (Consent != ConsentStatus.Granted || o.Fetcher == null) return new List<Dictionary<string, object?>>();
            var url = $"{endpoint}{MsgPath()}?k={K}" + (limit.HasValue ? $"&limit={limit.Value}" : "");
            var (status, body) = await GetWire(o.Fetcher, url).ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"messages: status {status}");
            var doc = JsonReader.Parse(body) as Dictionary<string, object?>;
            return doc != null && doc.TryGetValue("messages", out var m) && m is List<object?> list
                ? list.OfType<Dictionary<string, object?>>().ToList()
                : new List<Dictionary<string, object?>>();
        }

        /// <summary>Marks messages read once shown or dismissed; returns how many changed.</summary>
        public async Task<int> MarkReadAsync(IList<string> ids)
        {
            if (Consent != ConsentStatus.Granted || o.Requester == null || ids.Count == 0) return 0;
            var body = Json.Write(new Dictionary<string, object?> { ["ids"] = ids.Take(100).ToList() });
            var (status, res) = await SendWire(o.Requester, "POST", $"{endpoint}{MsgPath()}/read?k={K}", body)
                .ConfigureAwait(false);
            if (status < 200 || status >= 300) throw new InvalidOperationException($"messages: status {status}");
            return JsonReader.Parse(res) is Dictionary<string, object?> d && d.TryGetValue("read", out var n) && n is double x
                ? (int)x : 0;
        }

        string MsgPath() => Routes.Messages.Replace("{subject}", Uri.EscapeDataString(SubjectId));

        static Dictionary<string, object?> Copy(IDictionary<string, object?>? d) =>
            d != null ? new Dictionary<string, object?>(d) : new Dictionary<string, object?>();

        /// <summary>Records a screen view (screen, plus the previous one as from).</summary>
        public Task ScreenAsync(string name, IDictionary<string, object?>? attrs = null)
        {
            var a = Copy(attrs);
            a["screen"] = name;
            if (screenName != null) a["from"] = screenName;
            screenName = name;
            return TrackAsync("screen_view", a);
        }

        /// <summary>Records the push token (provider: apns, fcm, ...) after consent.</summary>
        public Task SetPushTokenAsync(string token, string provider)
        {
            lastPush = (token, provider);
            return TrackAsync("$push_token",
                new Dictionary<string, object?> { ["provider"] = provider, ["token"] = token });
        }

        /// <summary>Switches the token last given to SetPushTokenAsync off (false) or on (true); the token is kept. Nothing is sent before a token was registered.</summary>
        public Task SetPushSubscribedAsync(bool subscribed)
        {
            if (lastPush == null) return Task.CompletedTask;
            var last = lastPush.Value;
            return TrackAsync("$push_token", new Dictionary<string, object?>
                { ["provider"] = last.Provider, ["token"] = last.Token, ["subscribed"] = subscribed });
        }

        /// <summary>The notification's data in the shapes push libraries hand over: the first dictionary that holds bivrotha_message_id.</summary>
        static IDictionary? PushData(object? payload)
        {
            var queue = new List<object?> { payload };
            for (var i = 0; i < queue.Count && i < 64; i++) // each dictionary queues six slots, null or not: 8 stopped before content.data
            {
                if (!(queue[i] is IDictionary d)) continue;
                if (d.Contains("bivrotha_message_id") && d["bivrotha_message_id"] is string) return d;
                foreach (var k in new[] { "data", "userInfo", "response", "notification", "request", "content" })
                    queue.Add(d.Contains(k) ? d[k] : null);
            }
            return null;
        }

        static Dictionary<string, object?> PushAttrs(IDictionary d)
        {
            var a = new Dictionary<string, object?> { ["message_id"] = d["bivrotha_message_id"] };
            foreach (var k in new[] { "campaign_id", "journey_id" })
                if (d.Contains(k) && d[k] is string v && v.Length > 0) a[k] = v;
            return a;
        }

        /// <summary>Reports push_opened with the message and journey ids and the step, from the notification's data. False, sending nothing, for a notification Bivrotha did not send.</summary>
        public async Task<bool> TrackPushOpenedAsync(object? payload)
        {
            var d = PushData(payload);
            if (d == null) return false;
            var a = PushAttrs(d);
            a.Remove("campaign_id");
            if (d.Contains("step") && d["step"] is string st && st.Length > 0) a["step"] = st;
            await TrackAsync("push_opened", a).ConfigureAwait(false);
            return true;
        }

        /// <summary>Reports that a notification reached the device: push_received with the message, campaign and journey ids (channel: push). False, sending nothing, for a notification Bivrotha did not send.</summary>
        public async Task<bool> PushReceivedAsync(object? payload)
        {
            var d = PushData(payload);
            if (d == null) return false;
            var a = PushAttrs(d);
            a["channel"] = "push";
            await TrackAsync("push_received", a).ConfigureAwait(false);
            return true;
        }

        /// <summary>Reports that the person opened the app from a notification: push_opened with the ids (and action when a button was pressed), then app_opened with from: push. False, sending nothing, for a notification Bivrotha did not send.</summary>
        public async Task<bool> PushOpenedAsync(object? payload, string? action = null)
        {
            var d = PushData(payload);
            if (d == null) return false;
            var a = PushAttrs(d);
            if (!string.IsNullOrEmpty(action)) a["action"] = action;
            await TrackAsync("push_opened", a).ConfigureAwait(false);
            await TrackAsync("app_opened", new Dictionary<string, object?> { ["from"] = "push" }).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// First start of this install: app_installed; a different version or build than the last start:
        /// app_updated {previous_version, previous_build}. Version and build default to the options' Context
        /// (Application.version in Unity, which has no build number) and are kept in Storage once consent is
        /// granted (until then in memory). Returns "installed", "updated" or null.
        /// </summary>
        public async Task<string?> TrackInstallOrUpdateAsync(string? version = null, string? build = null)
        {
            var ver = version ?? o.Context?.AppVersion ?? "";
            var bld = build ?? o.Context?.AppBuild ?? "";
            if (ver.Length == 0 && bld.Length == 0) return null; // nothing to compare: say nothing
            var lastV = o.Storage.Get(VerKey);
            var lastB = o.Storage.Get(BuildKey);
            string? sent = null;
            if (lastV == null && lastB == null)
            {
                await TrackAsync("app_installed").ConfigureAwait(false);
                sent = "installed";
            }
            else if ((lastV ?? "") != ver || (lastB ?? "") != bld)
            {
                var a = new Dictionary<string, object?>();
                if (!string.IsNullOrEmpty(lastV)) a["previous_version"] = lastV;
                if (!string.IsNullOrEmpty(lastB)) a["previous_build"] = lastB;
                await TrackAsync("app_updated", a).ConfigureAwait(false);
                sent = "updated";
            }
            pendingVersion = (ver, bld);
            StoreVersion();
            return sent;
        }

        /// <summary>Writes the version seen at start once consent is granted.</summary>
        void StoreVersion()
        {
            if (pendingVersion == null || Consent != ConsentStatus.Granted) return;
            var p = pendingVersion.Value;
            pendingVersion = null;
            o.Storage.Set(VerKey, p.Version);
            o.Storage.Set(BuildKey, p.Build);
        }

        /// <summary>Tracks deep_link_opened with utm_* attribution only.</summary>
        public Task OpenUrlAsync(string url) => TrackAsync("deep_link_opened", Attribution(url));

        static readonly string[] CampaignKeys =
            { "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content" };

        public static Dictionary<string, object?> Attribution(string url)
        {
            var outp = new Dictionary<string, object?>();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return outp;
            outp["link"] = u.GetLeftPart(UriPartial.Path);
            foreach (var kv in u.Query.TrimStart('?').Split('&'))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                var k = Uri.UnescapeDataString(kv.Substring(0, eq)).ToLowerInvariant();
                var v = Uri.UnescapeDataString(kv.Substring(eq + 1).Replace('+', ' '));
                if (CampaignKeys.Contains(k) && v.Length > 0) outp[k] = v;
            }
            return outp;
        }

        /// <summary>Links a previous id (e.g. pre-login anonymous id) to this subject.</summary>
        public Task AliasAsync(string previousId) =>
            TrackAsync("alias", new Dictionary<string, object?> { ["previousId"] = previousId });

        /// <summary>Associates the user with a group; later events carry $group_id.</summary>
        public Task GroupAsync(string id, IDictionary<string, object?>? traits = null)
        {
            groupId = id;
            var t = Copy(traits);
            t["groupId"] = id;
            return TrackAsync("group", t);
        }

        public bool Personalization => personalizationOn;

        /// <summary>Grants or withdraws the personalization purpose (recommendations, profile and preferences).</summary>
        public void SetPersonalization(bool on)
        {
            personalizationOn = on;
            if (Consent != ConsentStatus.Granted) return;
            if (on) o.Storage.Set(PzKey, "1"); else o.Storage.Remove(PzKey);
        }

        /// <summary>
        /// Fetches the property's remote SDK config. enabled: false is the kill switch: queued
        /// events are purged and nothing is tracked until a later config re-enables it.
        /// </summary>
        public async Task<Dictionary<string, object?>> RefreshConfigAsync()
        {
            if (o.Fetcher == null) throw new InvalidOperationException("Fetcher is required");
            var url = $"{endpoint}{Routes.SdkConfig}?k={Uri.EscapeDataString(o.PropertyKey)}";
            var (status, body) = await GetWire(o.Fetcher, url).ConfigureAwait(false);
            if (status < 200 || status >= 300)
                throw new InvalidOperationException($"sdk-config: status {status}");
            var cfg = JsonReader.Parse(body) as Dictionary<string, object?> ?? Copy(null);
            killed = cfg.TryGetValue("enabled", out var en) && en is false;
            remoteCap = cfg.TryGetValue("maxAccountsPerDevice", out var cap) && cap is double c ? (int)c : (int?)null;
            // the property's session timeout (event policy, 60 to 86400 s) wins over the option, so client and engine agree
            remoteSessionTimeout = cfg.TryGetValue("sessionTimeoutSeconds", out var st) && st is double sd && sd >= 60 && sd <= 86400 ? (int)sd : (int?)null;
            if (killed) { lock (gate) mem.Clear(); o.Storage.Remove(QKey); }
            return cfg;
        }

        public void Reset()
        {
            groupId = null;
            accountId = null;
            sessionId = null;
            campaign = null;
            anon = Uuid.V7(DateTimeOffset.UtcNow);
            lock (gate) mem.Clear();
            o.Storage.Remove(QKey);
            if (Consent == ConsentStatus.Granted) o.Storage.Set(AKey, anon);
        }

        /// <summary>Sends queued batches until empty or a transient failure; at-least-once, eventId dedupes.</summary>
        public async Task FlushAsync()
        {
            // retryNotBefore: the server asked for a wait (Retry-After / retryAfter); nothing leaves before it passes
            lock (gate) { if (Consent != ConsentStatus.Granted || sending || Now() < retryNotBefore) return; sending = true; }
            try
            {
                for (;;)
                {
                    List<string> batch;
                    lock (gate) batch = Load().Take(o.BatchSize).ToList();
                    if (batch.Count == 0) return;
                    TransportAnswer ans;
                    try { ans = await PostAsync(batch).ConfigureAwait(false); }
                    catch { return; } // offline: keep on disk, retry on next flush
                    if (ans.Status < 200 || ans.Status >= 300)
                    {
                        // An answer that is not retryable (the body says so; else a 4xx other than 408/429) is permanent: drop it.
                        var err = BivrothaException.From("send", ans.Status, ans.Body, ans.RetryAfterHeader);
                        if (err is QuotaExceededException quota)
                        {
                            // OP-45: keep the queue, send nothing until resetsAt (one flush after it goes out)
                            if (DateTimeOffset.TryParse(quota.ResetsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at > Now())
                                lock (gate) retryNotBefore = at;
                            if (!quotaWarned)
                            {
                                quotaWarned = true;
                                System.Diagnostics.Trace.TraceWarning("bivrotha: the plan's quota is used up; events are kept and sending stops until the quota resets");
                            }
                            return;
                        }
                        // a refusal of the write proof keeps the events for the next flush (EV-23)
                        if (ans.Status < 400 || err.Retryable || (o.VisitorTokenProvider != null && VisitorRefused(ans)))
                        {
                            if (err.RetryAfter is int w) lock (gate) retryNotBefore = Now().AddSeconds(w);
                            return;
                        }
                    }
                    lock (gate) { retryNotBefore = DateTimeOffset.MinValue; Save(Load().Skip(batch.Count).ToList()); }
                }
            }
            finally { lock (gate) sending = false; }
        }

        DateTimeOffset Now() => o.Now?.Invoke() ?? DateTimeOffset.UtcNow;

        void Trim(List<string> q) { if (q.Count > o.MaxQueue) q.RemoveRange(0, q.Count - o.MaxQueue); }

        async Task<TransportAnswer> PostAsync(List<string> events)
        {
            var url = $"{endpoint}{Routes.Batch}?k={Uri.EscapeDataString(o.PropertyKey)}";
            var body = ToWireBatch(events, Now());
            if (o.VisitorTokenProvider == null) return await SendBatchAsync(url, body, null).ConfigureAwait(false);
            // Write proof (EV-23): send the provider's token; on visitor_token_required / _invalid ask for a
            // new one and send the same batch once more.
            var first = await SendBatchAsync(url, body, await ProviderTokenAsync(false).ConfigureAwait(false)).ConfigureAwait(false);
            return VisitorRefused(first) ? await SendBatchAsync(url, body, await ProviderTokenAsync(true).ConfigureAwait(false)).ConfigureAwait(false) : first;
        }

        async Task<TransportAnswer> SendBatchAsync(string url, string body, string? visitor)
        {
            var h = Headers(visitor);
            if (h.Count > 0 && o.Transport is IHeaderBodyTransport hbt) return await hbt.SendAsync(url, body, h).ConfigureAwait(false);
            if (o.Transport is IBodyTransport bt) return await bt.SendAsync(url, body).ConfigureAwait(false);
            return new TransportAnswer(await PostWire(url, body, visitor).ConfigureAwait(false));
        }

        string? providedToken;

        /// <summary>The cached provider token until it expires (<c>v1.&lt;expiry epoch seconds&gt;.&lt;sig&gt;</c>), else a new one.</summary>
        async Task<string?> ProviderTokenAsync(bool renew)
        {
            var cached = providedToken;
            var parts = cached?.Split('.');
            var valid = parts != null && parts.Length > 1 && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exp)
                && exp > Now().ToUnixTimeSeconds();
            if (!renew && valid) return cached;
            string a; lock (gate) a = anon;
            return providedToken = await o.VisitorTokenProvider!(a).ConfigureAwait(false);
        }

        static bool VisitorRefused(TransportAnswer a) =>
            (a.Status == 401 || a.Status == 403)
            && (BivrothaException.From("send", a.Status, a.Body, null).Code is var code
                && (code == "visitor_token_required" || code == "visitor_token_invalid"));

        List<string> Load() =>
            (o.Storage.Get(QKey) ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        void Save(List<string> q) => o.Storage.Set(QKey, string.Join("\n", q));

        /// <summary>The session id events carry: the host's own, else a new one after the timeout without an event (EV-22).</summary>
        string TouchSession(DateTimeOffset now)
        {
            if (o.SessionId != null) { try { var h = o.SessionId(); if (!string.IsNullOrEmpty(h)) return h; } catch (Exception) { } }
            lock (gate)
            {
                var timeout = remoteSessionTimeout is int s ? TimeSpan.FromSeconds(s) : o.SessionTimeout;
                if (sessionId == null || now - sessionAt > timeout)
                {
                    if (sessionId != null) campaign = null; // a new session starts without the old one's campaign
                    sessionId = Uuid.V7(now);
                }
                sessionAt = now;
                return sessionId;
            }
        }

        /// <summary>The typed context (EV-21): the closed set of keys the edge accepts.</summary>
        Dictionary<string, object?> BuildContext(string name, DateTimeOffset now, string? surface = null)
        {
            var context = new Dictionary<string, object?>();
            if (o.Locale != null) context["locale"] = o.Locale;
            var c = o.Context;
            if (!string.IsNullOrEmpty(surface)) context["surface"] = surface;
            if (c != null)
            {
                if (!context.ContainsKey("surface") && !string.IsNullOrEmpty(c.Surface)) context["surface"] = c.Surface;
                var app = new Dictionary<string, object?>();
                Put(app, "name", c.AppName); Put(app, "version", c.AppVersion); Put(app, "build", c.AppBuild);
                Put(app, "namespace", c.AppNamespace); Put(app, "installSource", c.InstallSource);
                if (app.Count > 0) context["app"] = app;
                var os = new Dictionary<string, object?>();
                Put(os, "name", c.OsName); Put(os, "version", c.OsVersion);
                if (os.Count > 0) context["os"] = os;
                var dev = new Dictionary<string, object?>();
                Put(dev, "model", c.DeviceModel); Put(dev, "manufacturer", c.DeviceManufacturer); Put(dev, "type", c.DeviceType);
                if (dev.Count > 0) context["device"] = dev;
            }
            if (networkType != null) context["network"] = new Dictionary<string, object?> { ["type"] = networkType };
            if (name == "consent.revoke") return context; // the revoke notice carries no session, screen or campaign
            context["sessionId"] = TouchSession(now);
            var scr = new Dictionary<string, object?>();
            if (c != null && c.ScreenWidth > 0 && c.ScreenHeight > 0) { scr["width"] = c.ScreenWidth; scr["height"] = c.ScreenHeight; }
            if (c != null && c.ScreenDensity > 0) scr["density"] = c.ScreenDensity;
            Put(scr, "name", screenName);
            if (scr.Count > 0) context["screen"] = scr;
            if (campaign != null) context["campaign"] = campaign;
            return context;
        }

        static void Put(Dictionary<string, object?> d, string k, string? v) { if (!string.IsNullOrEmpty(v)) d[k] = v; }

        /// <summary>The traceparent when it is valid W3C trace context (lowercase hex, version not ff, ids not all zero), else null (DX-107).</summary>
        public static string? ValidTraceparent(string? v)
        {
            if (v == null || v.Length != 55 || v[2] != '-' || v[35] != '-' || v[52] != '-' || v.StartsWith("ff-", StringComparison.Ordinal)) return null;
            for (var i = 0; i < v.Length; i++)
            {
                if (i == 2 || i == 35 || i == 52) continue;
                if (!((v[i] >= '0' && v[i] <= '9') || (v[i] >= 'a' && v[i] <= 'f'))) return null;
            }
            if (v.Substring(3, 32).Trim('0').Length == 0 || v.Substring(36, 16).Trim('0').Length == 0) return null;
            return v;
        }

        /// <summary>
        /// The body of one POST /v1/batch (EV-20): fields every event shares go once in "defaults" (a single event hoists
        /// nothing) with one "sentAt", the clock when the batch is sent, never when an event was queued, so the edge can
        /// remove clock skew from each occurredAt. Queued events stay in the long form, so a queue written by an older
        /// SDK sends the same way.
        /// </summary>
        public static string ToWireBatch(IList<string> events, DateTimeOffset sentAt)
        {
            var evs = events.Select(e => JsonReader.Parse(e) as Dictionary<string, object?> ?? new Dictionary<string, object?>()).ToList();
            var defaults = new Dictionary<string, object?> { ["sentAt"] = sentAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) };
            if (evs.Count >= 2)
            {
                foreach (var key in new[] { "purposes", "consentRef" })
                {
                    if (!evs[0].TryGetValue(key, out var first) || first == null) continue;
                    var js = Json.Write(first);
                    if (!evs.All(e => e.TryGetValue(key, out var v) && Json.Write(v) == js)) continue;
                    defaults[key] = first;
                    foreach (var e in evs) e.Remove(key);
                }
                foreach (var key in new[] { "context", "subject", "provenance" })
                {
                    if (!(evs[0].TryGetValue(key, out var f) && f is Dictionary<string, object?> fd)) continue;
                    if (!evs.All(e => e.TryGetValue(key, out var v) && v is Dictionary<string, object?>)) continue;
                    var shared = new Dictionary<string, object?>();
                    foreach (var kv in fd)
                    {
                        var js = Json.Write(kv.Value);
                        if (evs.All(e => ((Dictionary<string, object?>)e[key]!).TryGetValue(kv.Key, out var v) && Json.Write(v) == js)) shared[kv.Key] = kv.Value;
                    }
                    if (shared.Count == 0) continue;
                    defaults[key] = shared;
                    foreach (var e in evs)
                    {
                        var rest = (Dictionary<string, object?>)e[key]!;
                        foreach (var sk in shared.Keys) rest.Remove(sk);
                        if (rest.Count == 0) e.Remove(key);
                    }
                }
            }
            return Json.Write(new Dictionary<string, object?> { ["events"] = evs, ["defaults"] = defaults });
        }

        /// <summary>
        /// A deterministic event id (EV-18): a UUIDv5 whose namespace is UUIDv5(DNS namespace, <paramref name="ns"/>) and whose
        /// name is <paramref name="parts"/> joined with U+001F, as UTF-8. Use the ids of the fact itself as the parts, so every
        /// system that reports the fact derives the same id. Parts must not contain U+001F.
        /// </summary>
        public static string EventIdFrom(string ns, params string[] parts)
        {
            if (string.IsNullOrEmpty(ns)) throw new ArgumentException("namespace must be a non-empty string", nameof(ns));
            var dns = new byte[] { 0x6b, 0xa7, 0xb8, 0x10, 0x9d, 0xad, 0x11, 0xd1, 0x80, 0xb4, 0x00, 0xc0, 0x4f, 0xd4, 0x30, 0xc8 };
            var id = Uuid5(Uuid5(dns, ns), string.Join("\u001f", parts));
            var h = string.Concat(id.Select(x => x.ToString("x2")));
            return $"{h.Substring(0, 8)}-{h.Substring(8, 4)}-{h.Substring(12, 4)}-{h.Substring(16, 4)}-{h.Substring(20)}";
        }

        // RFC 4122 name-based UUID, version 5: SHA-1 of the namespace bytes followed by the name.
        static byte[] Uuid5(byte[] ns, string name)
        {
            var nm = Encoding.UTF8.GetBytes(name);
            var buf = new byte[16 + nm.Length];
            Buffer.BlockCopy(ns, 0, buf, 0, 16);
            Buffer.BlockCopy(nm, 0, buf, 16, nm.Length);
            byte[] hash;
            using (var sha = System.Security.Cryptography.SHA1.Create()) hash = sha.ComputeHash(buf);
            var id = new byte[16];
            Buffer.BlockCopy(hash, 0, id, 0, 16);
            id[6] = (byte)((id[6] & 0x0f) | 0x50);
            id[8] = (byte)((id[8] & 0x3f) | 0x80);
            return id;
        }

        string Make(string name, IDictionary<string, object?>? attrs, string? traceparent = null, string? surface = null)
        {
            var now = o.Now?.Invoke() ?? DateTimeOffset.UtcNow;
            var subject = new Dictionary<string, object?> { ["propertyIdScoped"] = anon };
            if (accountId != null) subject["accountId"] = accountId;
            var grouped = groupId != null && name != "consent.revoke";
            if (grouped && (attrs == null || !attrs.ContainsKey("$group_id")))
            {
                attrs = Copy(attrs);
                attrs["$group_id"] = groupId;
            }
            var context = BuildContext(name, now, surface);
            // a per-event traceparent wins over the app's; a throwing option sends none, and the event is still sent
            string? tp = null;
            try { tp = ValidTraceparent(traceparent ?? o.Traceparent?.Invoke()); } catch (Exception) { }
            var ev = new Dictionary<string, object?>
            {
                ["eventId"] = Uuid.V7(now), ["eventName"] = name,
                ["occurredAt"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["subject"] = subject,
                // the edge rejects events without a purpose; events only leave after analytics consent
                ["purposes"] = new[] { "PURPOSE_ANALYTICS" },
                // context is a closed proto message on the edge: unknown keys reject the whole event
                ["context"] = context,
                ["attributes"] = attrs ?? new Dictionary<string, object?>(),
                ["provenance"] = new Dictionary<string, object?> { ["sdk"] = "bivrotha-unity", ["sdkVersion"] = SdkVersion },
            };
            if (tp != null) ev["traceparent"] = tp;
            return Json.Write(ev);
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

    /// <summary>Minimal JSON reader (numbers as double).</summary>
    public static class JsonReader
    {
        public static object? Parse(string src) { var i = 0; return Value(src, ref i); }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static string Str(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (s[i] != '"')
            {
                if (s[i] == '\\')
                {
                    i++;
                    switch (s[i])
                    {
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            var hex = s.Substring(i + 1, 4);
                            sb.Append((char)int.Parse(hex, NumberStyles.HexNumber));
                            i += 4;
                            break;
                        default: sb.Append(s[i]); break;
                    }
                }
                else sb.Append(s[i]);
                i++;
            }
            i++;
            return sb.ToString();
        }

        static object? Value(string s, ref int i)
        {
            Ws(s, ref i);
            switch (s[i])
            {
                case '{':
                {
                    i++;
                    var m = new Dictionary<string, object?>();
                    Ws(s, ref i);
                    if (s[i] == '}') { i++; return m; }
                    while (true)
                    {
                        Ws(s, ref i);
                        var k = Str(s, ref i);
                        Ws(s, ref i);
                        i++; // ':'
                        m[k] = Value(s, ref i);
                        Ws(s, ref i);
                        if (s[i++] == '}') return m;
                    }
                }
                case '[':
                {
                    i++;
                    var l = new List<object?>();
                    Ws(s, ref i);
                    if (s[i] == ']') { i++; return l; }
                    while (true)
                    {
                        l.Add(Value(s, ref i));
                        Ws(s, ref i);
                        if (s[i++] == ']') return l;
                    }
                }
                case '"': return Str(s, ref i);
                default:
                {
                    var j = i;
                    while (i < s.Length && ",}] \n\r\t".IndexOf(s[i]) < 0) i++;
                    var t = s.Substring(j, i - j);
                    if (t == "true") return true;
                    if (t == "false") return false;
                    if (t == "null") return null;
                    return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
                }
            }
        }
    }
}
