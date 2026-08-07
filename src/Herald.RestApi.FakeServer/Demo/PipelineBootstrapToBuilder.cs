using System;
using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Storage;
using MMP.Herald.Configuration;
using MMP.Herald.Enrichers;
using MMP.Herald.Pipeline.Processors;
using MMP.Herald.Quick;
using MMP.Herald.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Pure-function translator from a stored <see cref="PipelineBootstrap"/>
/// document to a configured (but not-yet-built) <see cref="QuickLogBuilder"/>.
/// Used by <see cref="LivePipelineHost"/> at startup and by
/// <see cref="PipelineRebuildCoordinator"/> after every runtime-relevant
/// bootstrap mutation.
/// </summary>
/// <remarks>
/// <para>
/// <b>Mapping.</b>
/// </para>
/// <list type="bullet">
///   <item><description>
///     <c>Sinks[]</c> → one builder call per ENABLED entry. The bootstrap's sink
///     list is the source of truth for the live pipeline's sinks. Each entry's
///     <c>kind</c> dispatches to the matching QuickLogBuilder call; the
///     <c>http_json</c> kind's <c>config.url</c> carries a <see cref="LoopbackUrlState.Token"/>
///     placeholder that resolves to the bound loopback origin at build time.
///     This is what makes the DemoApp live feed honest: the HTTP sink that
///     feeds the SSE view is a visible, configured entry, not a hidden hardcode.
///     An entry with <c>enabled: false</c> is skipped — a disabled sink is not
///     wired, so it receives no events. Absent <c>enabled</c> reads as enabled
///     (back-compat with bootstrap files written before the field existed).
///   </description></item>
///   <item><description>
///     <c>Levels[]</c> → <c>WithLevelOrder(levels)</c>. The ordered name array
///     becomes the pipeline's level ranking.
///   </description></item>
///   <item><description>
///     <c>MinimumLevel</c> → <c>WithMinimumLevel(name)</c>. Skipped when null
///     so the pipeline's built-in default applies.
///   </description></item>
///   <item><description>
///     <c>Loggers[]</c> → one builder call per entry the bootstrap can express.
///     The FlightRecorder kind wires the FR decorator (skipped when disarmed,
///     per the project-flight-recorder-becomes-logger memory rule). The FanOut
///     kind is a chain-view marker only — it is skipped on a documented arm
///     because the fan-out is structural (Core builds the SafeCompositeLogger
///     from the configured sinks), not wired from this entry. Other kinds are
///     logged-and-skipped because the <see cref="LoggerEntry"/> shape carries
///     only FR fields today; a kind that needs its own config travels when the
///     entry shape grows to carry it.
///   </description></item>
///   <item><description>
///     <c>Categories[]</c> → <b>no-op</b>. Categories are pass-through
///     structured JSON per the project-category-is-passthrough-structured-json
///     memory rule; chrome-only and client-side filtered.
///   </description></item>
///   <item><description>
///     <c>Enrichers[]</c> → reconstructed via <see cref="EnricherKindRegistry"/>
///     (the bootstrap carries the Core CLASS names) and added to the builder
///     EnricherSet. The SAME instances are returned from
///     <see cref="BuildWithEnrichers"/> so the drain runs them on pre-built
///     events (see <see cref="DrainEnricher"/>). Unknown / missing-config kinds
///     are logged and skipped, mirroring <c>ApplySinks</c> tolerance.
///   </description></item>
/// </list>
/// <para>
/// <b>Console floor.</b> The console sink is wired as a floor — terminal output is
/// a reasonable guarantee for a demo, and the Herald.OSS build validator rejects a
/// zero-sink pipeline. The floor yields to an EXPLICIT operator disable: a bootstrap
/// console entry with <c>enabled: false</c> silences it (the operator chose that). A
/// bootstrap with no console entry, or one left enabled, keeps the floor. The seed
/// ships console enabled, so the out-of-box demo always shows console output.
/// Everything else comes from the bootstrap's configured sink list.
/// </para>
/// </remarks>
internal static class PipelineBootstrapToBuilder
{
    /// <summary>
    /// Builds a configured <see cref="QuickLogBuilder"/> from a bootstrap +
    /// loopback URL. Does NOT call <c>Build()</c> or <c>BuildAndCommit()</c>
    /// — callers do that, choosing between initial-start and live-swap.
    /// </summary>
    /// <param name="bootstrap">The stored pipeline bootstrap document.</param>
    /// <param name="loopbackUrl">
    /// The fully-resolved loopback SSE-publish URL
    /// (<c>http://localhost:{boundPort}/api/logs/sse-publish</c>). Its origin
    /// resolves the <see cref="LoopbackUrlState.Token"/> in any HTTP sink's config.
    /// </param>
    /// <param name="builderName">Optional builder name.</param>
    /// <param name="logger">
    /// Optional logger for skip/diagnostic lines. Defaults to a null logger so
    /// the unit tests can call Build() without a DI graph.
    /// </param>
    public static QuickLogBuilder Build(
        PipelineBootstrap bootstrap,
        string loopbackUrl,
        string? builderName = null,
        ILogger? logger = null) =>
        BuildWithEnrichers(bootstrap, loopbackUrl, builderName, logger).Builder;

    /// <summary>
    /// The product of a bootstrap-to-builder translation: the configured
    /// <see cref="QuickLogBuilder"/> plus the enricher instances reconstructed
    /// from the bootstrap enrichers[] array. The drain runs the SAME instances
    /// against pre-built events (see <see cref="DrainEnricher"/>), so the field
    /// values the live view shows come from the exact enricher objects the
    /// builder wired - one reconstruction, no second source of truth.
    /// </summary>
    /// <remarks>
    /// <see cref="Diagnostics"/> carries any LIVE sink the translation could not wire
    /// (unmapped kind, or a provider whose assembly failed to load). It is the build-side
    /// half of the graceful-degrade contract: the host reads it to surface pipeline health,
    /// so a sink set <c>live</c> that silently emits nothing is observable instead of a
    /// green control plane over a dead drain.
    /// </remarks>
    public readonly record struct BuildResult(
        QuickLogBuilder Builder,
        IReadOnlyList<ILogEnricher> Enrichers,
        SinkBuildDiagnostics Diagnostics);

    /// <summary>
    /// Builds a configured <see cref="QuickLogBuilder"/> AND returns the
    /// reconstructed enricher chain so the drain can run it on pre-built events.
    /// </summary>
    public static BuildResult BuildWithEnrichers(
        PipelineBootstrap bootstrap,
        string loopbackUrl,
        string? builderName = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentException.ThrowIfNullOrWhiteSpace(loopbackUrl);
        logger ??= NullLogger.Instance;

        // ONE reconstruction. The instances flow to the builder EnricherSet
        // (factory hot path) AND back to the caller for the drain. A fresh
        // registry auto-registers the 7 Core builtins in its ctor; constructing
        // it per-build keeps the registration process-local, the same posture
        // as the per-builder HttpJson provider registration in TryRegisterHttpJsonProvider.
        var reconstructedEnrichers = DrainEnricher.Reconstruct(
            bootstrap.Enrichers, new EnricherKindRegistry(), logger);

        var builder = string.IsNullOrEmpty(builderName)
            ? QuickLogBuilder.Create()
            : QuickLogBuilder.Create(builderName);

        builder.WithPipelineStrategy(PipelineStrategy.Default());

        // The DemoApp drain is an EXTERNAL-INJECTION architecture by design: LogEventSource
        // produces prebuilt LogEvents (the Fake generator + the /api/logs/incoming Outside
        // producer), and TenantPipeline.DispatchDrained hands each to Logger.Log(LogEvent) —
        // the external-event-injection port. Herald.OSS gates that port OFF by default
        // (AllowExternalEventInjection consent, added on the external-event-injection-switch
        // wave): without consent, Log(LogEvent) drops every event silently and fires a one-shot
        // diagnostic notice. That default-off gate is exactly what silenced the DemoApp live
        // feed — events reached the drain, were dispatched, then refused at the injection port.
        // The DemoApp owns its events (it built them) and vets them, so it opts in here. This is
        // the one builder line that makes the whole prebuilt-event drain reach the sinks; every
        // tenant pipeline is built through this method, so the consent is uniform.
        builder.AllowExternalEventInjection();

        // Collects every LIVE sink the translation could not wire. Threaded through
        // ApplySinks so the unmapped/unavailable kinds become a structured diagnostic
        // (returned on the BuildResult) instead of a Debug-only log the operator never sees.
        var skipped = new List<SkippedSink>();

        // FINDING 1a — register each kind's provider ONLY when the bootstrap actually wires
        // a live sink of that kind. A console-only pipeline no longer hard-depends on any
        // optional sink assembly: registering on demand keeps a missing optional package
        // (HttpJson, Loki, …) from taking down the console floor that has nothing to do with
        // it. Each registration is per-builder and guarded — a kind whose assembly cannot
        // load degrades that ONE sink to unavailable and never mutates the process-wide
        // LogSinkProviderRegistry.Default. The set of kinds is the registry's, not a switch.
        RegisterProvidersForLiveKinds(builder, bootstrap, logger, skipped);

        // Fan-Out (the SafeCompositeLogger) is what lets a pipeline hold MULTIPLE
        // sinks. Without a fanOut entry in loggers[], the pipeline has exactly ONE
        // sink slot: the first configured sink. In that single-sink mode we also
        // SUPPRESS the console floor - the floor exists to guarantee at least one
        // sink, but the single configured sink already satisfies that, and keeping
        // the floor would silently make the pipeline a two-sink fan-out, contradicting
        // "no Fan-Out => one sink." When Fan-Out IS present the console floor behaves
        // as before (always-on unless explicitly disabled).
        var hasFanOut = HasFanOut(bootstrap);

        // Multi-sink mode (Fan-Out present): the console floor is always-on unless the
        // operator explicitly disabled it. It is wired BEFORE ApplySinks so the fan-out
        // includes it alongside the configured sinks.
        if (hasFanOut && !IsConsoleExplicitlyDisabled(bootstrap))
        {
            builder.WithConsoleSink();
        }

        ApplySinks(builder, bootstrap, loopbackUrl, logger, hasFanOut, skipped);

        // Console floor BACKSTOP (FINDING 1 — graceful-degrade): a pipeline must never end up
        // with zero sinks. In single-sink mode the configured sink is the one slot, so no floor
        // is added when a sink wired. But if NOTHING wired — an empty bootstrap, or every live
        // sink degraded to unavailable because its provider was missing — the floor is the
        // backstop that keeps the pipeline buildable and at least flowing console. Before the
        // HttpJson-provider decoupling this was masked: the unconditional provider registration
        // counted as a phantom sink and hid the zero-sink case. Now the floor handles it
        // honestly. The floor still yields to an explicit operator console-disable.
        if (!builder.Inspect().HasAnySink && !IsConsoleExplicitlyDisabled(bootstrap))
        {
            builder.WithConsoleSink();
        }

        ApplyLevels(builder, bootstrap);
        ApplyMinimumLevel(builder, bootstrap);
        ApplyLoggers(builder, bootstrap, logger);
        // Reconstruct + wire the bootstrap enrichers. The reconstructed
        // instances are also returned to the caller (see BuildWithEnrichers) so
        // the drain runs the SAME instances against pre-built events. Categories
        // remain an intentional no-op (pass-through structured JSON).
        ApplyEnrichers(builder, bootstrap, reconstructedEnrichers);

        var diagnostics = skipped.Count == 0
            ? SinkBuildDiagnostics.None
            : new SinkBuildDiagnostics(skipped);
        return new BuildResult(builder, reconstructedEnrichers, diagnostics);
    }

    // --- On-demand provider registration (FINDING 1) ----------------------

    /// <summary>
    /// Registers the provider for every kind the bootstrap wires LIVE, one registration per
    /// kind, and only for kinds whose wiring entry carries a provider registration (console
    /// and file kinds use Core's built-in providers and need none). This is the decoupling +
    /// degrade half of the graceful-degrade contract, generalized across the sink registry:
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Decouple.</b> A console-only bootstrap registers no optional providers, so a
    ///     host missing an optional sink package still builds + flows the console floor.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Degrade.</b> If a wired kind's provider assembly cannot load (package removed
    ///     after the config was written), the registration catches the assembly-load failure,
    ///     records a ProviderUnavailable skip for that ONE sink, and the build keeps going —
    ///     the other sinks still wire. The catch lives in <see cref="SinkKindRegistry"/>; a
    ///     genuine bug inside a present provider surfaces as a different exception and is NOT
    ///     swallowed.
    ///   </description></item>
    /// </list>
    /// </summary>
    private static void RegisterProvidersForLiveKinds(
        QuickLogBuilder builder, PipelineBootstrap bootstrap, ILogger logger, List<SkippedSink> skipped)
    {
        if (bootstrap.Sinks is not { ValueKind: JsonValueKind.Array } sinks)
        {
            return;
        }

        // One registration per kind: a kind wired by two live sinks still registers its
        // provider once. The first live sink's name labels any degrade record.
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sink in sinks.EnumerateArray())
        {
            if (!IsEnabled(sink))
            {
                continue;
            }
            var kind = ReadString(sink, "kind");
            if (string.IsNullOrWhiteSpace(kind) || !registered.Add(kind))
            {
                continue;
            }
            if (SinkKindRegistry.Resolve(kind)?.RegisterProvider is { } register)
            {
                register(builder, ReadString(sink, "name") ?? kind, logger, skipped);
            }
        }
    }

    // --- Sinks ------------------------------------------------------------

    /// <summary>
    /// Wires each entry in the bootstrap's pass-through <c>sinks[]</c> array
    /// onto the builder. The console sink is wired separately as the always-on
    /// floor, so a console entry here is skipped (avoids a duplicate console
    /// sink). Unknown kinds are logged and skipped so an advertised-but-not-
    /// installed sink (e.g. Datadog before its package lands) does not fault the
    /// build.
    /// </summary>
    private static void ApplySinks(
        QuickLogBuilder builder, PipelineBootstrap bootstrap, string loopbackUrl, ILogger logger, bool hasFanOut,
        List<SkippedSink> skipped)
    {
        if (bootstrap.Sinks is not { ValueKind: JsonValueKind.Array } sinks)
        {
            return;
        }

        var loopbackOrigin = ResolveLoopbackOrigin(loopbackUrl);

        // Single-sink mode (no Fan-Out): wire ONLY the first enabled sink, and wire it
        // even if it is console (the floor is suppressed in this mode). This enforces
        // Steve's rule "no Fan-Out => one sink." The remaining sinks are left unwired;
        // the operator must add Fan-Out to fan to more than one.
        if (!hasFanOut)
        {
            foreach (var sink in sinks.EnumerateArray())
            {
                if (!IsEnabled(sink) || string.IsNullOrWhiteSpace(ReadString(sink, "kind")))
                {
                    continue;
                }
                ApplyOneSink(builder, sink, loopbackOrigin, logger, allowConsole: true, skipped);
                return; // first enabled sink only
            }
            return;
        }

        // Multi-sink mode (Fan-Out present): wire every enabled sink. Console is skipped
        // here because the always-on floor in Build wires it.
        foreach (var sink in sinks.EnumerateArray())
        {
            ApplyOneSink(builder, sink, loopbackOrigin, logger, allowConsole: false, skipped);
        }
    }

    /// <summary>
    /// True when the bootstrap's loggers[] contains a fanOut entry. Fan-Out
    /// (SafeCompositeLogger) is what enables MULTIPLE sinks; without it the pipeline
    /// has a single sink slot.
    /// </summary>
    private static bool HasFanOut(PipelineBootstrap bootstrap)
    {
        foreach (var logger in bootstrap.Loggers)
        {
            if (string.Equals(logger.Kind, LoggerKinds.FanOut, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Dispatches one bootstrap sink entry to its wiring via <see cref="SinkKindRegistry"/>.
    /// The registry lookup replaces the old per-kind switch: adding a sink is registering one
    /// table entry, the same Composable seam the ingest decoders use. Console keeps its own
    /// path here (floor semantics + single-sink-mode); every destination sink resolves through
    /// the registry. A sink whose <c>enabled</c> flag is false is skipped — a disabled sink is
    /// not wired, so it receives no events. A kind no entry owns degrades to a structured
    /// Unmapped skip instead of faulting the build.
    /// </summary>
    private static void ApplyOneSink(
        QuickLogBuilder builder, JsonElement sink, string loopbackOrigin, ILogger logger, bool allowConsole,
        List<SkippedSink> skipped)
    {
        var kind = ReadString(sink, "kind");
        var name = ReadString(sink, "name");
        if (string.IsNullOrWhiteSpace(kind))
        {
            return;
        }

        // Honor the operator's run-state: a disabled sink doesn't get wired.
        if (!IsEnabled(sink))
        {
            logger.LogDebug("Bootstrap sink '{Name}' ({Kind}) is disabled; skipping.", name ?? kind, kind);
            return;
        }

        // Console: in multi-sink mode the always-on floor wires it, so skip here. In
        // single-sink mode (allowConsole) the floor is suppressed, so a console first-sink
        // must be wired explicitly or the pipeline would have zero sinks. Console stays out
        // of the registry because its floor role is special, not a uniform destination sink.
        if (IsConsoleKind(kind))
        {
            if (allowConsole)
            {
                builder.WithConsoleSink();
            }
            return;
        }

        if (SinkKindRegistry.Resolve(kind) is { } wiring)
        {
            // The declaration reads config fields through a closure over this entry so each
            // wiring owns its own field names without re-passing the JsonElement around.
            wiring.Declare(builder, name, field => ReadConfigString(sink, field), loopbackOrigin, logger);
            return;
        }

        // FINDING 2 — advertised-but-not-installed kinds (e.g. datadog) land here. Skip rather
        // than throw so the live pipeline keeps running with the sinks it CAN build — but
        // record the skip as a structured diagnostic instead of a Debug-only line. A sink the
        // operator set LIVE that the host cannot map must be observable: the build result
        // carries this, the host surfaces it as pipeline health, and GET /sinks projects the
        // same sink as errored/unavailable.
        logger.LogWarning(
            "Bootstrap sink '{Name}' (kind '{Kind}') is set live but has no live-pipeline mapping; " +
            "degrading it to unavailable and continuing with the buildable sinks.", name ?? kind, kind);
        skipped.Add(new SkippedSink(kind, name ?? kind, SinkSkipReason.Unmapped));
    }

    /// <summary>
    /// True when a bootstrap sink kind denotes the console sink (catalog kind or OSS kind).
    /// Console is dispatched separately from the registry because it is the always-on floor,
    /// not a uniform destination sink.
    /// </summary>
    private static bool IsConsoleKind(string kind) =>
        string.Equals(kind, "herald.console", StringComparison.Ordinal)
        || string.Equals(kind, KnownSinkKinds.Console, StringComparison.Ordinal);

    /// <summary>
    /// Extracts the origin (scheme + host + port) from the resolved loopback URL
    /// so a sink config can store a token + path and produce the same absolute
    /// URL the hardcode used to produce.
    /// </summary>
    private static string ResolveLoopbackOrigin(string loopbackUrl)
    {
        var uri = new Uri(loopbackUrl);
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// Reads a bootstrap sink entry's run-state. The <c>enabled</c> boolean carries
    /// Live/Disabled through the bootstrap; absent reads as enabled so bootstrap
    /// files written before this field existed still wire their sinks.
    /// </summary>
    private static bool IsEnabled(JsonElement sink)
    {
        if (sink.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        // Authoritative: a sink is WIRED iff its tri-state runState is "live" (Echo G1.5 +
        // S3). "test" and "disabled" are present-but-not-emitting. Prefer runState; fall
        // back to the legacy enabled bool for pre-runState bootstrap files (true => wired).
        // Absent both reads as enabled (back-compat with the earliest bootstrap files).
        if (sink.TryGetProperty("runState", out var runState) && runState.ValueKind == JsonValueKind.String)
        {
            return string.Equals(runState.GetString(), "live", StringComparison.OrdinalIgnoreCase);
        }
        if (sink.TryGetProperty("enabled", out var enabled)
            && (enabled.ValueKind == JsonValueKind.True || enabled.ValueKind == JsonValueKind.False))
        {
            return enabled.GetBoolean();
        }
        return true;
    }

    /// <summary>
    /// True when the bootstrap carries a console sink entry the operator has
    /// EXPLICITLY disabled (<c>enabled: false</c>). The console floor in
    /// <see cref="Build"/> yields to this so a deliberate silence is honored. A
    /// bootstrap with no console entry (or one left enabled) keeps the floor — the
    /// demo's default-on console output is preserved.
    /// </summary>
    /// <remarks>
    /// Console gets recognized by EITHER its bootstrap kind (<c>herald.console</c> /
    /// the OSS <c>console</c> kind) OR by the well-known instance name <c>"console"</c>.
    /// The stored kind is now reliably the catalog kind (see the sink-kind vocabulary:
    /// catalog kind on the wire, provider class internal-only), so the kind check alone
    /// suffices for any sink that came through the instance store. The name fallback is
    /// kept as a cheap safety net for hand-edited bootstrap files that name a console
    /// sink without the canonical kind; it costs one string compare and removes a way
    /// for a deliberate console-disable to be silently re-enabled by the floor.
    /// </remarks>
    private static bool IsConsoleExplicitlyDisabled(PipelineBootstrap bootstrap)
    {
        if (bootstrap.Sinks is not { ValueKind: JsonValueKind.Array } sinks)
        {
            return false;
        }

        foreach (var sink in sinks.EnumerateArray())
        {
            if (IsConsoleSink(sink) && !IsEnabled(sink))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when a bootstrap sink entry denotes the console sink — by catalog/OSS kind
    /// or by the well-known <c>"console"</c> name. See
    /// <see cref="IsConsoleExplicitlyDisabled"/> for why the name fallback is needed.
    /// </summary>
    private static bool IsConsoleSink(JsonElement sink)
    {
        var kind = ReadString(sink, "kind");
        var name = ReadString(sink, "name");
        return string.Equals(kind, "herald.console", StringComparison.Ordinal)
               || string.Equals(kind, KnownSinkKinds.Console, StringComparison.Ordinal)
               || string.Equals(name, "console", StringComparison.OrdinalIgnoreCase);
    }

    // --- Loggers ----------------------------------------------------------

    /// <summary>
    /// Applies every logger entry the bootstrap can express. Today that is the
    /// FlightRecorder; other kinds are logged-and-skipped because the
    /// <see cref="LoggerEntry"/> shape carries only FR fields. Iterating the
    /// whole array (rather than FirstOrDefault) means a future kind lands by
    /// adding a case, not by rewriting the loop.
    /// </summary>
    private static void ApplyLoggers(QuickLogBuilder builder, PipelineBootstrap bootstrap, ILogger logger)
    {
        foreach (var entry in bootstrap.Loggers)
        {
            ApplyOneLogger(builder, entry, logger);
        }
    }

    private static void ApplyOneLogger(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        switch (entry.Kind)
        {
            case LoggerKinds.FlightRecorder:
                ApplyFlightRecorder(builder, entry);
                return;
            case LoggerKinds.FanOut:
                // Fan-out is structural — the sinks already create the SafeCompositeLogger.
                // This loggers[] entry is a chain-view marker only, never a wiring instruction.
                return;
            case LoggerKinds.Filtering:
                // Filtering is strategy-implicit (always in the chain), but its operator-
                // tunable config rides a loggers[] config-only entry. Apply it here.
                ApplyFilteringConfig(builder, entry, logger);
                return;
            case LoggerKinds.Async:
                // Async-queue config (capacity + drop strategy) rides the same generic
                // config bag. Mirrors ApplyFilteringConfig.
                ApplyAsyncConfig(builder, entry, logger);
                return;
            case LoggerKinds.Batching:
                // Batching config (max batch size + max delay) rides the config bag.
                ApplyBatchingConfig(builder, entry, logger);
                return;
            case LoggerKinds.Rendering:
                // Rendering's only knob is the deferred-rendering toggle.
                ApplyRenderingConfig(builder, entry, logger);
                return;
            case LoggerKinds.EventProcessing:
                // "Reshape Each Event" — redaction rules ride the config bag and wire
                // the Community-tier CompiledRedactionProcessor.
                ApplyEventProcessingConfig(builder, entry, logger);
                return;
            default:
                logger.LogDebug(
                    "Bootstrap logger kind '{Kind}' has no live-pipeline mapping; skipping.", entry.Kind);
                return;
        }
    }

    /// <summary>
    /// Applies the FilteringLogger's operator-tunable config from its
    /// <see cref="LoggerEntry.Config"/> bag. The FIRST consumer of the generic
    /// per-logger-config seam.
    /// <para>
    /// <b>Sampling</b> wires through the real Core <c>WithSampling(rate)</c> when
    /// <c>enableSampling</c> is true — a genuine SamplingFilter, not a stub.
    /// </para>
    /// <para>
    /// <b>Throttling + adaptive</b> are PERSISTED in the config bag (so they round-trip)
    /// but NOT applied: Herald.OSS exposes no public QuickLogBuilder method for them
    /// (ThrottlingFilter / CompositeSamplingFilter have no <c>WithThrottling</c> /
    /// <c>WithAdaptiveSampling</c> entry point), and the builder holds a SINGLE sampling-
    /// filter slot, so sampling and throttling cannot coexist through the public API
    /// today. Applying them needs a Core seam (a multi-filter builder method); per the
    /// avoid-Core-edits constraint this vertical wires sampling for real and leaves
    /// throttling/adaptive as persisted-not-yet-applied. Flagged in the report.
    /// </para>
    /// </summary>
    private static void ApplyFilteringConfig(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        if (entry.Config is not { ValueKind: JsonValueKind.Object } config)
        {
            return;
        }

        // The three filter modes COMPOSE now (Herald.OSS multi-filter seam): each
        // WithXxx appends a rule into one CompositeSamplingFilter. The Level Filtering
        // step's full config family applies end-to-end.
        if (ReadBool(config, "enableSampling") && ReadInt(config, "sampleRate") is { } rate && rate > 0)
        {
            builder.WithSampling(rate);
            logger.LogInformation("Filtering: sampling enabled (1 in {Rate}).", rate);
        }

        if (ReadBool(config, "enableThrottling") && ReadInt(config, "maxEventsPerWindow") is { } cap && cap > 0)
        {
            // The Core throttle window is one second; the SPA's windowDurationMs is
            // informational for now (Core WithThrottling fixes the window at 1s). Cap is
            // events-per-second. windowDurationMs is persisted + round-trips for when a
            // windowed-throttle Core overload lands.
            builder.WithThrottling(cap);
            logger.LogInformation("Filtering: throttling enabled (max {Cap}/window).", cap);
        }

        if (ReadBool(config, "enableAdaptiveSampling")
            && ReadInt(config, "normalSampleRate") is { } normal && normal > 0
            && ReadInt(config, "errorThreshold") is { } threshold && threshold > 0)
        {
            builder.WithAdaptiveSampling(normalSampleRate: normal, errorThreshold: threshold);
            logger.LogInformation(
                "Filtering: adaptive sampling enabled (normal 1 in {Normal}, error threshold {Threshold}).",
                normal, threshold);
        }
    }

    /// <summary>
    /// Applies the async-queue step's operator-tunable config from its
    /// <see cref="LoggerEntry.Config"/> bag. Mirrors <see cref="ApplyFilteringConfig"/>:
    /// read the bag, call the real Core <c>WithAsyncLogging(capacity, dropStrategy)</c>.
    /// <para>
    /// The config schema (see <c>AsyncLogger.DefaultSchema</c>) carries <c>capacity</c> (int)
    /// and <c>dropStrategy</c> (choice: <c>drop_write</c> | <c>wait</c>). A missing capacity
    /// or drop strategy lets the Core default hold — <c>WithAsyncLogging</c>'s own optional
    /// parameters supply <c>1024</c> and <c>drop_write</c>. An invalid (non-positive) capacity
    /// is treated as absent so the Core default applies rather than faulting the build.
    /// </para>
    /// </summary>
    private static void ApplyAsyncConfig(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        if (entry.Config is not { ValueKind: JsonValueKind.Object } config)
        {
            return;
        }

        // Pass each knob only when present + valid; otherwise let WithAsyncLogging's optional
        // parameter default hold. The drop strategy is a verbatim wire value (drop_write / wait)
        // that Core resolves at queue-construction; an empty string falls back to the default.
        var capacity = ReadInt(config, "capacity") is { } c && c > 0 ? c : PipelineDefaults.AsyncCapacity;
        var dropStrategy = ReadString(config, "dropStrategy");

        builder.WithAsyncLogging(
            capacity: capacity,
            dropStrategy: string.IsNullOrWhiteSpace(dropStrategy)
                ? KnownDropStrategies.DropWrite
                : dropStrategy);
        logger.LogInformation(
            "Async: enabled (capacity {Capacity}, drop strategy {DropStrategy}).",
            capacity, dropStrategy ?? KnownDropStrategies.DropWrite);
    }

    /// <summary>
    /// Applies the batching step's operator-tunable config from its
    /// <see cref="LoggerEntry.Config"/> bag. Mirrors <see cref="ApplyFilteringConfig"/>:
    /// read the bag, call the real Core <c>WithBatching(maxBatchSize, maxBatchDelayMs)</c>.
    /// <para>
    /// Fields <c>maxBatchSize</c> (int) and <c>maxBatchDelayMs</c> (int) ride the bag. A
    /// missing or non-positive value lets the Core default hold (32 / 1000 ms). Batching has
    /// no per-step schema in the OSS <c>ComponentSchemaKindRegistry</c> yet — the catalog
    /// renders it with empty config fields — but the kind-agnostic config bag round-trips
    /// whatever the SPA sends, so the apply path is correct regardless. The missing catalog
    /// schema is flagged in the report as a separate UI-surface gap.
    /// </para>
    /// </summary>
    private static void ApplyBatchingConfig(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        if (entry.Config is not { ValueKind: JsonValueKind.Object } config)
        {
            return;
        }

        var maxBatchSize = ReadInt(config, "maxBatchSize") is { } size && size > 0 ? size : PipelineDefaults.BatchSize;
        var maxBatchDelayMs = ReadInt(config, "maxBatchDelayMs") is { } delay && delay > 0 ? delay : PipelineDefaults.BatchDelayMs;

        builder.WithBatching(maxBatchSize: maxBatchSize, maxBatchDelayMs: maxBatchDelayMs);
        logger.LogInformation(
            "Batching: enabled (max batch size {Size}, max delay {Delay}ms).",
            maxBatchSize, maxBatchDelayMs);
    }

    /// <summary>
    /// Applies the rendering step's config from its <see cref="LoggerEntry.Config"/> bag.
    /// The only knob is the deferred-rendering toggle, applied via the real Core
    /// <c>WithDeferredRendering()</c> (a no-argument enable). The bag accepts either
    /// <c>deferRendering</c> or <c>enableDeferredRendering</c> as the boolean; absent/false
    /// leaves rendering inline (the Core default). Like batching, rendering has no per-step
    /// schema in the OSS registry yet; the config bag still round-trips the toggle.
    /// </summary>
    private static void ApplyRenderingConfig(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        if (entry.Config is not { ValueKind: JsonValueKind.Object } config)
        {
            return;
        }

        if (ReadBool(config, "deferRendering") || ReadBool(config, "enableDeferredRendering"))
        {
            builder.WithDeferredRendering();
            logger.LogInformation("Rendering: deferred rendering enabled.");
        }
    }

    /// <summary>
    /// Applies the "Reshape Each Event" step's redaction config from its
    /// <see cref="LoggerEntry.Config"/> bag. Wires the rules onto the builder via the
    /// Community-tier <c>WithCompiledRedaction</c> seam so any template-logger call (the
    /// kernel / factory hot path) redacts in-pipeline.
    /// <para>
    /// <b>Drain caveat.</b> The DemoApp drain feeds PRE-BUILT events
    /// (<c>logger.Log(LogEvent)</c>), which bypass both the kernel transforms and the
    /// event-factory, so this in-pipeline processor never sees them. <see cref="DrainRedactor"/>
    /// applies the SAME rules at drain time to close that gap — the
    /// <see cref="RedactionConfig"/> parser is the single source of truth both consume.
    /// See <see cref="DrainRedactor"/> for the honesty rationale (it mirrors how
    /// <see cref="DrainEnricher"/> runs enrichers on prebuilt events).
    /// </para>
    /// <para>
    /// <b>Config shape</b> (see <see cref="RedactionConfig"/>): a <c>rules</c> array, each
    /// entry naming a property <c>field</c> + a <c>mode</c> (<c>remove</c> | <c>mask</c> |
    /// <c>hash</c>), with optional <c>maskChar</c> / <c>visibleChars</c> / <c>patternKind</c>.
    /// A bag with no usable rule wires no processor — the step stays dormant.
    /// </para>
    /// </summary>
    private static void ApplyEventProcessingConfig(QuickLogBuilder builder, LoggerEntry entry, ILogger logger)
    {
        var rules = RedactionConfig.ParseRules(entry.Config, logger);
        if (rules.Count == 0)
        {
            return;
        }

        var array = new CompiledRedactionRule[rules.Count];
        for (var i = 0; i < rules.Count; i++)
        {
            array[i] = rules[i];
        }
        builder.WithCompiledRedaction(array);
        logger.LogInformation("Event processing: redaction enabled ({Count} rule(s)).", rules.Count);
    }

    private static bool ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
        && v.GetBoolean();

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    /// <summary>
    /// Wires the flight-recorder decorator when the entry is armed. Disarmed
    /// entries are skipped per the memory rule: presence in the bootstrap keeps
    /// the SPA button visible across a toggle cycle, not to wire the decorator.
    /// </summary>
    private static void ApplyFlightRecorder(QuickLogBuilder builder, LoggerEntry entry)
    {
        if (!entry.Enabled)
        {
            return;
        }

        // WithFlightRecorder(int bufferSize = 200, string? minLevel = null, string? triggerLevel = null).
        // Pass the stored buffer when present so an operator's Pro-tier
        // customisation survives a rebuild; otherwise let the builder default
        // (200) hold.
        //
        // The bootstrap stores the FR floor as a level NAME ("Verbose"); the builder's
        // level registry resolves by KEY ("verbose"). Translate with NameToKey, the SAME
        // bridge ApplyMinimumLevel uses, or Build() throws KeyNotFoundException when the
        // floor names a real level. NameToKey passes unknown names through verbatim, so a
        // custom operator level still resolves once WithCustomLevel registered it.
        builder.WithFlightRecorder(
            bufferSize: entry.BufferSize ?? 200,
            minLevel: string.IsNullOrWhiteSpace(entry.MinimumLevel) ? null : NameToKey(entry.MinimumLevel),
            triggerLevel: string.IsNullOrWhiteSpace(entry.TriggerLevel) ? null : NameToKey(entry.TriggerLevel));
    }

    // --- Enrichers --------------------------------------------------------

    /// <summary>
    /// Adds the reconstructed enricher instances to the builder's EnricherSet so the
    /// factory hot path runs them. The instances were reconstructed once in
    /// <see cref="BuildWithEnrichers"/> (unknown/missing-config kinds already skipped),
    /// and the SAME instances are handed to the drain — one reconstruction, two consumers.
    /// Each enricher is registered under its class name, matching the bootstrap
    /// enrichers[] identity.
    /// </summary>
    private static void ApplyEnrichers(
        QuickLogBuilder builder, PipelineBootstrap bootstrap, IReadOnlyList<ILogEnricher> enrichers)
    {
        _ = bootstrap; // identity already consumed during reconstruction
        foreach (var enricher in enrichers)
        {
            builder.Enrichers.Add(enricher.GetType().Name, enricher);
        }
    }

    // --- Levels -----------------------------------------------------------

    private static void ApplyLevels(QuickLogBuilder builder, PipelineBootstrap bootstrap)
    {
        if (bootstrap.Levels.Count == 0) return;

        // Bootstrap stores level NAMES (e.g. "Information", "Warning") which
        // are what the SPA reads off the wire via levelsByName[log.level].
        // Herald.OSS identifies levels by KEY (e.g. "info", "warn") and has
        // its own DisplayName ("Info", "Warn"). To make the pipeline emit
        // the bootstrap NAME on the wire, we register each bootstrap level
        // as a "custom" level whose key is the lowercased name and whose
        // DisplayName is the bootstrap name verbatim. WithCustomLevel replaces
        // any existing same-key entry, so the built-ins get their DisplayName
        // overridden with the bootstrap shape. Then WithLevelOrder pins the rank.
        //
        // RANK DIRECTION (the bug this reversal fixes): Herald derives a level's
        // rank from its INDEX in the registry, and LevelFilter.IsAtOrAbove treats
        // higher rank as MORE severe (candidateRank >= minRank). Herald's canonical
        // order is least-severe-first (Trace=0 .. Error=4). But the bootstrap
        // levels[] array is the SPA's DISPLAY order, most-severe-first
        // ("Fatal","Error",...,"Verbose") = priority 1..N descending. Feeding that
        // order straight to WithLevelOrder assigned Fatal=rank 0 .. Verbose=rank 5,
        // which INVERTS the filter: min=Error (rank 1) then admitted everything with
        // rank >= 1 (Warning/Info/Debug/Verbose) instead of dropping them.
        //
        // Fix: register least-severe-first by REVERSING the display array before
        // WithLevelOrder, so registry rank matches Herald's ascending-severity
        // convention. The SPA priority numbers (1=Fatal) and the wire NAMES are
        // unaffected (they come from the bootstrap array + per-event level), and
        // WithMinimumLevel resolves by KEY so it picks up the now-correct rank.
        var orderedLeastSevereFirst = new string[bootstrap.Levels.Count];
        for (var i = 0; i < bootstrap.Levels.Count; i++)
        {
            // Reverse: last display entry (most verbose) becomes rank 0.
            orderedLeastSevereFirst[i] = bootstrap.Levels[bootstrap.Levels.Count - 1 - i];
        }

        var keys = new string[orderedLeastSevereFirst.Length];
        for (var i = 0; i < orderedLeastSevereFirst.Length; i++)
        {
            var name = orderedLeastSevereFirst[i];
            var key = NameToKey(name);
            builder.WithCustomLevel(key, name);
            keys[i] = key;
        }
        builder.WithLevelOrder(keys);
    }

    private static void ApplyMinimumLevel(QuickLogBuilder builder, PipelineBootstrap bootstrap)
    {
        if (string.IsNullOrWhiteSpace(bootstrap.MinimumLevel)) return;
        builder.WithMinimumLevel(NameToKey(bootstrap.MinimumLevel));
    }

    /// <summary>
    /// Translates a bootstrap level NAME (e.g. "Information") to the matching
    /// Herald.OSS canonical level KEY (e.g. "Info"). Unknown names pass through
    /// verbatim so custom operator-created levels travel intact.
    /// </summary>
    /// <remarks>
    /// This translator is a bridge-only concern: the SPA + bootstrap surfaces
    /// use display-name-style identifiers (per the existing FakeServer seeds);
    /// Herald.OSS uses short keys. The orchestrator round that consolidates
    /// the wire contract may move the seed bootstrap to keys directly, at
    /// which point this map collapses to an identity function.
    /// </remarks>
    internal static string NameToKey(string name) => name.ToLowerInvariant() switch
    {
        "fatal" or "critical" => "fatal",
        "error" => "error",
        "warning" or "warn" => "warn",
        "information" or "info" => "info",
        "debug" => "debug",
        "trace" or "verbose" => "trace",
        _ => name,
    };

    // --- JSON helpers -----------------------------------------------------

    /// <summary>Reads a top-level string property; null when absent or not a string.</summary>
    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Reads a string from the sink entry's nested <c>config</c> object. The
    /// bootstrap sink shape is <c>{ kind, name, config: { ... } }</c>; the config
    /// holds per-kind fields like the http sink's <c>url</c>.
    /// </summary>
    private static string? ReadConfigString(JsonElement sink, string property)
    {
        if (sink.ValueKind == JsonValueKind.Object
            && sink.TryGetProperty("config", out var config)
            && config.ValueKind == JsonValueKind.Object)
        {
            return ReadString(config, property);
        }
        return null;
    }
}
