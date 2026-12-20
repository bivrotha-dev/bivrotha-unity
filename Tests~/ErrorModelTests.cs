using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Bivrotha.Unity;
using Xunit;

// DX-81: the shared errorModel cases, then the batch retry loop that follows them.
public class ErrorModelTests
{
    static string Fixture([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, ".."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    [Fact]
    public void SharedErrorModel()
    {
        var cases = JsonDocument.Parse(File.ReadAllText(Fixture())).RootElement.GetProperty("errorModel").GetProperty("cases");
        Assert.True(cases.GetArrayLength() > 0);
        foreach (var c in cases.EnumerateArray())
        {
            var name = c.GetProperty("name").GetString()!;
            var b = c.GetProperty("body");
            var body = b.ValueKind == JsonValueKind.String ? b.GetString()! : b.GetRawText();
            string? header = null;
            foreach (var h in c.GetProperty("headers").EnumerateObject())
                if (h.Name.ToLowerInvariant() == "retry-after") header = h.Value.GetString();
            var e = BivrothaException.From("x", c.GetProperty("status").GetInt32(), body, header);
            var want = c.GetProperty("expect");
            if (want.TryGetProperty("code", out var code)) Assert.Equal(code.GetString(), e.Code);
            if (want.TryGetProperty("retryable", out var r)) Assert.Equal(r.GetBoolean(), e.Retryable);
            if (want.TryGetProperty("retryAfter", out var w))
                Assert.Equal(w.ValueKind == JsonValueKind.Null ? (int?)null : w.GetInt32(), e.RetryAfter);
        }
    }

    sealed class Mem : IStorage
    {
        public readonly Dictionary<string, string> M = new();
        public string? Get(string k) => M.TryGetValue(k, out var v) ? v : null;
        public void Set(string k, string v) => M[k] = v;
        public void Remove(string k) => M.Remove(k);
    }

    sealed class Edge : IBodyTransport
    {
        public int Status = 503;
        public string Body = "";
        public int Sends;
        public Task<int> PostAsync(string url, string body) => Task.FromResult(Status);
        public Task<TransportAnswer> SendAsync(string url, string body)
        {
            Sends++;
            return Task.FromResult(new TransportAnswer(Status, Body));
        }
    }

    // A 503 that says retryable:false is dropped; a retryable 409 stays and its retryAfter holds the next flush.
    [Fact]
    public async Task FlushFollowsRetryable()
    {
        var e = new Edge { Status = 503, Body = "{\"error\":\"profile_unavailable\",\"retryable\":false}" };
        var cl = new BivrothaClient(new BivrothaOptions { PropertyKey = "pk", Storage = new Mem(), Transport = e, Endpoint = "https://e" });
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a");
        await cl.FlushAsync();
        var first = e.Sends;
        Assert.True(first > 0);
        await cl.FlushAsync(); // retryable:false dropped the batch: nothing left to send
        Assert.Equal(first, e.Sends);
        e.Status = 409;
        e.Body = "{\"error\":\"busy\",\"retryable\":true,\"retryAfter\":60}";
        await cl.TrackAsync("b");
        await cl.FlushAsync();
        var second = e.Sends;
        await cl.FlushAsync();
        Assert.Equal(second, e.Sends);
    }

    // OP-45: quota_exceeded exposes its detail, is never retryable, keeps the queue and sends nothing until resetsAt.
    [Fact]
    public async Task QuotaStopKeepsQueue()
    {
        const string body = "{\"error\":\"quota_exceeded\",\"meter\":\"accepted_events\",\"scope\":\"plan\",\"limit\":100000,\"used\":100000,\"resetsAt\":\"2027-01-01T00:00:00Z\",\"upgradeUrl\":\"https://app.bivrotha.com/billing?orgId=o1\"}";
        var q = Assert.IsType<QuotaExceededException>(BivrothaException.From("x", 429, body));
        Assert.False(q.Retryable);
        Assert.Equal("accepted_events", q.Meter);
        Assert.Equal("plan", q.Scope);
        Assert.Equal(100000, q.Limit);
        Assert.Equal(100000, q.Used);
        Assert.Equal("2027-01-01T00:00:00Z", q.ResetsAt);
        Assert.Equal("https://app.bivrotha.com/billing?orgId=o1", q.UpgradeUrl);
        Assert.False(BivrothaException.From("x", 429, "{\"error\":\"quota_exceeded\"}").Retryable); // an older server
        Assert.True(BivrothaException.From("x", 429, "{\"error\":\"rate_limited\"}").Retryable);

        var now = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var e = new Edge { Status = 429, Body = body };
        var cl = new BivrothaClient(new BivrothaOptions { PropertyKey = "pk", Storage = new Mem(), Transport = e, Endpoint = "https://e", Now = () => now });
        await cl.SetConsentAsync(ConsentStatus.Granted);
        await cl.TrackAsync("a");
        await cl.FlushAsync();
        Assert.Equal(1, e.Sends);
        await cl.FlushAsync(); // paused until resetsAt: nothing goes out, the event is kept
        Assert.Equal(1, e.Sends);
        now = new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero);
        e.Status = 202; e.Body = "{\"accepted\":1}";
        await cl.FlushAsync();
        Assert.Equal(2, e.Sends);
    }
}
