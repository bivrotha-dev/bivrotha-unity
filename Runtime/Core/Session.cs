#nullable enable
// Session and scene events, engine-free so they are unit tested with an injected clock.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Bivrotha.Unity
{
    /// <summary>
    /// A session starts on launch and again when the app returns after more than <see cref="Timeout"/>
    /// in the background. Emits <c>session_start</c> (session_id, cold) and <c>session_end</c>
    /// (session_id, duration_s of foreground time), and <c>scene_loaded</c> with the session id.
    /// </summary>
    public sealed class SessionTracker
    {
        readonly BivrothaClient client;
        readonly Func<DateTimeOffset> now;
        public TimeSpan Timeout = TimeSpan.FromMinutes(30);

        public string? SessionId { get; private set; }
        DateTimeOffset foregroundSince;
        DateTimeOffset? pausedAt;
        double foregroundSeconds;

        public SessionTracker(BivrothaClient client, Func<DateTimeOffset>? now = null)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>Call once at launch.</summary>
        public Task Start() => Begin(cold: true);

        /// <summary>App left the foreground: counts time and flushes the queue.</summary>
        public async Task Pause()
        {
            if (SessionId == null || pausedAt != null) return;
            var t = now();
            foregroundSeconds += (t - foregroundSince).TotalSeconds;
            pausedAt = t;
            await client.FlushAsync().ConfigureAwait(false);
        }

        /// <summary>App returned: same session if within the timeout, else end it and start a new one.</summary>
        public async Task Resume()
        {
            if (pausedAt == null) return;
            var t = now();
            var away = t - pausedAt.Value;
            pausedAt = null;
            if (away <= Timeout) { foregroundSince = t; return; }
            await End().ConfigureAwait(false);
            await Begin(cold: false).ConfigureAwait(false);
        }

        /// <summary>App is quitting: ends the session and flushes.</summary>
        public async Task Quit()
        {
            if (pausedAt == null && SessionId != null) foregroundSeconds += (now() - foregroundSince).TotalSeconds;
            pausedAt = null;
            await End().ConfigureAwait(false);
            await client.FlushAsync().ConfigureAwait(false);
        }

        public Task SceneLoaded(string scene, string mode) =>
            client.TrackAsync("scene_loaded", new Dictionary<string, object?> { ["scene"] = scene, ["mode"] = mode, ["session_id"] = SessionId });

        async Task Begin(bool cold)
        {
            SessionId = Uuid.V7(now());
            foregroundSince = now();
            foregroundSeconds = 0;
            await client.TrackAsync("session_start", new Dictionary<string, object?> { ["session_id"] = SessionId, ["cold"] = cold }).ConfigureAwait(false);
        }

        async Task End()
        {
            if (SessionId == null) return;
            var id = SessionId;
            SessionId = null;
            await client.TrackAsync("session_end", new Dictionary<string, object?> { ["session_id"] = id, ["duration_s"] = Math.Round(foregroundSeconds, 3) }).ConfigureAwait(false);
        }
    }
}
