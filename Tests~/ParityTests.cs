using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Bivrotha.Unity;
using Xunit;

public class ParityTests
{
    sealed class Mem : IStorage
    {
        public readonly Dictionary<string, string> M = new();
        public string? Get(string k) => M.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => M[k] = v;
        public void Remove(string k) => M.Remove(k);
    }

    sealed class Edge : ITransport, IFetcher
    {
        public readonly List<string> Bodies = new();
        public readonly List<string> Gets = new();
        public string Doc = "{}";
        public Task<int> PostAsync(string url, string body)
        {
            Bodies.Add(body);
            return Task.FromResult(200);
        }
        public Task<(int Status, string Body)> GetAsync(string url)
        {
            Gets.Add(url);
            return Task.FromResult((200, Doc));
        }
    }

    static (BivrothaClient, Edge) Make()
    {
        var e = new Edge();
        var c = new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = "pk", Endpoint = "https://e", Storage = new Mem(),
            Transport = e, Fetcher = e, BatchSize = 1,
        });
        return (c, e);
    }

    static string Vectors([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "../testdata/flags-v2-vectors.json");

    [Fact]
    public void FlagsMatchSharedVectors()
    {
        var root = (Dictionary<string, object?>)JsonReader.Parse(File.ReadAllText(Vectors()))!;
        foreach (Dictionary<string, object?> b in (List<object?>)root["bucket"]!)
        {
            var got = Flags.Bucket((string)b["salt"]!, (string)b["flag"]!, (string)b["subject"]!);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Assert.Equal((string)b["value"]!, got.ToString("F12", inv));
        }
        var doc = Json.Write(new Dictionary<string, object?> { ["flags"] = root["flags"] });
        var flags = Flags.ParseDoc(doc).Flags;
        foreach (Dictionary<string, object?> c in (List<object?>)root["cases"]!)
        {
            var x = (Dictionary<string, object?>)c["ctx"]!;
            var ctx = new FlagContext
            {
                Subject = x.TryGetValue("subject", out var s) ? (string)s! : "",
                Personalization = !x.TryGetValue("personalization", out var p) || p is true,
                Segments = x.TryGetValue("segments", out var sg)
                    ? ((List<object?>)sg!).Cast<string>().ToList() : new List<string>(),
                Traits = x.TryGetValue("traits", out var t)
                    ? (Dictionary<string, object?>)t! : new Dictionary<string, object?>(),
                Environment = x.TryGetValue("environment", out var en) ? en as string : null,
                Now = x.TryGetValue("now", out var n) && n is double d ? (long?)d : null,
            };
            var want = (Dictionary<string, object?>)c["expect"]!;
            var got = Flags.Evaluate(flags[(string)c["flag"]!], ctx);
            Assert.Equal(want["variant"], got.Variant);
            Assert.Equal(want["exposure"], got.Exposure);
            Assert.Equal(Json.Write(want["value"]), Json.Write(got.Value));
        }
    }

    [Fact]
    public async Task VariantFailsClosedWithoutPersonalization()
    {
        var (c, e) = Make();
        e.Doc = "{\"flags\":[{\"key\":\"f\",\"enabled\":true,\"default_variant\":\"a\","
            + "\"variants\":[{\"key\":\"b\",\"weight\":1}]}]}";
        await c.SetConsentAsync(ConsentStatus.Granted);
        Assert.Equal("control", await c.VariantAsync("f"));
        Assert.Empty(e.Gets);
        c.SetPersonalization(true);
        Assert.Equal("b", await c.VariantAsync("f"));
        Assert.Contains(e.Bodies, b => b.Contains("\"$exposure\""));
    }

    // AJ-83: the epoch is part of the exposure memory's key: a raised epoch sends the exposure again
    [Fact]
    public async Task ARaisedEpochSendsTheExposureAgainAndTheSameEpochDoesNot()
    {
        string DocAt(int epoch) => "{\"flags\":[{\"key\":\"f\",\"enabled\":true,\"default_variant\":\"a\","
            + "\"variants\":[{\"key\":\"b\",\"weight\":1}],\"epoch\":" + epoch + "}]}";
        var (c, e) = Make();
        e.Doc = DocAt(0);
        await c.SetConsentAsync(ConsentStatus.Granted);
        c.SetPersonalization(true);
        int Exposures() => e.Bodies.Count(b => b.Contains("\"$exposure\""));
        for (var i = 0; i < 2; i++) await c.VariantAsync("f");
        Assert.Equal(1, Exposures());
        e.Doc = DocAt(1);
        c.RefreshFlags();
        for (var i = 0; i < 2; i++) await c.VariantAsync("f");
        Assert.Equal(2, Exposures());
        c.RefreshFlags();
        for (var i = 0; i < 2; i++) await c.VariantAsync("f");
        Assert.Equal(2, Exposures());
    }

    [Fact]
    public async Task ScreenDeepLinkPushGroupAlias()
    {
        var (c, e) = Make();
        await c.SetConsentAsync(ConsentStatus.Granted);
        await c.GroupAsync("g1");
        await c.ScreenAsync("home");
        await c.ScreenAsync("cart");
        await c.OpenUrlAsync("myapp://x/y?utm_source=news&secret=1");
        await c.SetPushTokenAsync("tok", "fcm");
        await c.AliasAsync("old");
        Assert.Contains("\"from\":\"home\"", e.Bodies[2]);
        Assert.Contains("\"utm_source\":\"news\"", e.Bodies[3]);
        Assert.DoesNotContain("secret", e.Bodies[3]);
        Assert.Contains("\"$push_token\"", e.Bodies[4]);
        Assert.Contains("\"previousId\":\"old\"", e.Bodies[5]);
        Assert.All(e.Bodies.Skip(1), b => Assert.Contains("\"$group_id\":\"g1\"", b));
    }

    [Fact]
    public async Task KillSwitchDropsEverything()
    {
        var (c, e) = Make();
        e.Doc = "{\"enabled\":false}";
        await c.TrackAsync("held");
        await c.RefreshConfigAsync();
        Assert.EndsWith("/v1/sdk-config?k=pk", e.Gets[0]);
        await c.SetConsentAsync(ConsentStatus.Granted);
        await c.TrackAsync("a");
        Assert.Empty(e.Bodies);
    }

    sealed class Req : IRequester
    {
        public readonly List<(string Method, string Url, string? Body)> Calls = new();
        public Task<(int Status, string Body)> SendAsync(string method, string url, string? body)
        {
            Calls.Add((method, url, body));
            return Task.FromResult((200, "{\"items\":[{\"id\":\"a\",\"score\":1}],\"values\":{}}"));
        }
    }

    [Fact]
    public async Task AccountCapProfilePreferencesFeaturesAndRecommend()
    {
        var e = new Edge { Doc = "{\"maxAccountsPerDevice\":2,\"known\":true,\"features\":[{\"key\":\"affinity:commerce.x\",\"value\":2}]}" };
        var r = new Req();
        var c = new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = "pk", Endpoint = "https://e", Storage = new Mem(),
            Transport = e, Fetcher = e, Requester = r, BatchSize = 1,
        });
        await c.SetConsentAsync(ConsentStatus.Granted);
        await c.RefreshConfigAsync();
        await c.IdentifyAsync("a1");
        await c.IdentifyAsync("a2");
        c.Reset();
        await c.TrackAsync("anon");
        var anon = e.Bodies.Last().Split("propertyIdScoped\":\"")[1].Split('"')[0];
        await c.IdentifyAsync("a3"); // third account on a cap of 2: fresh anonymous id
        Assert.DoesNotContain(anon, e.Bodies.Last());
        Assert.Null(await c.ProfileAsync());
        Assert.Empty(await c.FeaturesAsync(new[] { "affinity:*" }));
        c.SetPersonalization(true);
        Assert.Equal(true, (await c.ProfileAsync(explain: true))!["known"]);
        Assert.Contains("explain=1", e.Gets.Last());
        Assert.Equal(2.0, (await c.FeaturesAsync(new[] { "affinity:*" }))["affinity:commerce.x"]);
        Assert.Single(await c.RecommendAsync(new[] { "a" }));
        Assert.Contains("\"subject\":\"a3\"", r.Calls.Last().Body);
        await c.SetPreferencesAsync(new Dictionary<string, object?> { ["tone"] = "short" });
        Assert.Equal("PUT", r.Calls.Last().Method);
        Assert.EndsWith("/v1/profiles/a3/preferences?k=pk", r.Calls.Last().Url);
    }

    [Fact]
    public async Task SetSizesSendsEntriesWithoutUnsetKeys()
    {
        var e = new Edge();
        var r = new Req();
        var c = new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = "pk", Endpoint = "https://e", Storage = new Mem(),
            Transport = e, Fetcher = e, Requester = r, BatchSize = 1,
        });
        await c.SetConsentAsync(ConsentStatus.Granted);
        await c.SetSizesAsync(new[]
        {
            new SizeEntry { Domain = "shoes", Value = "10.5", System = "us", Scale = "mens" },
            new SizeEntry { Domain = "tops", Value = "M" },
        });
        Assert.Equal("PUT", r.Calls.Last().Method);
        Assert.Equal(
            "{\"values\":{\"sizes\":[{\"domain\":\"shoes\",\"value\":\"10.5\",\"system\":\"us\",\"scale\":\"mens\"},{\"domain\":\"tops\",\"value\":\"M\"}]}}",
            r.Calls.Last().Body);
    }

    [Theory]
    [InlineData("bvk_topsecret")]
    [InlineData("bvpat_x")]
    public void RefusesSecretAndManagementKeys(string key)
    {
        var e = new Edge { Doc = "{}" };
        var ex = Assert.Throws<BivrothaException>(() => new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = key, Endpoint = "https://e", Storage = new Mem(), Transport = e, Fetcher = e,
        }));
        Assert.Equal("secret_key_in_client", ex.Code);
        Assert.DoesNotContain("topsecret", ex.Message);
    }

    [Theory]
    [InlineData("bvp_x")]
    [InlineData("pk_live_x")]
    public void AcceptsPublicAndForeignPrefixes(string key)
    {
        var e = new Edge { Doc = "{}" };
        _ = new BivrothaClient(new BivrothaOptions
        {
            PropertyKey = key, Endpoint = "https://e", Storage = new Mem(), Transport = e, Fetcher = e,
        });
    }
}
