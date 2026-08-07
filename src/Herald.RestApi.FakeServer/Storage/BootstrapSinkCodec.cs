using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// The ONE sink &lt;-&gt; bootstrap crossing. Per the ratified rule
/// (feedback_json_is_source_of_truth + project_pipeline_json_bootstrap_chrome_split):
/// <c>bootstrap.sinks[]</c> is AUTHORITATIVE for what the pipeline wires; the instance
/// store and the SPA display are READ-MODELS derived from it.
/// </summary>
/// <remarks>
/// <para>
/// This codec collapses the two divergent writers that caused the bug:
/// <c>AppendSinkToBootstrap</c> (wrote <c>{kind,name,enabled:false}</c>, no config) and
/// <c>SinksToJsonElement</c> (wrote config). They disagreed on shape; three structures
/// pretended to own the list with no reconciliation. Now every crossing — seed, GET, add,
/// update, delete — goes through <see cref="ToBootstrap"/> / <see cref="FromBootstrap"/>,
/// so one literal in produces every view out and day-zero divergence is structurally
/// impossible.
/// </para>
/// <para>
/// <b>Wire shape</b> (one bootstrap sink object):
/// <code>
/// { "kind": "...", "name": "...", "runState": "live|test|disabled",
///   "enabled": bool,            // DERIVED from runState (live =&gt; true); kept so the
///                               // existing PipelineBootstrapToBuilder.IsEnabled reader
///                               // is unchanged. runState is authoritative.
///   "config": { ... },          // editable fields, flat by id
///   "nameLabelId": null,        // RESERVED (S4): named-sinks (1..N of a kind). null today.
///   "tenantId": null }          // RESERVED (S4): tenant-scoped sinks. null today.
/// </code>
/// </para>
/// <para>
/// <b>Tri-state runState (S3).</b> The bootstrap carries <c>runState</c>, not just a lossy
/// <c>enabled:bool</c>, so TEST is distinguishable from DISABLED and the TEST-&gt;Live
/// hot-swap lifecycle survives a rebuild. Per Echo G1.5 only <c>live</c> is WIRED; <c>test</c>
/// and <c>disabled</c> are present-but-not-emitting. <see cref="Normalize"/> hoists a legacy
/// <c>enabled:bool</c> (files written before runState existed) into the tri-state.
/// </para>
/// </remarks>
internal static class BootstrapSinkCodec
{
    /// <summary>Canonical run-states. Only <see cref="Live"/> wires the sink into the pipeline.</summary>
    public const string Live = "live";
    public const string Test = "test";
    public const string Disabled = "disabled";

    /// <summary>
    /// Projected (read-model only) run-state for a sink the operator set <see cref="Live"/>
    /// but whose provider the host cannot build (kind not loaded). NEVER persisted — the
    /// bootstrap still stores <see cref="Live"/>; this is the honest projection GET /sinks
    /// shows so a live-but-unbuildable sink reads as unavailable rather than a green "live".
    /// </summary>
    public const string Unavailable = "unavailable";

    /// <summary>Projected (read-model only) status that pairs with <see cref="Unavailable"/>.</summary>
    public const string ErroredStatus = "errored";

    /// <summary>
    /// A parsed bootstrap sink — the canonical in-memory shape both views derive from.
    /// </summary>
    public sealed record ParsedSink(
        string Kind,
        string Name,
        string RunState,
        IReadOnlyDictionary<string, object?> Config,
        string? NameLabelId,
        string? TenantId);

    /// <summary>True iff this run-state wires the sink into the live pipeline (only live).</summary>
    public static bool IsWired(string? runState) =>
        string.Equals(runState, Live, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a free-form run-state to one of the three PERSISTED canonical values
    /// (live / test / disabled). The projection-only <see cref="Unavailable"/> value maps
    /// back to <see cref="Live"/>: it represents a sink the operator set LIVE whose provider
    /// was missing at read time, so when an instance carrying that projection round-trips into
    /// persisted state we restore the operator's live INTENT — the kind may be loadable now,
    /// and silently demoting it to test would lose the operator's choice.
    /// </summary>
    public static string NormalizeRunState(string? runState) => runState?.ToLowerInvariant() switch
    {
        Live => Live,
        Unavailable => Live, // projection-only -> restore live intent on persist
        Test => Test,
        Disabled => Disabled,
        _ => Test, // unknown / null defaults to TEST (safe: not emitting until set Live)
    };

    // -- instance -> bootstrap ------------------------------------------------

    /// <summary>
    /// Projects a <see cref="SinkInstance"/> read-model down to its authoritative bootstrap
    /// form. The instance's tri-state RunState is carried verbatim; the derived enabled bool
    /// (live =&gt; true) keeps the existing builder reader working. Editable fields become the
    /// flat config map. Reserved nameLabelId/tenantId are emitted null (S4).
    /// </summary>
    public static object ToBootstrap(SinkInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var runState = NormalizeRunState(instance.RunState);
        return new
        {
            kind = instance.SinkKind,
            name = instance.Name,
            runState,
            enabled = IsWired(runState),
            config = FieldsToConfig(instance.Fields),
            nameLabelId = (string?)null,
            tenantId = (string?)null,
        };
    }

    /// <summary>
    /// Serialises an instance list into the bootstrap <c>sinks[]</c> JSON array. The ONLY
    /// place an instance set becomes the persisted sink list. Callers decide which instances
    /// to pass (the add/update/delete paths pass the full pipeline set; the wired-only
    /// projection is a caller concern via <see cref="IsWired"/>).
    /// </summary>
    public static JsonElement ToBootstrapArray(IEnumerable<SinkInstance> instances)
    {
        ArgumentNullException.ThrowIfNull(instances);
        var entries = instances.Select(ToBootstrap).ToArray();
        return JsonSerializer.SerializeToElement(entries);
    }

    // -- bootstrap -> parsed / instance --------------------------------------

    /// <summary>
    /// Parses the bootstrap <c>sinks[]</c> array into the canonical <see cref="ParsedSink"/>
    /// list. Tolerant: a non-array or missing element yields an empty list; an entry with no
    /// kind is skipped. Run-state is normalized; a legacy <c>enabled:bool</c> with no runState
    /// is hoisted (true -&gt; live, false -&gt; disabled) so old on-disk files round-trip.
    /// </summary>
    public static IReadOnlyList<ParsedSink> Parse(JsonElement? sinks)
    {
        if (sinks is not { ValueKind: JsonValueKind.Array } array)
        {
            return Array.Empty<ParsedSink>();
        }

        var result = new List<ParsedSink>();
        foreach (var element in array.EnumerateArray())
        {
            var parsed = ParseOne(element);
            if (parsed is not null) result.Add(parsed);
        }
        return result;
    }

    private static ParsedSink? ParseOne(JsonElement element)
    {
        // Tolerate a BARE STRING entry: an editor that staged "sinks":["northwind-audit"]
        // means "a sink named northwind-audit", not a wiped list. Treat the string as both
        // the name and the kind reference so the entry survives a publish round-trip instead
        // of parsing to null and dropping the sink. The authoritative shape is the object
        // form; the SPA should read + send the editable-config shape (ToEditableConfig), but
        // this keeps a bare-string draft from wiping destinations on publish.
        if (element.ValueKind == JsonValueKind.String)
        {
            var bareName = element.GetString();
            if (string.IsNullOrWhiteSpace(bareName)) return null;
            return new ParsedSink(
                Kind: bareName,
                Name: bareName,
                // A bare-string sink carries no run-state; default to TEST (not emitting)
                // so a name-only draft never silently promotes a sink to live.
                RunState: Test,
                Config: new Dictionary<string, object?>(),
                NameLabelId: null,
                TenantId: null);
        }

        if (element.ValueKind != JsonValueKind.Object) return null;
        var kind = ReadString(element, "kind");
        if (string.IsNullOrWhiteSpace(kind)) return null;

        var name = ReadString(element, "name") ?? kind;
        return new ParsedSink(
            Kind: kind,
            Name: name,
            RunState: ResolveRunState(element),
            Config: ReadConfig(element),
            NameLabelId: ReadString(element, "nameLabelId"),
            TenantId: ReadString(element, "tenantId"));
    }

    /// <summary>
    /// Resolves the tri-state run-state from a bootstrap sink object. Prefers an explicit
    /// <c>runState</c>; falls back to hoisting a legacy <c>enabled:bool</c>
    /// (true -&gt; live, false -&gt; disabled); defaults to TEST when neither is present.
    /// This is the S3 back-compat normalizer.
    /// </summary>
    private static string ResolveRunState(JsonElement element)
    {
        var explicitRunState = ReadString(element, "runState");
        if (!string.IsNullOrWhiteSpace(explicitRunState))
        {
            return NormalizeRunState(explicitRunState);
        }
        if (element.TryGetProperty("enabled", out var enabled)
            && (enabled.ValueKind is JsonValueKind.True or JsonValueKind.False))
        {
            return enabled.GetBoolean() ? Live : Disabled;
        }
        return Test;
    }

    /// <summary>
    /// Projects a parsed bootstrap sink into a <see cref="SinkInstance"/> read-model,
    /// enriching display-only fields (icon, tier, domain, summary) from the catalog when the
    /// kind is known. The instance Id is the sink NAME (stable, operator-meaningful, and what
    /// the SPA + PUT/DELETE address) — the bootstrap is name-keyed per the NAME-bound rule.
    /// This is the bootstrap-&gt;instance direction: the seed and GET both use it, so the
    /// instance view is always a pure function of the authoritative bootstrap.
    /// </summary>
    public static SinkInstance FromBootstrap(ParsedSink parsed, SinkCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(catalog);

        var entry = catalog.TryGetEntry(parsed.Kind);
        var loaded = catalog.IsLoaded(parsed.Kind);
        var displayName = entry?.DisplayName ?? parsed.Kind;

        // FINDING 2 — a sink the operator set LIVE whose provider is NOT loaded cannot emit.
        // The bootstrap still stores runState=live (the operator's intent), but the read-model
        // must tell the truth: project RunState=unavailable + Status=errored so the operator
        // sees a clearly-broken sink instead of a green "live" chip over a sink that silently
        // drops everything. A test/disabled sink with an unloaded kind is NOT errored — it is
        // not claiming to emit — so it keeps its run-state and the plain advertised status.
        var liveButUnbuildable = IsWired(parsed.RunState) && !loaded;
        var projectedRunState = liveButUnbuildable ? Unavailable : parsed.RunState;
        var projectedStatus = liveButUnbuildable
            ? ErroredStatus
            : (loaded ? "loaded" : "advertised");

        return new SinkInstance(
            Id: parsed.Name,
            Name: parsed.Name,
            Kind: "sink",
            SinkKind: parsed.Kind,
            Icon: ResolveIcon(parsed.Kind),
            Tier: entry?.MinimumEdition ?? "Community",
            RunState: projectedRunState,
            // TestMode keys on the operator's run-state, not the projection — an unavailable
            // sink was set live, so it is not a test-mode sink.
            TestMode: string.Equals(parsed.RunState, Test, StringComparison.OrdinalIgnoreCase),
            Domain: ResolveDomain(parsed.Kind),
            Scope: parsed.TenantId is null ? "global" : "tenant",
            Customised: parsed.Config.Count > 0,
            Registered: loaded,
            Status: projectedStatus,
            Summary: $"{displayName} sink",
            PerSecond: 0,
            PackageId: entry?.PackageId,
            PackageVersion: null,
            Fields: ConfigToFields(parsed.Config));
    }

    /// <summary>
    /// Projects the whole authoritative bootstrap sink list into the instance read-model.
    /// The seed and GET both call this so the instance store can never diverge from the
    /// bootstrap — one literal in (the bootstrap sinks[]), one view out.
    /// </summary>
    public static IReadOnlyList<SinkInstance> ToInstances(JsonElement? sinks, SinkCatalog catalog)
    {
        var parsed = Parse(sinks);
        var instances = new List<SinkInstance>(parsed.Count);
        foreach (var p in parsed) instances.Add(FromBootstrap(p, catalog));
        return instances;
    }

    /// <summary>
    /// Rewrites the bootstrap sinks[] to the canonical shape (runState present, legacy
    /// enabled hoisted, reserved fields emitted). Idempotent. Lets a read path normalize a
    /// legacy on-disk file without a separate migration step.
    /// </summary>
    public static JsonElement? Normalize(JsonElement? sinks)
    {
        if (sinks is not { ValueKind: JsonValueKind.Array }) return sinks;
        var parsed = Parse(sinks);
        var entries = parsed.Select(static p => (object)new
        {
            kind = p.Kind,
            name = p.Name,
            runState = p.RunState,
            enabled = IsWired(p.RunState),
            config = p.Config,
            nameLabelId = p.NameLabelId,
            tenantId = p.TenantId,
        }).ToArray();
        return JsonSerializer.SerializeToElement(entries);
    }

    // -- editable-config round-trip (D3) -------------------------------------

    /// <summary>
    /// Projects the authoritative bootstrap <c>sinks[]</c> into the SYMMETRIC editable-config
    /// shape the SPA reads to edit and sends back verbatim. The editable shape is the
    /// round-trippable subset of the bootstrap object: <c>kind / name / runState / config</c>.
    /// Reading this and sending it straight back through <see cref="ApplyEditableConfig"/> is
    /// an identity round-trip — no kind is lost, no run-state is silently demoted, no config is
    /// dropped. This is the contract that fixes the "edit sinks → wiped to empty" defect: the
    /// SPA no longer sends bare strings, so the codec never has to guess what a name-only entry
    /// meant.
    /// </summary>
    public static IReadOnlyList<EditableSink> ToEditableConfig(JsonElement? sinks)
    {
        var parsed = Parse(sinks);
        var editable = new List<EditableSink>(parsed.Count);
        foreach (var p in parsed)
        {
            editable.Add(new EditableSink(
                Kind: p.Kind,
                Name: p.Name,
                RunState: NormalizeRunState(p.RunState),
                Config: p.Config));
        }
        return editable;
    }

    /// <summary>
    /// Reads an edited editable-config list back into the authoritative bootstrap <c>sinks[]</c>
    /// JSON array. The inverse of <see cref="ToEditableConfig"/>; together they form the
    /// symmetric round-trip the publish path applies so editing sinks RESTORES them rather than
    /// wiping them. An entry with no kind is skipped (it carries nothing to wire); run-state is
    /// normalized so an unknown value defaults to TEST rather than silently going live.
    /// </summary>
    public static JsonElement ApplyEditableConfig(IEnumerable<EditableSink> editable)
    {
        ArgumentNullException.ThrowIfNull(editable);
        var entries = new List<object>();
        foreach (var sink in editable)
        {
            if (sink is null || string.IsNullOrWhiteSpace(sink.Kind)) continue;
            var runState = NormalizeRunState(sink.RunState);
            entries.Add(new
            {
                kind = sink.Kind,
                name = string.IsNullOrWhiteSpace(sink.Name) ? sink.Kind : sink.Name,
                runState,
                enabled = IsWired(runState),
                config = sink.Config ?? new Dictionary<string, object?>(),
                nameLabelId = (string?)null,
                tenantId = (string?)null,
            });
        }
        return JsonSerializer.SerializeToElement(entries);
    }

    // -- helpers --------------------------------------------------------------

    private static Dictionary<string, object?> FieldsToConfig(IReadOnlyList<SinkInstanceField> fields)
    {
        var config = new Dictionary<string, object?>(fields.Count, StringComparer.Ordinal);
        foreach (var field in fields) config[field.Id] = field.Value;
        return config;
    }

    private static IReadOnlyList<SinkInstanceField> ConfigToFields(IReadOnlyDictionary<string, object?> config)
    {
        if (config.Count == 0) return Array.Empty<SinkInstanceField>();
        var fields = new List<SinkInstanceField>(config.Count);
        foreach (var kvp in config)
        {
            fields.Add(new SinkInstanceField(Id: kvp.Key, Kind: "text", Label: kvp.Key, Value: kvp.Value));
        }
        return fields;
    }

    private static IReadOnlyDictionary<string, object?> ReadConfig(JsonElement sink)
    {
        if (!sink.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, object?>();
        }
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in config.EnumerateObject())
        {
            map[prop.Name] = ReadJsonValue(prop.Value);
        }
        return map;
    }

    private static object? ReadJsonValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out var i) ? i : v.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => v.GetRawText(),
    };

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string ResolveIcon(string kindKey) => kindKey switch
    {
        "herald.console" => "console",
        "http_json" => "globe",
        "herald.text-file" or "herald.json-file" or "text_file" or "json_file" => "file",
        "tcp_jsonline" or "udp_jsonline" => "network",
        "elasticsearch" => "search",
        "slack_webhook" or "generic_webhook" => "bell",
        _ => "plug",
    };

    private static string ResolveDomain(string kindKey) => kindKey switch
    {
        "herald.console" => "diagnostics",
        "herald.text-file" or "herald.json-file" or "text_file" or "json_file" or "protobuf_file" => "io",
        "http_json" or "tcp_jsonline" or "udp_jsonline" or "elasticsearch" or "otlp_json" or "otlp_protobuf" => "observability",
        "slack_webhook" or "generic_webhook" or "email" => "alerting",
        _ => "io",
    };
}

/// <summary>
/// One sink in the SYMMETRIC editable-config contract — the round-trippable shape the SPA
/// reads to edit (<c>GET .../sinks/editable-config</c>) and sends back verbatim through the
/// draft → publish path. It is the round-trippable subset of the authoritative bootstrap sink
/// object: the fields an operator can edit, with the derived/read-model-only fields (icon,
/// tier, status, telemetry) deliberately omitted. Reading this and sending it straight back is
/// an identity round-trip through <see cref="BootstrapSinkCodec.ToEditableConfig"/> /
/// <see cref="BootstrapSinkCodec.ApplyEditableConfig"/>.
/// </summary>
/// <param name="Kind">Provider kind key (e.g. <c>"http_json"</c>). Required — an entry with no kind is dropped on apply.</param>
/// <param name="Name">Operator-visible sink name. Defaults to <paramref name="Kind"/> when blank.</param>
/// <param name="RunState">Tri-state run-state: <c>"live" | "test" | "disabled"</c>. Only <c>live</c> wires the sink.</param>
/// <param name="Config">Flat editable config map (field id → value). Empty when the sink is unconfigured.</param>
public sealed record EditableSink(
    string Kind,
    string Name,
    string RunState,
    IReadOnlyDictionary<string, object?> Config);
