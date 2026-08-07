using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using MMP.Herald;
using MMP.Herald.Configuration;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Quick;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>
/// Regression cover for the two drain-side breaks behind the DemoApp "empty live feed"
/// (2026-06-03), both in the prebuilt-event path the loopback HTTP tests cannot reach.
/// </summary>
/// <remarks>
/// <para>
/// <b>Bug 2 — external-injection consent.</b> The DemoApp drain is an external-injection
/// architecture: <c>LogEventSource</c> produces prebuilt <see cref="LogEvent"/>s and
/// <see cref="TenantPipeline.DispatchDrained"/> hands each to <c>Logger.Log(LogEvent)</c> —
/// the external-event-injection port. Herald.OSS gates that port OFF by default (the
/// external-event-injection-switch wave). Without
/// <c>QuickLogBuilder.AllowExternalEventInjection()</c>, every drained event was refused
/// silently, so nothing reached the sinks. <see cref="PipelineBootstrapToBuilder"/> now
/// opts in, so the prebuilt-event drain reaches the sink.
/// </para>
/// <para>
/// <b>Bug 3 — source/pipeline level-set drift.</b> A prebuilt event's level is stamped by
/// the source side against the DI registry; the pipeline filters against its OWN registry.
/// When an operator mutates the pipeline's level list (drops a level the source still emits),
/// the pipeline's filter throws <see cref="KeyNotFoundException"/> on that level — which,
/// uncaught at dispatch, faults the whole tenant on one stray event. <c>DispatchDrained</c>
/// now drops a level the live pipeline cannot rank instead of throwing.
/// </para>
/// </remarks>
public sealed class DrainInjectionRegressionTests
{
    private const string LoopbackUrl = "http://localhost:5999/api/logs/sse-publish";

    // A minimal capture sink bridged into the pipeline fan-out, mirroring the isolation
    // suite's PerTenantControllableSink. Records every event the pipeline routed to it.
    private sealed class CaptureSink : ILogger, ILoggerBridge
    {
        private readonly List<LogEvent> _received = new();
        private readonly object _sync = new();

        public ILogger AsLogger() => this;
        public IReadOnlyList<LogEvent> Received { get { lock (_sync) { return _received.ToArray(); } } }

        public void Log(LogEvent logEvent)
        {
            lock (_sync) { _received.Add(logEvent); }
        }
    }

    private static PipelineBootstrap BootstrapWithLevels(IReadOnlyList<string> levels, string minimumLevel)
    {
        using var sinkDoc = JsonDocument.Parse(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""");
        return new PipelineBootstrap
        {
            Sinks = sinkDoc.RootElement.Clone(),
            Levels = levels,
            MinimumLevel = minimumLevel,
            // Fan-out so the bridge sink attaches alongside the console floor (single-sink mode
            // would wire only the first sink and leave the bridge observing nothing).
            Loggers = new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true },
            },
        };
    }

    // Builds a committed TenantPipeline from a bootstrap + capture sink. The synchronous
    // Minimal strategy makes capture deterministic the moment an event is dispatched.
    private static (TenantPipeline Pipeline, CaptureSink Sink) BuildPipeline(PipelineBootstrap bootstrap)
    {
        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(
            bootstrap, LoopbackUrl, builderName: "drain-test", logger: NullLogger.Instance);
        var sink = new CaptureSink();
        built.Builder.WithPipelineStrategy(PipelineStrategy.Minimal());
        built.Builder.WithBridge(sink.AsLogger());
        var pipeline = TenantPipeline.Create("acme", built);
        return (pipeline, sink);
    }

    private static LogEvent PrebuiltEvent(LogLevel level, string message) =>
        new(
            TimeUtc: DateTimeOffset.UtcNow,
            Level: level,
            Category: LogCategory.None,
            MessageTemplate: message,
            Message: message,
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext,
            EventId: new LogEventId(1, "test"),
            CausedBy: null,
            GenSource: null);

    /// <summary>
    /// Bug 2 pin: dispatching a prebuilt event through the drain does NOT fire the external-
    /// injection REFUSAL notice — i.e. <c>PipelineBootstrapToBuilder.BuildWithEnrichers</c>
    /// granted the consent. Pre-fix (consent OFF) every drained event was refused at
    /// <c>Logger.Log</c> and a one-shot refusal notice fired on the runtime-message channel;
    /// the sinks stayed empty (the empty feed). Post-fix the consent is ON, so no refusal
    /// notice fires. Observing the refusal channel is deterministic (no async-drain timing,
    /// no bridge-flush dependency); the notice text names the external-injection refusal
    /// specifically, so a sibling test's unrelated notice cannot satisfy the match.
    /// </summary>
    [Fact]
    public async Task DispatchDrained_PrebuiltEvent_DoesNotFireInjectionRefusal()
    {
        var refusalNotices = new List<string>();
        void OnNotice(MMP.Herald.Diagnostics.RuntimeNotice n)
        {
            if (n.Message.IndexOf("injection", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lock (refusalNotices) { refusalNotices.Add(n.Message); }
            }
        }

        var bootstrap = BootstrapWithLevels(
            new[] { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" }, "Verbose");
        var (pipeline, _) = BuildPipeline(bootstrap);
        await using var __ = pipeline;

        MMP.Herald.Diagnostics.HeraldRuntimeMessages.OnNotice += OnNotice;
        try
        {
            var fatal = new LogLevel("fatal", "Fatal");
            pipeline.DispatchDrained(PrebuiltEvent(fatal, "DRAIN-NO-REFUSAL"), static e => e);
        }
        finally
        {
            MMP.Herald.Diagnostics.HeraldRuntimeMessages.OnNotice -= OnNotice;
        }

        refusalNotices.Should().BeEmpty(
            "with external-injection consent granted by BuildWithEnrichers, dispatching a " +
            "prebuilt event must NOT fire the injection-refusal notice that silenced the feed");
    }

    /// <summary>
    /// Bug 3 pin: an event whose level the live pipeline does not know is DROPPED, not thrown.
    /// The pipeline is built with five levels (no Verbose); a prebuilt event at the unknown
    /// "trace" level must not fault dispatch. Pre-guard this threw KeyNotFoundException out of
    /// the level filter and faulted the tenant; post-guard the event is dropped and dispatch
    /// returns cleanly, so a following known-level event still lands.
    /// </summary>
    [Fact]
    public async Task DispatchDrained_UnknownLevel_IsDroppedNotThrown()
    {
        // Five levels, no Verbose/trace — the operator-mutated shape that exposed the fault.
        var bootstrap = BootstrapWithLevels(
            new[] { "Fatal", "Error", "Warning", "Information", "Debug" }, "Debug");
        var (pipeline, sink) = BuildPipeline(bootstrap);
        await using var _ = pipeline;

        var unknownTrace = new LogLevel("trace", "Verbose");
        var knownError = new LogLevel("error", "Error");

        // The unknown-level event must not throw.
        var dispatchUnknown = () =>
            pipeline.DispatchDrained(PrebuiltEvent(unknownTrace, "UNKNOWN-LEVEL"), static e => e);
        dispatchUnknown.Should().NotThrow(
            "a level the live pipeline cannot rank must be dropped, never faulted");

        // And the pipeline stays usable: a known-level event still lands.
        pipeline.DispatchDrained(PrebuiltEvent(knownError, "KNOWN-AFTER-UNKNOWN"), static e => e);

        sink.Received.Should().ContainSingle("only the known-level event lands; the unknown one was dropped");
        sink.Received[0].Message.Should().Be("KNOWN-AFTER-UNKNOWN");
    }
}
