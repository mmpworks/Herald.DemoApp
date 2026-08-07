using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.Sinks.Loki.Providers;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using MMP.Herald.Events;
using Xunit;
using Xunit.Abstractions;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>
/// Pins the Loki data-plane wire: a <c>loki</c> sink in the bootstrap now WIRES through
/// <see cref="SinkKindRegistry"/> instead of degrading to unavailable, and an unknown kind
/// still degrades gracefully (the chaos finding stays closed).
/// <para>
/// The headline gap these tests guard: the control plane could already add / configure /
/// set-live a <c>loki</c> sink and <c>Herald.Sinks.Loki</c> is complete, but
/// <c>ApplyOneSink</c> had no mapping — so a live <c>loki</c> sink hit the default arm,
/// recorded <see cref="SinkSkipReason.Unmapped"/>, and never emitted. Now it instantiates
/// and attempts a push.
/// </para>
/// </summary>
public sealed class LokiSinkWiringTests
{
    private const string LoopbackUrl = "http://localhost:5210/api/logs/sse-publish";

    private static readonly string[] SeedLevels =
        { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" };

    private readonly ITestOutputHelper _out;

    public LokiSinkWiringTests(ITestOutputHelper output) => _out = output;

    private static PipelineBootstrap MakeBootstrap(
        string sinksJson, LoggerEntry[]? loggers = null, string minimumLevel = "Information")
    {
        using var sinksDoc = JsonDocument.Parse(sinksJson);
        return new PipelineBootstrap
        {
            Sinks = sinksDoc.RootElement.Clone(),
            Levels = (IReadOnlyList<string>)SeedLevels,
            MinimumLevel = minimumLevel,
            Loggers = (IReadOnlyList<LoggerEntry>?)loggers ?? Array.Empty<LoggerEntry>(),
        };
    }

    private static LoggerEntry FanOut() =>
        new() { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true };

    // ========================================================================
    // WIRES (not Unmapped / unavailable)
    // ========================================================================

    /// <summary>
    /// A live <c>loki</c> sink registers the Loki provider on the builder — the wire is real,
    /// not the old default-arm degrade. <c>CustomSinkProviderKinds</c> reflects the on-demand
    /// registration the registry performs.
    /// </summary>
    [Fact]
    public void LiveLokiSink_RegistersLokiProvider_OnDemand()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "loki", "name": "grafana-loki", "runState": "live", "enabled": true,
                "config": { "endpoint": "http://localhost:3100" } }
            ]
            """,
            loggers: new[] { FanOut() });

        var inspection = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "loki-test").Inspect();

        inspection.CustomSinkProviderKinds.Should().Contain(
            LokiLogSinkProvider.KindKey,
            "a live loki sink must register the Loki provider on demand — the kind is wired, not unmapped");

        _out.WriteLine(
            "[loki WIRES] live loki sink registered the Loki provider " +
            "(CustomSinkProviderKinds=[" + string.Join(", ", inspection.CustomSinkProviderKinds) + "]).");
    }

    /// <summary>
    /// The same live <c>loki</c> sink records NO skip diagnostic — it is not Unmapped and not
    /// ProviderUnavailable. This is the direct inverse of the old behaviour the gap described.
    /// </summary>
    [Fact]
    public void LiveLokiSink_ProducesNoSkipDiagnostic_NotUnmappedNotUnavailable()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "loki", "name": "grafana-loki", "runState": "live", "enabled": true,
                "config": { "endpoint": "http://localhost:3100" } }
            ]
            """,
            loggers: new[] { FanOut() });

        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(bootstrap, LoopbackUrl, "loki-test");

        built.Diagnostics.Skipped.Should().NotContain(
            s => s.Kind == LokiLogSinkProvider.KindKey,
            "a wired loki sink must not appear in the skip diagnostics — it is neither unmapped nor unavailable");

        _out.WriteLine(
            "[loki WIRES] no skip diagnostic for loki; total skips=" + built.Diagnostics.Skipped.Count + ".");
    }

    /// <summary>
    /// End-to-end instantiate-and-attempt: build + commit the pipeline with a live loki sink
    /// pointed at a local capture server, log an error event, and confirm the Loki sink
    /// instantiated and POSTed a streams payload to <c>/loki/api/v1/push</c>. This proves the
    /// sink object is real and emitting — the full Grafana walk is e2e-runner's, but the data
    /// plane is exercised here without Docker.
    /// </summary>
    [Fact]
    public async Task LiveLokiSink_InstantiatesAndPostsToLokiPushEndpoint()
    {
        using var capture = new LokiCaptureServer();
        await capture.StartAsync();

        var bootstrap = MakeBootstrap(
            $$"""
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "loki", "name": "grafana-loki", "runState": "live", "enabled": true,
                "config": { "endpoint": {{JsonSerializer.Serialize(capture.BaseUrl)}} } }
            ]
            """,
            loggers: new[] { FanOut() },
            // Verbose floor so the emitted event always clears the minimum and reaches the sinks.
            minimumLevel: "Verbose");

        await using (var result = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "loki-test").BuildAndCommit())
        {
            // Emit through the live pipeline entry point — the same StructuredLogger the drain
            // uses. The event fans out to console + the loki sink, which POSTs to the capture.
            result.Logger.Error(LogCategory.None, "loki wire smoke test");
        }

        // BuildAndCommit's DisposeAsync flushed the async queue; the loki sink's POST landed.
        var push = await capture.WaitForPushAsync(TimeSpan.FromSeconds(5));

        push.Should().NotBeNull(
            "the live loki sink must instantiate and POST to the Loki push endpoint — the data plane is wired");
        push!.Path.Should().Be("/loki/api/v1/push",
            "the Loki sink appends the canonical push path to the configured endpoint");

        // The body is the Loki streams shape: { "streams": [ { "stream": {...}, "values": [...] } ] }.
        using var doc = JsonDocument.Parse(push.Body);
        var streams = doc.RootElement.GetProperty("streams");
        streams.GetArrayLength().Should().BeGreaterThan(0, "the push carries at least one stream");
        var labels = streams[0].GetProperty("stream");
        labels.GetProperty("level").GetString().Should().NotBeNullOrWhiteSpace(
            "the loki sink auto-labels each event by level");

        _out.WriteLine($"[loki E2E] captured POST {push.Path}; body={push.Body}");
    }

    // ========================================================================
    // UNKNOWN KIND STILL DEGRADES (chaos finding stays closed)
    // ========================================================================

    /// <summary>
    /// Regression guard for the chaos finding: an unknown kind (datadog — advertised, no
    /// provider mapping) still degrades to a structured Unmapped skip, and the buildable sinks
    /// keep flowing. Wiring loki must not change the graceful-degrade posture for kinds the
    /// registry does not own.
    /// </summary>
    [Fact]
    public void UnknownKind_StillDegradesToUnmapped_BuildableSinksKeepFlowing()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "datadog", "name": "datadog-prod", "runState": "live", "enabled": true }
            ]
            """,
            loggers: new[] { FanOut() });

        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(bootstrap, LoopbackUrl, "loki-test");

        built.Diagnostics.Skipped.Should().Contain(
            s => s.Kind == "datadog" && s.Reason == SinkSkipReason.Unmapped,
            "an advertised-but-unmapped kind must still degrade to a structured Unmapped skip — chaos finding stays closed");
        built.Builder.Inspect().HasConsoleSink.Should().BeTrue(
            "the buildable console floor keeps flowing even when an unknown kind degrades");

        _out.WriteLine(
            "[degrade] datadog still degrades to Unmapped; console floor intact. " +
            "Wiring loki did not regress the graceful-degrade posture.");
    }

    // ========================================================================
    // Local capture server — receives the Loki push without Docker.
    // ========================================================================

    /// <summary>
    /// A tiny in-process HTTP server that captures the first request the Loki sink POSTs.
    /// Stands in for a real Loki when Docker is not available, so the instantiate-and-attempt
    /// test exercises the actual sink HttpClient path end to end.
    /// </summary>
    private sealed class LokiCaptureServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource<CapturedPush> _firstPush =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LokiCaptureServer()
        {
            // Port 0 lets the OS pick a free port so the test never collides with :5210.
            var port = GetFreePort();
            BaseUrl = $"http://localhost:{port}";
            _listener.Prefixes.Add($"{BaseUrl}/");
        }

        public string BaseUrl { get; }

        public Task StartAsync()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
            return Task.CompletedTask;
        }

        public async Task<CapturedPush?> WaitForPushAsync(TimeSpan timeout)
        {
            var completed = await Task.WhenAny(_firstPush.Task, Task.Delay(timeout));
            return completed == _firstPush.Task ? await _firstPush.Task : null;
        }

        private async Task AcceptLoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return; // listener stopped
                }

                string body;
                using (var reader = new System.IO.StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    body = await reader.ReadToEndAsync();
                }

                _firstPush.TrySetResult(new CapturedPush(ctx.Request.Url!.AbsolutePath, body));

                // Loki answers 204 on a successful push; mirror that so EnsureSuccessStatusCode passes.
                ctx.Response.StatusCode = (int)HttpStatusCode.NoContent;
                ctx.Response.Close();
            }
        }

        private static int GetFreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose()
        {
            if (_listener.IsListening)
            {
                _listener.Stop();
            }
            ((IDisposable)_listener).Dispose();
        }
    }

    private sealed record CapturedPush(string Path, string Body);
}
