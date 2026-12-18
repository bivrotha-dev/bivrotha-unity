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

    sealed class Rec : IRequester
    {
        public readonly List<string> Got = new();
        public string Reply = "{}";
        public Task<(int Status, string Body)> SendAsync(string method, string url, string? jsonBody)
        {
            Got.Add(Canon(JsonDocument.Parse($"{{\"method\":\"{method}\",\"path\":\"{new Uri(url).AbsolutePath}\",\"body\":{jsonBody ?? "null"}}}").RootElement));
            return Task.FromResult((200, Reply));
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
        var cl = new BivrothaClient(new BivrothaOptions { PropertyKey = "pk", Storage = new Mem(), Endpoint = "https://e", Transport = new NoTransport(), Requester = rec });
        var call = c.GetProperty("call");
        Func<Task<Dictionary<string, object?>>> run = call.GetProperty("op").GetString() == "lookalike"
            ? () => cl.LookalikeAsync(Map(call, "context"), Map(call, "options"))
            : () => cl.LookalikeScoreAsync(call.GetProperty("seed").GetString()!, Map(call, "options"));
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
}
