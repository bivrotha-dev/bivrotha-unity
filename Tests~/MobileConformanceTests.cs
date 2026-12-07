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
        var mirror = Path.Combine(root, "testdata/mobile-conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../react-native/mobile-conformance.json");
    }

    static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("cases");

    public static IEnumerable<object[]> Names() => Cases.EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    sealed class Mem : IStorage
    {
        public readonly Dictionary<string, string> M = new();
        public string? Get(string k) => M.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => M[k] = v;
        public void Remove(string k) => M.Remove(k);
    }

    sealed class Edge : ITransport
    {
        public string Net = "ok";
        public readonly List<(string Url, string[] Names, JsonElement Body)> Sent = new();
        public Task<int> PostAsync(string url, string body)
        {
            if (Net == "offline") throw new Exception("offline");
            var b = JsonDocument.Parse(body).RootElement;
            Sent.Add((url, b.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("eventName").GetString()!).ToArray(), b));
            return Task.FromResult(Net == "503" ? 503 : 200);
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
                case "track": await cl.TrackAsync(st.GetProperty("name").GetString()!); break;
                case "flush": await cl.FlushAsync(); break;
                case "consent": await cl.SetConsentAsync(state == "granted" ? ConsentStatus.Granted : ConsentStatus.Denied); break;
                case "net": edge.Net = state!; break;
                case "restart": cl = Make(s, edge); break;
                default: throw new InvalidOperationException("unknown step");
            }
        }
        var want = c.GetProperty("expect");
        Assert.Equal(want.GetProperty("sent").EnumerateArray().Select(b => string.Join(",", b.EnumerateArray().Select(x => x.GetString()))),
                     edge.Sent.Select(x => string.Join(",", x.Names)));
        if (want.TryGetProperty("path", out var p)) Assert.Equal("https://e" + p.GetString(), edge.Sent[0].Url);
        if (want.TryGetProperty("storageEmpty", out var se) && se.GetBoolean()) Assert.Empty(s.M);
        if (want.TryGetProperty("queueEmpty", out var qe) && qe.GetBoolean()) Assert.True(string.IsNullOrEmpty(s.Get("bvr_q")));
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
