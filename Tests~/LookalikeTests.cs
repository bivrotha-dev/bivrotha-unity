using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Bivrotha.Unity;
using Xunit;

// The lookalike section of sdk/conformance.json against a recording requester.
public class LookalikeTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("lookalike").GetProperty("cases");

    public static IEnumerable<object[]> Names() => Cases.EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    sealed class Mem : IStorage
    {
        readonly Dictionary<string, string> m = new();
        public string? Get(string k) => m.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => m[k] = v;
        public void Remove(string k) => m.Remove(k);
    }

    sealed class NoTransport : ITransport
    {
        public Task<int> PostAsync(string url, string body) => throw new InvalidOperationException("no events expected");
    }

    sealed class Rec : IHeaderRequester
    {
        public readonly List<string> Got = new();
        public string Reply = "{}";
        public int Status = 200;
        public string[] WantHeaders = Array.Empty<string>();
        public Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody) =>
            SendAsync(method, url, jsonBody, new Dictionary<string, string>());
        public Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody, IDictionary<string, string> headers)
        {
            var h = WantHeaders.Length == 0 ? "" : ",\"headers\":" + Json.Write(WantHeaders.ToDictionary(k => k, k => (object?)(headers.TryGetValue(k, out var v) ? v : null)));
            Got.Add(Canon(JsonDocument.Parse($"{{\"method\":\"{method}\",\"path\":\"{new Uri(url).AbsolutePath}\"{h},\"body\":{jsonBody ?? "null"}}}").RootElement));
            return Task.FromResult((Status, Reply));
        }
    }

    // Key-order and number-format independent comparison text.
    static string Canon(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canon(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canon)) + "]",
        JsonValueKind.Number => e.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ => e.GetRawText(),
    };

    static Dictionary<string, object?>? Map(JsonElement c, string k) =>
        c.TryGetProperty(k, out var v) ? JsonReader.Parse(v.GetRawText()) as Dictionary<string, object?> : null;

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Conformance(string name)
    {
        var c = Cases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var rec = new Rec();
        if (c.TryGetProperty("response", out var resp)) rec.Reply = resp.GetRawText();
        if (c.TryGetProperty("status", out var st)) rec.Status = st.GetInt32();
        if (c.TryGetProperty("request", out var rq) && rq.TryGetProperty("headers", out var hs))
            rec.WantHeaders = hs.EnumerateObject().Select(p => p.Name).ToArray();
        var cl = new BivrothaClient(new BivrothaOptions { PropertyKey = "pk", Storage = new Mem(), Endpoint = "https://e", Transport = new NoTransport(), Requester = rec });
        if (c.TryGetProperty("visitorToken", out var vt)) cl.SetVisitorToken(vt.GetString());
        var call = c.GetProperty("call");
        Func<Task<Dictionary<string, object?>>> run = call.GetProperty("op").GetString() == "lookalike"
            ? () => cl.LookalikeAsync(Map(call, "context"), Map(call, "options"))
            : () => cl.LookalikeScoreAsync(call.GetProperty("seed").GetString()!, Map(call, "options"));
        if (c.TryGetProperty("error", out var typed) && typed.ValueKind == JsonValueKind.Object)
        {
            var ex = await Assert.ThrowsAsync<BivrothaException>(run);
            Assert.Equal(typed.GetProperty("status").GetInt32(), ex.Status);
            Assert.Equal(typed.GetProperty("code").GetString(), ex.Code);
            Assert.Equal(new[] { Canon(c.GetProperty("request")) }, rec.Got);
            return;
        }
        if (c.TryGetProperty("error", out var err) && err.GetBoolean())
        {
            await Assert.ThrowsAsync<ArgumentException>(run);
            Assert.Empty(rec.Got);
            return;
        }
        var result = await run();
        Assert.Equal(Canon(c.GetProperty("result")), Canon(JsonDocument.Parse(Json.Write(result)).RootElement));
        Assert.Equal(new[] { Canon(c.GetProperty("request")) }, rec.Got);
    }

    // The recommend section: the body passes through and the edge's JSON (with removed) comes back as-is.
    // Unity keeps recommend untyped (dictionaries), so removed is checked as raw JSON.
    [Fact]
    public async Task RecommendConformance()
    {
        var root = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement;
        foreach (var c in root.GetProperty("recommend").GetProperty("cases").EnumerateArray())
        {
            var rec = new Rec { Reply = c.GetProperty("response").GetRawText() };
            var cl = new BivrothaClient(new BivrothaOptions { PropertyKey = "pk", Storage = new Mem(), Endpoint = "https://e", Transport = new NoTransport(), Requester = rec });
            await cl.SetConsentAsync(ConsentStatus.Granted);
            var result = await cl.RecommendationsAsync(Map(c.GetProperty("call"), "body"));
            Assert.Equal(Canon(c.GetProperty("result")), Canon(JsonDocument.Parse(Json.Write(result)).RootElement));
            // personalization is off, so no subject is added and the body is exactly the call's
            Assert.Equal(new[] { Canon(c.GetProperty("request")) }, rec.Got);
        }
    }
}
