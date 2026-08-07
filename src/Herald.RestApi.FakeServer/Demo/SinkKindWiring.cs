using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Herald.Sinks.HttpJson.Providers;
using Herald.Sinks.Loki.Providers;
using MMP.Herald.Quick;
using MMP.Herald.Routing;
using MMP.Herald.Services;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Everything <see cref="PipelineBootstrapToBuilder"/> needs to wire ONE sink kind:
/// the catalog kind keys it answers to, an optional on-demand provider registration,
/// and the builder declaration that adds the sink. One entry per kind. Adding the
/// next sink (of the 86 in the catalog) is adding one entry to
/// <see cref="SinkKindRegistry"/> — not a new arm in a hand-written switch.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a registry, not a switch.</b> The ingest side already dispatches by a
/// <c>Dictionary&lt;IngestFormat, ILogFormatDecoder&gt;</c> (see
/// <c>IngestDispatcher.BuildDecoderTable</c>); the sink side had the inverse shape —
/// a five-arm <c>switch (kind)</c> that does not scale to the catalog. This registry
/// is the matching seam: each kind owns its wiring, the dispatch is a dictionary
/// lookup, and an unknown kind falls through to the same graceful <c>Unmapped</c>
/// degrade the switch's <c>default:</c> arm produced.
/// </para>
/// <para>
/// <b>Console is deliberately NOT here.</b> The console sink is the always-on floor
/// with its own explicit-disable semantics and a single-sink-mode special case
/// (<c>allowConsole</c>). That logic lives in <see cref="PipelineBootstrapToBuilder"/>
/// where the floor is wired; folding it into a uniform table entry would hide the
/// floor's special role. The registry owns the destination sinks an operator adds —
/// not the floor the demo guarantees.
/// </para>
/// </remarks>
internal sealed record SinkKindWiring(
    string KindKey,
    IReadOnlyList<string> CatalogAliases,
    SinkProviderRegistration? RegisterProvider,
    SinkDeclaration Declare);

/// <summary>
/// Registers a kind's provider on the builder, guarded so a missing assembly
/// degrades THAT sink (recorded as <see cref="SinkSkipReason.ProviderUnavailable"/>)
/// instead of faulting the whole build. Mirrors the original
/// <c>TryRegisterHttpJsonProvider</c> posture: catch only the assembly-load family,
/// let a genuine bug in a present provider surface.
/// </summary>
/// <returns>
/// True when the provider registered (or was already built into Core and needs no
/// registration); false when its assembly could not load — the declaration is then
/// skipped and the caller records the degrade.
/// </returns>
internal delegate bool SinkProviderRegistration(
    QuickLogBuilder builder, string sinkName, ILogger logger, List<SkippedSink> skipped);

/// <summary>
/// Adds the sink to the builder from its bootstrap config. <paramref name="readConfig"/>
/// reads a string field from the entry's nested <c>config</c> object; the declaration
/// owns translating those fields into the matching builder call.
/// </summary>
internal delegate void SinkDeclaration(
    QuickLogBuilder builder,
    string? name,
    Func<string, string?> readConfig,
    string loopbackOrigin,
    ILogger logger);

/// <summary>
/// The kind-keyed table of sink wirings. Built once and shared (the entries are
/// stateless), it is the single composition point for every destination sink the
/// live pipeline can wire. Lookup is by catalog kind OR canonical kind key, so the
/// SPA's <c>herald.json-file</c> and the OSS <c>json_file</c> both resolve to one entry.
/// </summary>
internal static class SinkKindRegistry
{
    // Loopback fallback path used when an http_json sink config omits its url —
    // keeps the live feed alive on a config that forgot the field.
    private const string LoopbackSsePath = "/api/logs/sse-publish";

    private static readonly IReadOnlyList<SinkKindWiring> Wirings = BuildWirings();

    // Catalog-kind / canonical-kind -> wiring. Both identities map to the same entry
    // so the lookup never has to know which vocabulary the bootstrap used.
    private static readonly IReadOnlyDictionary<string, SinkKindWiring> ByKind = IndexByKind(Wirings);

    /// <summary>
    /// Resolves the wiring for a bootstrap sink <paramref name="kind"/>, or null when
    /// no kind owns it (the caller degrades it to <see cref="SinkSkipReason.Unmapped"/>,
    /// exactly as the old switch's <c>default:</c> arm did).
    /// </summary>
    public static SinkKindWiring? Resolve(string kind) =>
        ByKind.TryGetValue(kind, out var wiring) ? wiring : null;

    /// <summary>
    /// True when the bootstrap wires at least one LIVE sink of <paramref name="kind"/>.
    /// Used by the build to decide whether an on-demand provider must be registered —
    /// registering only when a kind is actually wired keeps a console-only pipeline
    /// from dragging in an optional sink assembly.
    /// </summary>
    public static bool IsKnownKind(string kind) => ByKind.ContainsKey(kind);

    private static IReadOnlyList<SinkKindWiring> BuildWirings() => new[]
    {
        // http_json — the DemoApp live-feed loopback sink. Provider registered on
        // demand (guarded); url resolves the loopback token, falling back to the
        // SSE endpoint so a config that forgot the url still feeds the live view.
        new SinkKindWiring(
            KindKey: HttpJsonSinkProvider.KindKey,
            CatalogAliases: Array.Empty<string>(),
            RegisterProvider: RegisterHttpJson,
            Declare: DeclareHttpJson),

        // loki — Grafana Loki push sink. Provider registered on demand (guarded);
        // endpoint rides the network-sink Uri slot, which LokiSinkRuntimeConfig reads
        // as the endpoint. bearer_token is a documented follow-up: the network-sink
        // declaration path carries no property bag / Alias slot, so a Grafana Cloud
        // token cannot ride today. Endpoint-only is fully functional against a
        // self-hosted Loki (the local loki-stack) where no auth is required.
        new SinkKindWiring(
            KindKey: LokiLogSinkProvider.KindKey,
            CatalogAliases: new[] { "herald.loki" },
            RegisterProvider: RegisterLoki,
            Declare: DeclareLoki),

        // json_file / text_file — providers are built into Core's registry, so no
        // on-demand registration is needed; only the declaration differs (default file).
        new SinkKindWiring(
            KindKey: KnownSinkKinds.JsonFile,
            CatalogAliases: new[] { "herald.json-file" },
            RegisterProvider: null,
            Declare: DeclareJsonFile),

        new SinkKindWiring(
            KindKey: KnownSinkKinds.TextFile,
            CatalogAliases: new[] { "herald.text-file" },
            RegisterProvider: null,
            Declare: DeclareTextFile),

        // otlp_json — OpenTelemetry JSON. Provider comes from the OTLP sink package's
        // auto-registration when present; the declaration just adds the network sink.
        new SinkKindWiring(
            KindKey: KnownSinkKinds.OtlpJson,
            CatalogAliases: new[] { "herald.otlp" },
            RegisterProvider: null,
            Declare: DeclareOtlp),
    };

    private static IReadOnlyDictionary<string, SinkKindWiring> IndexByKind(
        IReadOnlyList<SinkKindWiring> wirings)
    {
        var table = new Dictionary<string, SinkKindWiring>(StringComparer.Ordinal);
        foreach (var wiring in wirings)
        {
            table[wiring.KindKey] = wiring;
            foreach (var alias in wiring.CatalogAliases)
            {
                table[alias] = wiring;
            }
        }
        return table;
    }

    // --- Provider registrations (guarded, on demand) ----------------------

    private static bool RegisterHttpJson(
        QuickLogBuilder builder, string sinkName, ILogger logger, List<SkippedSink> skipped) =>
        TryRegister(
            builder, sinkName, logger, skipped,
            HttpJsonSinkProvider.KindKey, static () => new HttpJsonSinkProvider());

    private static bool RegisterLoki(
        QuickLogBuilder builder, string sinkName, ILogger logger, List<SkippedSink> skipped) =>
        TryRegister(
            builder, sinkName, logger, skipped,
            LokiLogSinkProvider.KindKey, static () => new LokiLogSinkProvider());

    /// <summary>
    /// Registers a provider produced by <paramref name="create"/> on the builder, catching
    /// only the assembly-load family so a missing optional sink package degrades that one
    /// sink instead of faulting the build. Returns false (and records the degrade) when the
    /// assembly is unavailable; the caller then skips the declaration.
    /// </summary>
    private static bool TryRegister(
        QuickLogBuilder builder, string sinkName, ILogger logger, List<SkippedSink> skipped,
        string kindKey, Func<ILogSinkProvider> create)
    {
        try
        {
            builder.WithCustomSinkProvider(create());
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or TypeLoadException or BadImageFormatException)
        {
            // The provider assembly is unavailable. Degrade THIS sink, not the pipeline:
            // record it so the host health surface + GET /sinks can show "unavailable",
            // and let the build continue so console + any other buildable sink still flow.
            logger.LogWarning(ex,
                "Sink provider for kind '{Kind}' could not be loaded; sink '{Name}' degrades to unavailable. " +
                "The pipeline keeps running with the sinks it can build.", kindKey, sinkName);
            skipped.Add(new SkippedSink(kindKey, sinkName, SinkSkipReason.ProviderUnavailable, ex.Message));
            return false;
        }
    }

    // --- Declarations -----------------------------------------------------

    private static void DeclareHttpJson(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig, string loopbackOrigin, ILogger logger)
    {
        var url = readConfig("url");
        var resolved = string.IsNullOrWhiteSpace(url)
            ? loopbackOrigin + LoopbackSsePath
            : url.Replace(LoopbackUrlState.Token, loopbackOrigin, StringComparison.Ordinal);

        // The OSS QuickLogBuilder sink calls key on kind, not name — the name is an
        // SPA-visible label that does not affect the wired sink. Logged at Information
        // so an operator can confirm the sink wired (didn't hit the default-skip).
        logger.LogInformation("Wired sink '{Name}' (http_json) -> {Url}.", name ?? "http_json", resolved);
        builder.WithHttpJsonSink(resolved);
    }

    private static void DeclareLoki(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig, string loopbackOrigin, ILogger logger)
    {
        _ = loopbackOrigin; // loki is an external destination; no loopback substitution
        var endpoint = readConfig("endpoint") ?? readConfig("url");
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            // No endpoint to push to. Skip the declaration so the build does not hand the
            // provider an empty endpoint (the provider would throw at CreateSink). The
            // missing-endpoint case is an operator config gap, not a degrade — logged so
            // it is visible, and the other sinks keep flowing.
            logger.LogWarning("Loki sink '{Name}' has no endpoint; skipping.", name ?? "loki");
            return;
        }

        // endpoint rides the network-sink Uri slot. LokiSinkRuntimeConfig.From reads
        // definition.Uri as the endpoint when the property bag has none, so the provider
        // instantiates a live LokiLogSink that pushes to {endpoint}/loki/api/v1/push.
        logger.LogInformation("Wired sink '{Name}' (loki) -> {Endpoint}.", name ?? "loki", endpoint);
        builder.WithNetworkSink(LokiLogSinkProvider.KindKey, endpoint);
    }

    private static void DeclareJsonFile(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig, string loopbackOrigin, ILogger logger) =>
        DeclareFile(builder, name, readConfig, KnownSinkKinds.JsonFile, "app.ndjson", logger);

    private static void DeclareTextFile(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig, string loopbackOrigin, ILogger logger) =>
        DeclareFile(builder, name, readConfig, KnownSinkKinds.TextFile, "app.log", logger);

    private static void DeclareFile(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig,
        string ossKind, string defaultFile, ILogger logger)
    {
        var path = readConfig("path");
        var resolvedPath = string.IsNullOrWhiteSpace(path) ? defaultFile : path;

        // WithFileSink(path, kind): the second positional string is the explicit OSS file
        // kind (json_file / text_file). This is the one place the catalog-kind -> OSS-kind
        // translation turns into a builder call; the wiring entry already carried the OSS kind.
        logger.LogInformation("Wired sink '{Name}' ({OssKind}) -> {Path}.", name ?? ossKind, ossKind, resolvedPath);
        builder.WithFileSink(resolvedPath, ossKind);
    }

    private static void DeclareOtlp(
        QuickLogBuilder builder, string? name, Func<string, string?> readConfig, string loopbackOrigin, ILogger logger)
    {
        _ = loopbackOrigin;
        var endpoint = readConfig("endpoint") ?? readConfig("url");
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            logger.LogWarning("OTLP sink '{Name}' has no endpoint; skipping.", name ?? "otlp_json");
            return;
        }
        logger.LogInformation("Wired sink '{Name}' (otlp_json) -> {Endpoint}.", name ?? "otlp_json", endpoint);
        builder.WithOtlpJsonSink(endpoint);
    }
}
