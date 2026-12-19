using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Bivrotha.Unity;
using Xunit;

public class MobileConformanceTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.GetDirectoryName(here)!;

    static readonly JsonElement Root = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("mobile");
    static readonly JsonElement Cases = Root.GetProperty("cases");

    // A case that `requires` an ability (for example "timer": a fake clock) is skipped: this runner has none.
    public static IEnumerable<object[]> Names() => Cases.EnumerateArray()
        .Where(c => !c.TryGetProperty("requires", out _))
        .Select(c => new object[] { c.GetProperty("name").GetString()! });

    sealed class Mem : IStorage
    {
        public readonly Dictionary<string, string> M = new();
        public string? Get(string k) => M.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => M[k] = v;
        public void Remove(string k) => M.Remove(k);
    }

    sealed class Edge : IHeaderTransport
    {
        public string Net = "ok";
        public readonly List<string?> AppHeaders = new();
        public Task<int> PostAsync(string url, string body, IDictionary<string, string> headers)
        {
            var n = Sent.Count;
            var t = PostAsync(url, body);
            if (Sent.Count > n) AppHeaders.Add(headers.TryGetValue("X-Bivrotha-App", out var v) ? v : null);
            return t;
        }
        public readonly List<(string Url, string[] Names, JsonElement Body)> Sent = new();
        public Task<int> PostAsync(string url, string body)
        {
            if (Net == "offline") throw new Exception("offline");
            if (Net == "503") return Task.FromResult(503); // only accepted batches are recorded
            var b = JsonDocument.Parse(body).RootElement;
            Sent.Add((url, b.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("eventName").GetString()!).ToArray(), b));
            return Task.FromResult(200);
        }
    }

    static BivrothaClient Make(Mem s, Edge e) => new(new BivrothaOptions { PropertyKey = "pk", Storage = s, Transport = e, Endpoint = "https://e" });

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Conformance(string name)
    {
        var c = Cases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var s = new Mem();
        var edge = new Edge();
        var cl = Make(s, edge);
        foreach (var st in c.GetProperty("steps").EnumerateArray())
        {
            var state = st.TryGetProperty("state", out var v) ? v.GetString() : null;
            switch (st.GetProperty("do").GetString())
            {
                case "track":
                    var times = st.TryGetProperty("times", out var n) ? n.GetInt32() : 1;
                    for (var i = 0; i < times; i++) await cl.TrackAsync(st.GetProperty("name").GetString()!);
                    break;
                case "flush": await cl.FlushAsync(); break;
                case "consent": await cl.SetConsentAsync(state == "granted" ? ConsentStatus.Granted : ConsentStatus.Denied); break;
                case "net": edge.Net = state!; break;
                case "restart": cl = Make(s, edge); break;
                default: throw new InvalidOperationException("unknown step");
            }
        }
        var want = c.GetProperty("expect");
        if (want.TryGetProperty("sent", out var sentW))
            Assert.Equal(sentW.EnumerateArray().Select(b => string.Join(",", b.EnumerateArray().Select(x => x.GetString()))),
                         edge.Sent.Select(x => string.Join(",", x.Names)));
        if (want.TryGetProperty("sentCounts", out var counts))
            Assert.Equal(counts.EnumerateArray().Select(x => x.GetInt32()), edge.Sent.Select(x => x.Names.Length));
        var inv = Root.GetProperty("invariants");
        foreach (var ev in edge.Sent.SelectMany(x => x.Body.GetProperty("events").EnumerateArray()))
        {
            Assert.Matches(inv.GetProperty("eventId").GetString()!, ev.GetProperty("eventId").GetString());
            Assert.Contains(inv.GetProperty("purpose").GetString(), ev.GetProperty("purposes").EnumerateArray().Select(p => p.GetString()));
            Assert.Equal(inv.GetProperty("schemaVersion").GetInt32(), ev.GetProperty("schemaVersion").GetInt32());
        }
        if (want.TryGetProperty("path", out var p)) Assert.Equal("https://e" + p.GetString(), edge.Sent[0].Url);
        if (want.TryGetProperty("storageEmpty", out var se) && se.GetBoolean()) Assert.Empty(s.M);
        if (want.TryGetProperty("queueEmpty", out var qe) && qe.GetBoolean()) Assert.True(string.IsNullOrEmpty(s.Get("bvr_q")));
    }

    // The app id header (EV-70): sdk/conformance.json "appId" section; a case naming `sdks` without unity is skipped.
    static readonly JsonElement AppCases = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("appId").GetProperty("cases");

    public static IEnumerable<object[]> AppNames() => AppCases.EnumerateArray()
        .Where(c => !c.TryGetProperty("sdks", out var l) || l.EnumerateArray().Any(x => x.GetString() == "unity"))
        .Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(AppNames))]
    public async Task AppIdHeader(string name)
    {
        var c = AppCases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var edge = new Edge();
        var id = c.GetProperty("appId");
        var cl = new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = "pk", Storage = new Mem(), Transport = edge, Endpoint = "https://e",
            AppId = id.ValueKind == JsonValueKind.Null ? null : id.GetString(),
        });
        foreach (var st in c.GetProperty("steps").EnumerateArray())
        {
            var state = st.TryGetProperty("state", out var v) ? v.GetString() : null;
            switch (st.GetProperty("do").GetString())
            {
                case "track": await cl.TrackAsync(st.GetProperty("name").GetString()!); break;
                case "flush": await cl.FlushAsync(); break;
                case "consent": await cl.SetConsentAsync(state == "granted" ? ConsentStatus.Granted : ConsentStatus.Denied); break;
                default: throw new InvalidOperationException("unknown step");
            }
        }
        var want = c.GetProperty("expect").GetProperty("header");
        Assert.NotEmpty(edge.AppHeaders);
        foreach (var h in edge.AppHeaders) Assert.Equal(want.ValueKind == JsonValueKind.Null ? null : want.GetString(), h);
    }

    [Fact]
    public async Task WireShapeAndIdentify()
    {
        var edge = new Edge();
        var cl = Make(new Mem(), edge);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.IdentifyAsync("acct-1");
        await cl.TrackAsync("buy", new Dictionary<string, object?> { ["n"] = 1.5, ["s"] = "a\"\n", ["l"] = new[] { 1, 2 }, ["ok"] = true });
        await cl.FlushAsync();
        var ev = edge.Sent[0].Body.GetProperty("events");
        Assert.Equal("acct-1", ev[0].GetProperty("subject").GetProperty("accountId").GetString());
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", ev[1].GetProperty("eventId").GetString());
        Assert.Equal("a\"\n", ev[1].GetProperty("attributes").GetProperty("s").GetString());
        Assert.Equal(1.5, ev[1].GetProperty("attributes").GetProperty("n").GetDouble());
        Assert.Equal("bivrotha-unity", ev[1].GetProperty("provenance").GetProperty("sdk").GetString());
    }

    [Fact]
    public async Task SessionsSplitOnLongBackgroundAndCarryScenes()
    {
        var edge = new Edge();
        var cl = Make(new Mem(), edge);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        var t = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var st = new SessionTracker(cl, () => t);
        await st.Start();
        var first = st.SessionId;
        await st.SceneLoaded("Menu", "single");
        t = t.AddSeconds(10); await st.Pause();
        t = t.AddMinutes(5); await st.Resume();   // short break: same session
        Assert.Equal(first, st.SessionId);
        t = t.AddSeconds(5); await st.Pause();
        t = t.AddMinutes(31); await st.Resume();  // long break: new session
        Assert.NotEqual(first, st.SessionId);
        t = t.AddSeconds(2); await st.Quit();
        await cl.FlushAsync();
        var evs = edge.Sent.SelectMany(x => x.Body.GetProperty("events").EnumerateArray()).ToList();
        Assert.Equal(new[] { "session_start", "scene_loaded", "session_end", "session_start", "session_end" },
                     evs.Select(e => e.GetProperty("eventName").GetString()));
        Assert.Equal(first, evs[1].GetProperty("attributes").GetProperty("session_id").GetString());
        Assert.Equal(15.0, evs[2].GetProperty("attributes").GetProperty("duration_s").GetDouble());
        Assert.False(evs[3].GetProperty("attributes").GetProperty("cold").GetBoolean());
        Assert.Equal(2.0, evs[4].GetProperty("attributes").GetProperty("duration_s").GetDouble());
        Assert.Null(st.SessionId);
    }

    [Fact]
    public void PrivacyManifestDeclaresNoTracking()
    {
        var p = Path.Combine(Here(), "../Runtime/Plugins/iOS/PrivacyInfo.xcprivacy");
        var text = File.ReadAllText(p);
        Assert.Matches(@"<key>NSPrivacyTracking</key>\s*<false/>", text);
        Assert.Contains("NSPrivacyCollectedDataTypeProductInteraction", text);
    }

    [Fact]
    public void FileStorageRoundTrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bvr-" + Guid.NewGuid());
        var f = new FileStorage(dir);
        Assert.Null(f.Get("k"));
        f.Set("k", "v"); f.Set("k", "w");
        Assert.Equal("w", new FileStorage(dir).Get("k"));
        f.Remove("k");
        Assert.Null(f.Get("k"));
        Directory.Delete(dir, true);
    }
}
