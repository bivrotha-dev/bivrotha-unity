using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Bivrotha.Unity;
using Xunit;

// EV-48: install and update detection, the life-cycle events and the push receipts, driven by the
// `appLifecycle` and `pushReceipts` sections of sdk/conformance.d/ev-p17.json.
public class AppLifecycleTests
{
    // The merged sdk/conformance.json (conformance.d/ev-p17.json is merged into it); testdata/ in a mirror.
    static string Fixture([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static JsonElement Section(string name) => JsonDocument.Parse(File.ReadAllText(Fixture())).RootElement.GetProperty(name).GetProperty("cases");

    public static IEnumerable<object[]> LifeNames() => Section("appLifecycle").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });
    public static IEnumerable<object[]> PushNames() => Section("pushReceipts").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    static readonly HashSet<string> Kept = new()
    {
        "cold", "from", "previous_version", "previous_build", "link", "utm_source", "utm_medium",
        "message_id", "campaign_id", "journey_id", "channel", "action",
    };

    sealed class Mem : IStorage
    {
        public readonly Dictionary<string, string> M = new();
        public string? Get(string k) => M.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => M[k] = v;
        public void Remove(string k) => M.Remove(k);
    }

    sealed class Edge : ITransport
    {
        public readonly List<JsonObject> Events = new();
        public Task<int> PostAsync(string url, string body)
        {
            foreach (var e in JsonNode.Parse(body)!["events"]!.AsArray()) Events.Add(e!.AsObject());
            return Task.FromResult(200);
        }

        /// <summary>[eventName, attributes] of every event, attributes narrowed to the ones the cases name.</summary>
        public JsonArray Shape()
        {
            var all = new JsonArray();
            foreach (var e in Events)
            {
                var a = new JsonObject();
                foreach (var kv in e["attributes"]!.AsObject()) if (Kept.Contains(kv.Key)) a[kv.Key] = kv.Value?.DeepClone();
                all.Add(new JsonArray(JsonValue.Create(e["eventName"]!.GetValue<string>()), a));
            }
            return all;
        }
    }

    static BivrothaClient Make(Mem s, Edge e, string? version = null, string? build = null) => new(new BivrothaOptions
    {
        PropertyKey = "pk", Endpoint = "https://e", Storage = s, Transport = e, BatchSize = 100,
        Context = version == null ? null : new BivrothaAppContext { AppVersion = version, AppBuild = build },
    });

    [Theory]
    [MemberData(nameof(LifeNames))]
    public async Task AppLifecycleConformance(string name)
    {
        var c = Section("appLifecycle").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var app = c.GetProperty("app");
        var s = new Mem();
        var stored = c.TryGetProperty("stored", out var st) ? st : (JsonElement?)null;
        if (stored != null)
        {
            s.M["bvr_app_ver"] = stored.Value.GetProperty("version").GetString()!;
            s.M["bvr_app_build"] = stored.Value.GetProperty("build").GetString()!;
        }
        var e = new Edge();
        var auto = !c.TryGetProperty("autoLifecycle", out var al) || al.GetBoolean();
        var cl = Make(s, e, app.GetProperty("version").GetString(), app.GetProperty("build").GetString());
        if (c.GetProperty("consent").GetString() == "granted") await cl.SetConsentAsync(ConsentStatus.Granted);
        if (auto)
            foreach (var step in c.GetProperty("steps").EnumerateArray())
                switch (step.GetProperty("do").GetString())
                {
                    case "start":
                        await cl.TrackInstallOrUpdateAsync();
                        await cl.TrackAsync("app_opened", new Dictionary<string, object?> { ["cold"] = true });
                        break;
                    case "foreground": await cl.TrackAsync("app_opened", new Dictionary<string, object?> { ["cold"] = false }); break;
                    case "background": await cl.TrackAsync("app_backgrounded"); await cl.FlushAsync(); break;
                    default: await cl.OpenUrlAsync(step.GetProperty("url").GetString()!); break;
                }
        await cl.FlushAsync();
        var expect = c.GetProperty("expect");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expect.GetProperty("events").GetRawText()), e.Shape()), name);
        var want = expect.TryGetProperty("stored", out var ws) ? ws : stored;
        Assert.Equal(want?.GetProperty("version").GetString(), s.Get("bvr_app_ver"));
        Assert.Equal(want?.GetProperty("build").GetString(), s.Get("bvr_app_build"));
    }

    [Fact]
    public async Task VersionSeenBeforeConsentIsWrittenWhenGranted()
    {
        var s = new Mem();
        var e = new Edge();
        var cl = Make(s, e, "2.4.1", "311");
        Assert.Equal("installed", await cl.TrackInstallOrUpdateAsync());
        Assert.Empty(s.M); // nothing stored before consent
        await cl.SetConsentAsync(ConsentStatus.Granted);
        Assert.Equal("2.4.1", s.Get("bvr_app_ver"));
        await cl.FlushAsync();
        Assert.Equal(new[] { "app_installed" }, e.Events.Select(x => x["eventName"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnAppWithoutAVersionSaysNothingAboutInstalls()
    {
        var e = new Edge();
        var cl = Make(new Mem(), e);
        await cl.SetConsentAsync(ConsentStatus.Granted);
        Assert.Null(await cl.TrackInstallOrUpdateAsync());
        await cl.FlushAsync();
        Assert.Empty(e.Events);
    }

    [Theory]
    [MemberData(nameof(PushNames))]
    public async Task PushReceiptsConformance(string name)
    {
        var c = Section("pushReceipts").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var e = new Edge();
        var cl = Make(new Mem(), e);
        if (c.GetProperty("consent").GetString() == "granted") await cl.SetConsentAsync(ConsentStatus.Granted);
        foreach (var step in c.GetProperty("steps").EnumerateArray())
        {
            var payload = JsonReader.Parse(step.GetProperty("payload").GetRawText());
            if (step.GetProperty("do").GetString() == "pushReceived") await cl.PushReceivedAsync(payload);
            else await cl.PushOpenedAsync(payload, step.TryGetProperty("action", out var a) ? a.GetString() : null);
        }
        await cl.FlushAsync();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(c.GetProperty("expect").GetProperty("events").GetRawText()), e.Shape()), name);
    }
}
