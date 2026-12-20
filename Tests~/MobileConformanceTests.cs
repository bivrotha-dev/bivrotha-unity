using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        // a case naming `sdks` without unity is not for this runner
        .Where(c => !c.TryGetProperty("sdks", out var sdks) || sdks.EnumerateArray().Any(s => s.GetString() == "unity"))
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

    /// <summary>The events of one batch body with its `defaults` applied: subject, context and provenance merge one level deep, any other key is a whole value the event's own wins over.</summary>
    static List<JsonElement> Merged(JsonElement body)
    {
        var root = JsonNode.Parse(body.GetRawText())!.AsObject();
        var def = root["defaults"] as JsonObject;
        var list = new List<JsonElement>();
        foreach (var n in root["events"]!.AsArray())
        {
            var e = n!.AsObject();
            if (def != null)
                foreach (var kv in def)
                {
                    if (kv.Key == "sentAt") continue;
                    if (e[kv.Key] == null) e[kv.Key] = kv.Value!.DeepClone();
                    else if (kv.Value is JsonObject d && e[kv.Key] is JsonObject eo)
                        foreach (var sub in d) if (!eo.ContainsKey(sub.Key)) eo[sub.Key] = sub.Value?.DeepClone();
                }
            list.Add(JsonDocument.Parse(e.ToJsonString()).RootElement);
        }
        return list;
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
        foreach (var ev in edge.Sent.SelectMany(x => Merged(x.Body)))
        {
            Assert.Matches(inv.GetProperty("eventId").GetString()!, ev.GetProperty("eventId").GetString());
            Assert.Contains(inv.GetProperty("purpose").GetString(), ev.GetProperty("purposes").EnumerateArray().Select(p => p.GetString()));
            var pin = inv.GetProperty("schemaVersion");
            if (pin.ValueKind == JsonValueKind.Null) Assert.False(ev.TryGetProperty("schemaVersion", out _)); // null: left off unless pinned
            else Assert.Equal(pin.GetInt32(), ev.GetProperty("schemaVersion").GetInt32());
        }
        if (want.TryGetProperty("wire", out var wire))
        {
            var body = edge.Sent[0].Body;
            var def = body.GetProperty("defaults");
            foreach (var k in wire.GetProperty("defaults").EnumerateArray()) Assert.True(def.TryGetProperty(k.GetString()!, out _), "defaults." + k);
            foreach (var k in wire.GetProperty("eventsOmit").EnumerateArray())
                foreach (var ev in body.GetProperty("events").EnumerateArray()) Assert.False(ev.TryGetProperty(k.GetString()!, out _), "event." + k);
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
        var ev = Merged(edge.Sent[0].Body);
        Assert.Equal("acct-1", ev[0].GetProperty("subject").GetProperty("accountId").GetString());
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", ev[1].GetProperty("eventId").GetString());
        Assert.Equal("a\"\n", ev[1].GetProperty("attributes").GetProperty("s").GetString());
        Assert.Equal(1.5, ev[1].GetProperty("attributes").GetProperty("n").GetDouble());
        Assert.Equal("bivrotha-unity", ev[1].GetProperty("provenance").GetProperty("sdk").GetString());
    }

    [Fact]
    public async Task SpatialHelpersSendTheEventsOnTheWorldSurface()
    {
        var edge = new Edge();
        var cl = Make(new Mem(), edge);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        var st = new SessionTracker(cl, () => DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        await st.SpaceEntered("floor-1", "store");
        await st.ObjectInspected("sku-9", 4.5, "floor-1");
        await st.TryOn("sku-9", variant: "blue");
        await st.SpaceLeft("floor-1", 60);
        await cl.FlushAsync();
        // the batch hoists the shared context into `defaults` (EV-20): read the events merged
        var evs = edge.Sent.SelectMany(x => Merged(x.Body)).ToList();
        Assert.Equal(new[] { "space_entered", "object_inspected", "try_on", "space_left" },
                     evs.Select(e => e.GetProperty("eventName").GetString()));
        Assert.All(evs, e => Assert.Equal("world", e.GetProperty("context").GetProperty("surface").GetString()));
        Assert.Equal(4.5, evs[1].GetProperty("attributes").GetProperty("seconds").GetDouble());
        Assert.Equal("sku-9", evs[1].GetProperty("attributes").GetProperty("item_id").GetString());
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

    static bool RunsHere(JsonElement c) => !c.TryGetProperty("sdks", out var l) || l.EnumerateArray().Any(x => x.GetString() == "unity");

    // ---- sdk/conformance.json "eventIdFrom" (EV-18) ----
    static readonly JsonElement All = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement;
    public static IEnumerable<object[]> IdNames() => All.GetProperty("eventIdFrom").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(IdNames))]
    public void EventIdFromMatchesTheVectors(string name)
    {
        var c = All.GetProperty("eventIdFrom").GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var parts = c.GetProperty("parts").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(c.GetProperty("expected").GetString(), BivrothaClient.EventIdFrom(c.GetProperty("namespace").GetString()!, parts));
    }

    [Fact]
    public void EventIdFromRejectsAnEmptyNamespace() => Assert.Throws<ArgumentException>(() => BivrothaClient.EventIdFrom("", "a"));

    // ---- "trace" (DX-107) ----
    static readonly JsonElement TraceCases = All.GetProperty("trace").GetProperty("cases");
    public static IEnumerable<object[]> TraceNames() => TraceCases.EnumerateArray().Where(RunsHere).Select(c => new object[] { c.GetProperty("name").GetString()! });

    static async Task<JsonElement> TrackOne(BivrothaOptions o, Edge edge, string? perEvent = null)
    {
        o.PropertyKey = "pk"; o.Storage = new Mem(); o.Transport = edge; o.Endpoint = "https://e";
        var cl = new BivrothaClient(o);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a", null, perEvent);
        await cl.FlushAsync();
        return Merged(edge.Sent[0].Body)[0];
    }

    [Theory]
    [MemberData(nameof(TraceNames))]
    public async Task TraceparentConformance(string name)
    {
        var c = TraceCases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var tp = c.GetProperty("traceparent").GetString();
        var ev = await TrackOne(new BivrothaOptions { Traceparent = () => tp }, new Edge());
        var want = c.GetProperty("expect").GetProperty("traceparent");
        if (want.ValueKind == JsonValueKind.Null) Assert.False(ev.TryGetProperty("traceparent", out _));
        else Assert.Equal(want.GetString(), ev.GetProperty("traceparent").GetString());
    }

    [Fact]
    public async Task ThrowingTraceparentSendsNoneAndPerEventWins()
    {
        var ev = await TrackOne(new BivrothaOptions { Traceparent = () => throw new Exception("tracer down") }, new Edge());
        Assert.False(ev.TryGetProperty("traceparent", out _));
        const string a = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", b = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-00";
        ev = await TrackOne(new BivrothaOptions { Traceparent = () => a }, new Edge(), b);
        Assert.Equal(b, ev.GetProperty("traceparent").GetString());
        ev = await TrackOne(new BivrothaOptions { Traceparent = () => b }, new Edge(), "junk"); // an invalid per-event value is not sent, and does not fall back
        Assert.False(ev.TryGetProperty("traceparent", out _));
    }

    // ---- "typedContext" (EV-21, EV-22) ----
    static readonly JsonElement CtxCases = All.GetProperty("typedContext").GetProperty("cases");
    public static IEnumerable<object[]> CtxNames() => CtxCases.EnumerateArray().Where(RunsHere).Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(CtxNames))]
    public async Task TypedContextConformance(string name)
    {
        var c = CtxCases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var o = new BivrothaOptions();
        if (c.TryGetProperty("init", out var init) && init.TryGetProperty("sessionId", out var sid)) o.SessionId = () => sid.GetString()!;
        var edge = new Edge();
        o.PropertyKey = "pk"; o.Storage = new Mem(); o.Transport = edge; o.Endpoint = "https://e";
        var cl = new BivrothaClient(o);
        foreach (var st in c.GetProperty("steps").EnumerateArray())
            switch (st.GetProperty("do").GetString())
            {
                case "consent": await cl.SetConsentAsync(st.GetProperty("state").GetString() == "granted" ? ConsentStatus.Granted : ConsentStatus.Denied); break;
                case "track": await cl.TrackAsync(st.GetProperty("name").GetString()!); break;
                case "flush": await cl.FlushAsync(); break;
                default: throw new InvalidOperationException("unknown step");
            }
        var want = c.GetProperty("expect");
        var evs = edge.Sent.SelectMany(x => Merged(x.Body)).ToList();
        Assert.NotEmpty(evs);
        var ids = evs.Select(e => e.GetProperty("context").GetProperty("sessionId").GetString()).Distinct().ToList();
        if (want.TryGetProperty("sessionId", out var ws))
        {
            Assert.Single(ids);
            if (ws.GetString() != "same") Assert.Equal(ws.GetString(), ids[0]);
        }
    }

    static BivrothaOptions Opts(Edge edge, Func<DateTimeOffset> now, Mem? s = null) =>
        new() { PropertyKey = "pk", Storage = s ?? new Mem(), Transport = edge, Endpoint = "https://e", Now = now };

    [Fact]
    public async Task ContextCarriesTheTypedAppContextAndNothingElse()
    {
        var edge = new Edge();
        var o = Opts(edge, () => DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        o.Context = new BivrothaAppContext
        {
            Surface = "android", AppName = "buyer", AppVersion = "3.2.0", AppBuild = "412", AppNamespace = "com.example.buyer", InstallSource = "store",
            OsName = "Android", OsVersion = "15", DeviceModel = "Pixel 9", DeviceType = "mobile", ScreenWidth = 1080, ScreenHeight = 2400, ScreenDensity = 2.75,
        };
        var cl = new BivrothaClient(o);
        cl.SetNetworkType("5g"); // not in the edge's list: sent as other
        cl.SetCampaign(BivrothaClient.Attribution("https://x/y?utm_source=news&utm_medium=email&junk=1"));
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.ScreenAsync("Home");
        await cl.FlushAsync();
        var ctx = Merged(edge.Sent[0].Body)[0].GetProperty("context");
        Assert.Equal("android", ctx.GetProperty("surface").GetString());
        var app = ctx.GetProperty("app");
        Assert.Equal("store", app.GetProperty("installSource").GetString());
        Assert.Equal("com.example.buyer", app.GetProperty("namespace").GetString());
        Assert.Equal("15", ctx.GetProperty("os").GetProperty("version").GetString());
        Assert.Equal("Pixel 9", ctx.GetProperty("device").GetProperty("model").GetString());
        Assert.Equal(1080, ctx.GetProperty("screen").GetProperty("width").GetInt32());
        Assert.Equal("Home", ctx.GetProperty("screen").GetProperty("name").GetString());
        Assert.Equal("other", ctx.GetProperty("network").GetProperty("type").GetString());
        Assert.Equal("news", ctx.GetProperty("campaign").GetProperty("source").GetString());
        Assert.False(ctx.GetProperty("campaign").TryGetProperty("junk", out _));
        var known = new HashSet<string> { "locale", "surface", "app", "os", "device", "screen", "network", "campaign", "sessionId" };
        Assert.All(ctx.EnumerateObject(), p => Assert.Contains(p.Name, known));
    }

    [Fact]
    public async Task SessionIdRollsOnTheTimeoutAndTheRemoteTimeoutWins()
    {
        var t = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var edge = new Edge();
        var o = Opts(edge, () => t);
        o.SessionTimeout = TimeSpan.FromMinutes(30);
        o.Fetcher = new Cfg("{\"sessionTimeoutSeconds\":60}");
        var cl = new BivrothaClient(o);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a");
        t = t.AddMinutes(10); await cl.TrackAsync("b");   // inside the 30 min option
        await cl.RefreshConfigAsync();                    // the property says 60 s
        t = t.AddSeconds(120); await cl.TrackAsync("c");  // past 60 s: new session
        t = t.AddSeconds(30); await cl.TrackAsync("d");   // within 60 s of c: same
        await cl.FlushAsync();
        var ids = edge.Sent.SelectMany(x => Merged(x.Body)).Select(e => e.GetProperty("context").GetProperty("sessionId").GetString()).ToList();
        Assert.Equal(4, ids.Count);
        Assert.Equal(ids[0], ids[1]);
        Assert.NotEqual(ids[1], ids[2]);
        Assert.Equal(ids[2], ids[3]);
    }

    [Fact]
    public async Task AnOutOfRangeRemoteSessionTimeoutIsIgnored()
    {
        var t = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var edge = new Edge();
        var o = Opts(edge, () => t);
        o.Fetcher = new Cfg("{\"sessionTimeoutSeconds\":5}");
        var cl = new BivrothaClient(o);
        await cl.RefreshConfigAsync();
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a"); t = t.AddMinutes(5); await cl.TrackAsync("b");
        await cl.FlushAsync();
        var ids = edge.Sent.SelectMany(x => Merged(x.Body)).Select(e => e.GetProperty("context").GetProperty("sessionId").GetString()).ToList();
        Assert.Equal(ids[0], ids[1]);
    }

    sealed class Cfg : IFetcher
    {
        readonly string body;
        public Cfg(string body) { this.body = body; }
        public Task<(int Status, string Body)> GetAsync(string url) => Task.FromResult((200, body));
    }

    [Fact]
    public void ToWireBatchHoistsSharedFieldsAndStampsSentAtOnce()
    {
        var a = "{\"eventId\":\"1\",\"eventName\":\"a\",\"purposes\":[\"PURPOSE_ANALYTICS\"],\"subject\":{\"propertyIdScoped\":\"p\"},\"context\":{\"sessionId\":\"s\",\"screen\":{\"name\":\"A\"}},\"attributes\":{}}";
        var b = "{\"eventId\":\"2\",\"eventName\":\"b\",\"purposes\":[\"PURPOSE_ANALYTICS\"],\"subject\":{\"propertyIdScoped\":\"p\"},\"context\":{\"sessionId\":\"s\",\"screen\":{\"name\":\"B\"}},\"attributes\":{}}";
        var at = DateTimeOffset.Parse("2026-02-03T04:05:06.789Z");
        var w = JsonDocument.Parse(BivrothaClient.ToWireBatch(new List<string> { a, b }, at)).RootElement;
        var d = w.GetProperty("defaults");
        Assert.Equal("2026-02-03T04:05:06.789Z", d.GetProperty("sentAt").GetString());
        Assert.Equal("s", d.GetProperty("context").GetProperty("sessionId").GetString());
        Assert.False(d.GetProperty("context").TryGetProperty("screen", out _)); // differs: stays per event
        Assert.Equal("PURPOSE_ANALYTICS", d.GetProperty("purposes")[0].GetString());
        foreach (var e in w.GetProperty("events").EnumerateArray())
        {
            Assert.False(e.TryGetProperty("purposes", out _));
            Assert.False(e.TryGetProperty("subject", out _));
            Assert.True(e.GetProperty("context").TryGetProperty("screen", out _));
        }
        // one event hoists nothing
        var one = JsonDocument.Parse(BivrothaClient.ToWireBatch(new List<string> { a }, at)).RootElement;
        Assert.True(one.GetProperty("events")[0].TryGetProperty("purposes", out _));
        Assert.Single(one.GetProperty("defaults").EnumerateObject());
    }

    [Fact]
    public async Task SentAtIsStampedWhenTheBatchIsSentNotWhenQueued()
    {
        var t = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var edge = new Edge { Net = "offline" };
        var cl = new BivrothaClient(Opts(edge, () => t));
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a");
        t = t.AddHours(1); edge.Net = "ok";
        await cl.FlushAsync();
        var body = edge.Sent[0].Body;
        Assert.Equal("2026-01-01T01:00:00.000Z", body.GetProperty("defaults").GetProperty("sentAt").GetString());
        Assert.Equal("2026-01-01T00:00:00.000Z", body.GetProperty("events")[0].GetProperty("occurredAt").GetString());
    }

    [Fact]
    public async Task AQueueWrittenInTheLongFormStillSends()
    {
        var s = new Mem();
        s.Set("bvr_aid", "anon-1");
        s.Set("bvr_q", "{\"eventId\":\"018f0000-0000-7000-8000-000000000001\",\"eventName\":\"old\",\"schemaVersion\":1,\"occurredAt\":\"2026-01-01T00:00:00.000Z\",\"subject\":{\"propertyIdScoped\":\"anon-1\"},\"purposes\":[\"PURPOSE_ANALYTICS\"],\"context\":{},\"attributes\":{\"n\":1},\"provenance\":{\"sdk\":\"bivrotha-unity\",\"sdkVersion\":\"0.4.0\"}}");
        var edge = new Edge();
        var cl = Make(s, edge);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        Assert.Equal(new[] { "old" }, edge.Sent.Single().Names);
        Assert.Equal(1, Merged(edge.Sent[0].Body)[0].GetProperty("attributes").GetProperty("n").GetInt32());
    }
}
