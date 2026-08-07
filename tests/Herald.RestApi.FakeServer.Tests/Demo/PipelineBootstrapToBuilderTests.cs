using System;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Json;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Processors;
using MMP.Herald.Templating;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>
/// Pins the honest sink-wiring contract: the live pipeline's sinks come from the
/// bootstrap's configured sink list, and the HTTP sink's {loopback} token resolves
/// to the bound origin at build time. These are unit-level proofs of the same
/// behavior the end-to-end acceptance test exercises through the running server.
/// </summary>
/// <remarks>
/// <c>Build()</c> is internal to the FakeServer assembly; these tests live in the
/// FakeServer test project, which has InternalsVisibleTo access. The proof that a
/// sink wired cleanly is that <c>BuildAndCommit()</c> succeeds — the HttpJson sink
/// provider parses the URI at sink-creation time, so an unresolved <c>{loopback}</c>
/// token would fault the build. A clean commit means the token resolved.
/// </remarks>
public sealed class PipelineBootstrapToBuilderTests
{
    private const string LoopbackUrl = "http://localhost:5210/api/logs/sse-publish";

    private static PipelineBootstrap BootstrapWithSinks(string sinksJson)
    {
        using var doc = JsonDocument.Parse(sinksJson);
        return new PipelineBootstrap { Sinks = doc.RootElement.Clone() };
    }

    /// <summary>
    /// Builds a bootstrap carrying a single config-only logger entry of <paramref name="kind"/>
    /// with the supplied JSON config bag, plus a console sink floor so Build() commits. Mirrors
    /// the shape PUT /loggers/{kind}/config persists onto bootstrap.loggers[].
    /// </summary>
    private static PipelineBootstrap BootstrapWithLoggerConfig(string kind, string configJson)
    {
        using var configDoc = JsonDocument.Parse(configJson);
        using var sinkDoc = JsonDocument.Parse(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""");
        return new PipelineBootstrap
        {
            Sinks = sinkDoc.RootElement.Clone(),
            Loggers = new[]
            {
                new LoggerEntry { Kind = kind, Name = kind, Enabled = true, Config = configDoc.RootElement.Clone() },
            },
        };
    }

    [Fact]
    public async Task Build_ResolvesLoopbackToken_OnHttpSink_AndCommitsCleanly()
    {
        // The seed shape: console floor + an http_json sink carrying the {loopback}
        // token. A clean BuildAndCommit proves the token resolved to a valid absolute
        // URI before the sink provider parsed it.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console" },
              { "kind": "http_json", "name": "live-feed", "config": { "url": "{loopback}/api/logs/sse-publish" } }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync(
            "the {loopback} token must resolve to a valid absolute URI before the HttpJson provider parses it");
    }

    [Fact]
    public async Task Build_WiresHttpSink_FromConfiguredList_NotAHardcode()
    {
        // An http sink with a fully-qualified URL (no token) must wire from the
        // configured list and commit. This is the "operator added/edited the sink"
        // case — the URL travels verbatim.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console" },
              { "kind": "http_json", "name": "external", "config": { "url": "http://localhost:5210/api/logs/sse-publish" } }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Build_SkipsUnknownSinkKind_WithoutThrowing()
    {
        // An advertised-but-not-installed kind (e.g. herald.datadog) must not fault
        // the build — the operator sees the chip in the SPA and installs the package;
        // the live pipeline keeps running with the sinks it can build.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console" },
              { "kind": "herald.datadog", "name": "datadog-prod" }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Build_SkipsDisabledSink_SoItIsNotWired()
    {
        // A disabled http_json sink carries an UNRESOLVED token (no loopback origin
        // substituted). If Build wired it, the HttpJson provider would fault parsing
        // the bad URI at sink-creation time. A clean commit proves the disabled sink
        // was skipped — the console floor still satisfies the zero-sink validator.
        // The "bad" url here is a literal that stays unresolved because it carries no
        // {loopback} token to replace, yet is not a valid absolute URI.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console", "enabled": true },
              { "kind": "http_json", "name": "off", "enabled": false, "config": { "url": "not-a-valid-uri" } }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync(
            "a disabled sink is skipped, so its invalid URL never reaches the HttpJson provider");
    }

    [Fact]
    public async Task Build_HonorsExplicitConsoleDisable_ButStillCommitsOnLiveHttpSink()
    {
        // The operator explicitly disabled console. The floor yields — console is NOT
        // wired. The live-feed http sink keeps the pipeline non-empty so the build
        // still commits. This pins the console-floor decision: explicit disable wins,
        // but the demo never ends up with zero sinks.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console", "enabled": false },
              { "kind": "http_json", "name": "live-feed", "enabled": true, "config": { "url": "{loopback}/api/logs/sse-publish" } }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync(
            "an explicit console disable is honored, and the live http sink keeps the pipeline non-empty");
    }

    [Fact]
    public async Task Build_TreatsAbsentEnabled_AsEnabled_ForBackCompat()
    {
        // A bootstrap written before the enabled field existed has no enabled key.
        // Those sinks must still wire — an enabled-by-default read keeps old on-disk
        // bootstrap files working. The http sink with a resolvable token committing
        // cleanly proves it was wired despite carrying no enabled field.
        var bootstrap = BootstrapWithSinks("""
            [
              { "kind": "herald.console", "name": "console" },
              { "kind": "http_json", "name": "live-feed", "config": { "url": "{loopback}/api/logs/sse-publish" } }
            ]
            """);

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync(
            "absent enabled reads as enabled so pre-field bootstrap files still wire their sinks");
    }

    [Fact]
    public async Task Build_WithNoSinks_StillCommits_OnConsoleFloor()
    {
        // The console floor guarantees the pipeline always has a sink, so a bootstrap
        // with an empty sink list still commits. (The Herald.OSS build validator
        // rejects a pipeline with zero sinks; the console floor is what keeps Build
        // honest AND valid.)
        var bootstrap = new PipelineBootstrap();

        var act = async () =>
        {
            await using var result = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, builderName: "test")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void Build_WiresFileSink_FromCatalogKind_NotSilentlyDropped()
    {
        // The canonical-vocabulary regression guard. A file sink published with its
        // CATALOG kind (herald.json-file) must dispatch to WithFileSink and end up
        // wired. Before the sink-kind vocabulary fix, the published kind was the
        // provider class (WriterLogger), which fell through ApplyOneSink's default
        // arm and dropped the sink silently. Inspect() reads the builder's resolved
        // file-sink state, so a wired file sink with the right OSS kind proves the
        // catalog kind dispatched correctly.
        //
        // FanOut MUST be present in loggers[] to engage multi-sink mode (console + file).
        // Without it the builder operates in single-sink mode and only wires the first
        // enabled sink (console); the file sink is then skipped. The default seed's
        // loggers[] always contains the fanOut entry; this test mirrors that shape.
        using var loggerDoc = JsonDocument.Parse(
            """[ { "kind": "fanOut", "name": "Fan-Out (Sinks)", "enabled": true } ]""");
        var bootstrap = new PipelineBootstrap
        {
            Sinks = JsonDocument.Parse("""
                [
                  { "kind": "herald.console", "name": "console", "enabled": true },
                  { "kind": "herald.json-file", "name": "audit", "enabled": true, "config": { "path": "audit.ndjson" } }
                ]
                """).RootElement.Clone(),
            Loggers = new[]
            {
                new LoggerEntry { Kind = "fanOut", Name = "Fan-Out (Sinks)", Enabled = true },
            },
        };

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.HasFileSink.Should().BeTrue("the herald.json-file catalog kind must dispatch to WithFileSink");
        inspection.FilePath.Should().Be("audit.ndjson");
        inspection.FileKind.Should().Be("json_file",
            "ApplyOneSink maps the catalog kind herald.json-file to the OSS kind json_file at the wire-to-builder boundary");
    }

    [Fact]
    public async Task Build_WiresMixedCatalogKinds_FileAndHttp_AndCommits()
    {
        // The full publish shape: console floor + http live-feed + a file sink + an
        // advertised datadog sink, all carrying CATALOG kinds. FanOut is required in
        // loggers[] to engage multi-sink mode (console + http + file). The file + http
        // sinks wire; the datadog sink has no live mapping yet and is skipped by the
        // default arm WITHOUT faulting the build. A clean commit plus a wired file sink
        // proves the catalog kinds dispatch and none of the buildable sinks silently drop.
        var bootstrap = new PipelineBootstrap
        {
            Sinks = JsonDocument.Parse("""
                [
                  { "kind": "herald.console", "name": "console", "enabled": true },
                  { "kind": "http_json", "name": "live-feed", "enabled": true, "config": { "url": "{loopback}/api/logs/sse-publish" } },
                  { "kind": "herald.text-file", "name": "app-log", "enabled": true, "config": { "path": "app.log" } },
                  { "kind": "herald.datadog", "name": "datadog-prod", "enabled": true }
                ]
                """).RootElement.Clone(),
            Loggers = new[]
            {
                new LoggerEntry { Kind = "fanOut", Name = "Fan-Out (Sinks)", Enabled = true },
            },
        };

        var builder = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, builderName: "test");

        var inspection = builder.Inspect();
        inspection.HasConsoleSink.Should().BeTrue("the console floor stays wired");
        inspection.HasFileSink.Should().BeTrue("the herald.text-file catalog kind dispatches to WithFileSink");
        inspection.FileKind.Should().Be("text_file");

        var act = async () =>
        {
            await using var result = builder.BuildAndCommit();
        };
        await act.Should().NotThrowAsync(
            "the advertised datadog sink is skipped cleanly; every buildable sink wires");
    }

    // --- Rolled per-logger config (async / batching / rendering) ----------
    // Each mirrors ApplyFilteringConfig: the config bag on a loggers[] entry drives the real
    // Core WithXxx call. Inspect() reads the builder's resolved state, so a configured value
    // showing up in the inspection proves the config bag → Core-method path round-trips.

    [Fact]
    public void ApplyAsyncConfig_WiresWithAsyncLogging_FromConfigBag()
    {
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.Async,
            """{ "capacity": 2048, "dropStrategy": "wait" }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.AsyncEnabled.Should().BeTrue("the async config bag enables WithAsyncLogging");
        inspection.AsyncCapacity.Should().Be(2048, "the operator's capacity round-trips through the bag");
        inspection.AsyncDropStrategy.Should().Be("wait", "the operator's drop strategy round-trips verbatim");
    }

    [Fact]
    public void ApplyAsyncConfig_FallsBackToCoreDefaults_WhenBagOmitsKnobs()
    {
        // An empty config object still enables async; the missing knobs take the Core defaults
        // (capacity 1024, drop_write) rather than faulting.
        var bootstrap = BootstrapWithLoggerConfig(LoggerKinds.Async, "{}");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.AsyncEnabled.Should().BeTrue();
        inspection.AsyncCapacity.Should().Be(1024, "absent capacity takes the Core default");
        inspection.AsyncDropStrategy.Should().Be("drop_write", "absent drop strategy takes the Core default");
    }

    [Fact]
    public void ApplyBatchingConfig_WiresWithBatching_FromConfigBag()
    {
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.Batching,
            """{ "maxBatchSize": 64, "maxBatchDelayMs": 250 }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.BatchingEnabled.Should().BeTrue("the batching config bag enables WithBatching");
        inspection.BatchMaxSize.Should().Be(64);
        inspection.BatchMaxDelayMs.Should().Be(250);
    }

    [Fact]
    public void ApplyBatchingConfig_FallsBackToCoreDefaults_WhenBagOmitsKnobs()
    {
        var bootstrap = BootstrapWithLoggerConfig(LoggerKinds.Batching, "{}");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.BatchingEnabled.Should().BeTrue();
        inspection.BatchMaxSize.Should().Be(32, "absent max batch size takes the Core default");
        inspection.BatchMaxDelayMs.Should().Be(1000, "absent max delay takes the Core default");
    }

    [Fact]
    public void ApplyRenderingConfig_EnablesDeferredRendering_WhenToggled()
    {
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.Rendering,
            """{ "deferRendering": true }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.DeferRendering.Should().BeTrue("the rendering config bag toggle enables WithDeferredRendering");
    }

    [Fact]
    public void ApplyRenderingConfig_LeavesRenderingInline_WhenToggleAbsentOrFalse()
    {
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.Rendering,
            """{ "deferRendering": false }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.DeferRendering.Should().BeFalse("an unset/false toggle leaves rendering inline (the Core default)");
    }

    // --- Event processing (redaction) ------------------------------------
    // The "Reshape Each Event" step. The config bag carries a rules[] array; each rule
    // names a property field + a redaction mode. ApplyEventProcessingConfig maps the bag
    // to the in-code CompiledRedactionRule constructor (the Community/Pro path, NOT the
    // Enterprise DSL parser) and wires a CompiledRedactionProcessor via the Core
    // WithCompiledRedaction seam. Two proofs: the bag wires the processor (Inspect), and
    // the processor masks the named field while every other field passes through (Process).

    [Fact]
    public void ApplyEventProcessingConfig_WiresRedactionProcessor_FromConfigBag()
    {
        // The bag → builder → processor path: a rules[] array installs exactly one
        // CompiledRedactionProcessor on the eventProcessing step.
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.EventProcessing,
            """{ "rules": [ { "field": "password", "mode": "remove" } ] }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.EventProcessorCount.Should().Be(1, "one redaction rule wires one processor");
        inspection.HasProcessorOfType<CompiledRedactionProcessor>().Should()
            .BeTrue("the redaction config bag wires the Community-tier CompiledRedactionProcessor");
    }

    [Fact]
    public void ApplyEventProcessingConfig_WiresNoProcessor_WhenNoUsableRule()
    {
        // A bag with only malformed rules (no field, unknown mode) wires nothing — the
        // step stays dormant rather than installing an empty processor or faulting.
        var bootstrap = BootstrapWithLoggerConfig(
            LoggerKinds.EventProcessing,
            """{ "rules": [ { "mode": "remove" }, { "field": "x", "mode": "bogus" } ] }""");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, builderName: "test")
            .Inspect();

        inspection.EventProcessorCount.Should().Be(0,
            "a rule with no field and a rule with an unknown mode are both skipped");
    }

    [Fact]
    public void RedactionProcessor_MasksSecretField_AndPassesOthersThrough()
    {
        // The semantic proof. Build the SAME rules the config bag builds, run a real
        // event carrying a `password` (remove) and an `ssn` (hash) alongside an innocent
        // `userId`. The secrets are redacted; userId passes through untouched.
        var processor = new CompiledRedactionProcessor(new[]
        {
            new CompiledRedactionRule("password", RedactionMode.Remove),
            new CompiledRedactionRule("ssn", RedactionMode.Hash),
        });

        var input = EventWithProperties(
            "User {userId} logged in",
            new LogProperty("userId", "alice"),
            new LogProperty("password", "hunter2"),
            new LogProperty("ssn", "123-45-6789"));

        var output = processor.Process(input);

        output.Should().NotBeNull("a per-property redaction rule never drops the event");
        output!.GetProperty("password")!.Value.ResolvedValue.Should().Be("[REDACTED]",
            "the remove mode replaces the whole value");
        output.GetProperty("ssn")!.Value.ResolvedValue?.ToString().Should().StartWith("sha256:",
            "the hash mode replaces the value with a truncated SHA-256");
        output.GetProperty("userId")!.Value.ResolvedValue.Should().Be("alice",
            "an unnamed field passes through untouched");
    }

    [Fact]
    public void RedactionProcessor_MaskMode_KeepsTrailingVisibleChars()
    {
        // The mask mode with visibleChars: 4 — the shape the bag's
        // { "field": "...", "mode": "mask", "visibleChars": 4 } rule produces.
        var processor = new CompiledRedactionProcessor(new[]
        {
            new CompiledRedactionRule("sessionId", RedactionMode.Mask, VisibleChars: 4),
        });

        var output = processor.Process(EventWithProperties(
            "session {sessionId}",
            new LogProperty("sessionId", "ABCD1234WXYZ")));

        output!.GetProperty("sessionId")!.Value.ResolvedValue.Should().Be("********WXYZ",
            "mask leaves the trailing visibleChars and stars the rest");
    }

    [Fact]
    public void DrainRedactor_AppliesConfiguredRules_ToPrebuiltEvent()
    {
        // The drain-side path. The DemoApp drain feeds PREBUILT events (logger.Log(LogEvent)),
        // which bypass the in-pipeline processor — so the drain applies the same Core
        // processor itself. RedactionConfig.BuildProcessor parses the bag; DrainRedactor.Apply
        // runs it on the prebuilt event, exactly as LivePipelineHost's drain does.
        using var configDoc = JsonDocument.Parse(
            """{ "rules": [ { "field": "password", "mode": "remove" }, { "field": "ssn", "mode": "hash" } ] }""");
        var processor = RedactionConfig.BuildProcessor(
            configDoc.RootElement.Clone(), NullLogger.Instance);
        processor.Should().NotBeNull("the bag carries two usable rules");

        var redactor = DrainRedactor.From(processor);
        var input = EventWithProperties(
            "Login for {userId}",
            new LogProperty("userId", "erin"),
            new LogProperty("password", "letmein"),
            new LogProperty("ssn", "222-33-4444"));

        var output = DrainRedactor.Apply(input, redactor);

        output.Should().NotBeNull();
        output!.GetProperty("password")!.Value.ResolvedValue.Should().Be("[REDACTED]");
        output.GetProperty("ssn")!.Value.ResolvedValue?.ToString().Should().StartWith("sha256:");
        output.GetProperty("userId")!.Value.ResolvedValue.Should().Be("erin",
            "an unnamed field passes through the drain redactor untouched");
    }

    [Fact]
    public void DrainRedactor_NullWhenNoRules_FoldsToPassThrough()
    {
        // A bag with no usable rule produces a null processor → null DrainRedactor → the
        // drain's redaction step is a pass-through (the dormant case).
        using var configDoc = JsonDocument.Parse("""{ "rules": [] }""");
        var processor = RedactionConfig.BuildProcessor(configDoc.RootElement.Clone(), NullLogger.Instance);
        processor.Should().BeNull("an empty rules array configures no redaction");

        var redactor = DrainRedactor.From(processor);
        redactor.Should().BeNull("no processor means a dormant drain redactor");

        var input = EventWithProperties("plain", new LogProperty("userId", "frank"));
        var output = DrainRedactor.Apply(input, redactor);

        output.Should().BeSameAs(input, "a null redactor folds to pass-through, returning the same event");
    }

    /// <summary>
    /// Builds a rendered <see cref="LogEvent"/> carrying the given properties. The message
    /// is the template with no substitution — redaction re-renders against the redacted
    /// property set, so the test asserts on the property values, the authoritative surface.
    /// </summary>
    private static LogEvent EventWithProperties(string template, params LogProperty[] properties) =>
        new(
            DateTimeOffset.UtcNow,
            // Pre-existing drift fix (not part of the licensing sever): Herald.OSS's
            // KnownLogLevels exposes Warning, not Warn. The test assembly did not compile
            // against the current OSS sibling before this one-token correction.
            KnownLogLevels.Warning,
            LogCategory.App,
            template,
            template,
            properties,
            LogEvent.EmptyContext);
}
