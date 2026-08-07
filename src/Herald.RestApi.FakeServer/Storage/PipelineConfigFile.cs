using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// On-disk envelope for the per-pipeline BOOTSTRAP. The bootstrap is the
/// QuickLogBuilder-producible, hand-editable, SPA-mutable JSON document that defines
/// the pipeline's identity, ordering, and operational pointers. Sibling to
/// <see cref="LiveViewerStateFile"/> (which carries the optional chrome / style
/// overlay). Together the two files compose the full per-pipeline persistent state.
/// </summary>
/// <remarks>
/// <para>
/// <b>What lives in the bootstrap and what doesn't</b> (per the
/// project-pipeline-json-bootstrap-chrome-split memory rule):
/// </para>
/// <list type="bullet">
///   <item><description><b>In bootstrap:</b> pipeline name, buffer config, sinks, filters,
///     the ordered NAME arrays for levels / categories / enrichers, the minimumLevel
///     name pointer, the flightRecorder name pointer.</description></item>
///   <item><description><b>In liveViewer chrome (separate file):</b> per-name style + active
///     overlay. Operator-visible UX, not pipeline behavior.</description></item>
/// </list>
/// <para>
/// <b>Why an envelope and not the raw config:</b> the envelope carries the
/// schema-version, the path-identifying tenant/pipeline ids, and the timestamp — exactly
/// the same audit shape <see cref="LiveViewerStateFile"/> uses. The inner
/// <see cref="Config"/> object is what QuickLogBuilder produces and what hand-editors
/// touch; the envelope wraps it so a moved or renamed file fails loudly at the
/// hydrator gate rather than silently applying to the wrong pipeline.
/// </para>
/// <para>
/// <b>Schema version contract:</b> a future binary that bumps <see cref="SchemaVersion"/>
/// to 2 MUST be able to read a v1 file (forward-compat at read) OR refuse and fall back
/// to defaults without overwriting the file. The current v1 reader refuses anything that
/// is not <see cref="CurrentSchemaVersion"/> and falls back; it preserves the file so a
/// later binary can read it.
/// </para>
/// </remarks>
internal sealed record PipelineConfigFile
{
    /// <summary>Schema version the current binary writes. v1 = initial release.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The schema version embedded in this file.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>The tenant id the file's path encodes.</summary>
    public TenantId TenantId { get; init; }

    /// <summary>The pipeline id the file's path encodes.</summary>
    public PipelineId PipelineId { get; init; }

    /// <summary>Display name carried on the wire <see cref="Pipeline"/> record.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>UTC instant the most recent mutation finished writing.</summary>
    public DateTimeOffset SavedAt { get; init; }

    /// <summary>
    /// The bootstrap document — what QuickLogBuilder produces and what the SPA's
    /// Pipeline JSON tab shows under <c>bootstrap.config</c>.
    /// </summary>
    public PipelineBootstrap Config { get; init; } = new();

    /// <summary>
    /// Builds an envelope from the wire <see cref="Pipeline"/> record. The
    /// <paramref name="config"/> argument carries the inner bootstrap; this method
    /// stitches it onto the envelope along with the schema-version, path ids, and
    /// timestamp.
    /// </summary>
    public static PipelineConfigFile From(
        Pipeline pipeline,
        PipelineBootstrap config,
        DateTimeOffset savedAt) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        TenantId = pipeline.TenantId,
        PipelineId = pipeline.Id,
        DisplayName = pipeline.DisplayName,
        SavedAt = savedAt,
        Config = config,
    };
}

/// <summary>
/// The bootstrap document. The shape mirrors what QuickLogBuilder programmatically
/// produces and what an operator hand-edits. NAME-bound throughout — every entry in
/// <see cref="Levels"/>, <see cref="Categories"/>, <see cref="Enrichers"/>,
/// <see cref="MinimumLevel"/>, and <see cref="FlightRecorder"/> is a verbatim operator
/// or QuickLogBuilder string, not a slug or priority number.
/// </summary>
/// <remarks>
/// <para>
/// <b>Pass-through fields</b> (<see cref="Buffer"/>, <see cref="Sinks"/>,
/// <see cref="Filters"/>): the FakeServer treats these as opaque <see cref="JsonElement"/>
/// snapshots — the shapes are owned by Herald.OSS / Herald.Pro and the bootstrap
/// round-trips them as-is. The split rule "Sinks have NO chrome" means the full sink
/// detail lives here and only here.
/// </para>
/// <para>
/// <b>NAME arrays</b> (<see cref="Levels"/>, <see cref="Categories"/>,
/// <see cref="Enrichers"/>): the identity arrays for the live-viewer surface. Order
/// matters for levels (index is the priority on the wire); order for categories and
/// enrichers is preserved for display and replay determinism.
/// </para>
/// <para>
/// <b>NAME pointers</b> (<see cref="MinimumLevel"/>): resolved against <see cref="Levels"/>
/// at hydration. A pointer that does not match any level name is logged as a warning and
/// the field is set to null in the wire snapshot — the pipeline still works, the SPA
/// shows "(none)".
/// </para>
/// <para>
/// <b>Loggers array</b>: per the project-flight-recorder-becomes-logger memory rule, the
/// FlightRecorder is a pipeline step inside the loggers chain. The SPA gates its FR
/// button on the presence of an entry with <see cref="LoggerEntry.Kind"/> ==
/// <see cref="LoggerKinds.FlightRecorder"/>. The loggers array is subject to the
/// one-instance-per-kind rule from project-pipeline-logger-uniqueness-rule.
/// </para>
/// </remarks>
internal sealed record PipelineBootstrap
{
    /// <summary>Pipeline display name (mirrors <see cref="Pipeline.DisplayName"/>).</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Buffer config (opaque pass-through; shape owned by Herald.OSS).</summary>
    public JsonElement? Buffer { get; init; }

    /// <summary>Sink list (opaque pass-through; shape owned by Herald.OSS).</summary>
    public JsonElement? Sinks { get; init; }

    /// <summary>Ordered NAME array. Index 0 = highest priority (priority 1 on the wire).</summary>
    public IReadOnlyList<string> Levels { get; init; } = Array.Empty<string>();

    /// <summary>Level NAME of the minimum-visible threshold; null = no floor.</summary>
    public string? MinimumLevel { get; init; }

    /// <summary>
    /// LEGACY: level NAME of the flight-recorder threshold; null when not configured.
    /// Replaced by an entry in <see cref="Loggers"/> with kind
    /// <c>flightRecorder</c>. Accepted on read so existing on-disk bootstrap files
    /// from before the migration round-trip cleanly; <see cref="PipelineBootstrapNormalizer"/>
    /// hoists this into the canonical <see cref="Loggers"/> entry on first read, and
    /// the persister never writes it back. Marked <see cref="JsonIgnoreAttribute"/>
    /// with <see cref="JsonIgnoreCondition.WhenWritingDefault"/> so a normalized
    /// bootstrap with a null pointer emits zero legacy bytes.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("flightRecorder")]
    public string? LegacyFlightRecorder { get; init; }

    /// <summary>
    /// LEGACY: flight-recorder armed state. See <see cref="LegacyFlightRecorder"/>.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("flightRecorderEnabled")]
    public bool? LegacyFlightRecorderEnabled { get; init; }

    /// <summary>Ordered NAME array for the pipeline's categories.</summary>
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    /// <summary>Ordered NAME array for the pipeline's enrichers.</summary>
    public IReadOnlyList<string> Enrichers { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Ordered logger pipeline steps. Each entry is a polymorphic
    /// <see cref="LoggerEntry"/>; the <see cref="LoggerEntry.Kind"/> discriminates the
    /// shape. The pipeline applies these in array order; the
    /// project-pipeline-logger-uniqueness-rule pins each kind to at most one instance.
    /// </summary>
    public IReadOnlyList<LoggerEntry> Loggers { get; init; } = Array.Empty<LoggerEntry>();
}

/// <summary>
/// Stable kind constants for entries in <see cref="PipelineBootstrap.Loggers"/>. The kind
/// string is the discriminator across persistence + wire + the SPA's button-gating check.
/// </summary>
/// <remarks>
/// Per the project-flight-recorder-becomes-logger memory rule the kind matches the
/// existing <c>IComponentMetadata.ComponentName</c> + the existing
/// <c>FlightRecorderStepConfigSerializer</c> kind so a single name flows from the C#
/// pipeline step through the bootstrap JSON to the SPA. No namespace prefix — bare
/// camelCase matches the existing pipeline-step naming convention used by Pro's
/// <c>circuitBreaker</c> / <c>retry</c> / <c>durableBuffer</c> / <c>fallback</c>.
/// </remarks>
internal static class LoggerKinds
{
    /// <summary>The flight-recorder logger kind.</summary>
    public const string FlightRecorder = "flightRecorder";

    /// <summary>
    /// The fan-out terminal step. Present in the bootstrap loggers array as a
    /// chain-view marker so the SPA renders the Fan-Out step (the chain renders
    /// only from <c>loggers[]</c>). It is NOT a wiring instruction — the real
    /// fan-out is structural: Core builds the SafeCompositeLogger from the sinks.
    /// Matches <c>PipelineStep.FanOut.Name</c>.
    /// </summary>
    public const string FanOut = "fanOut";

    /// <summary>
    /// The Level Filtering step. Strategy-implicit (always in the chain), so it does NOT
    /// appear as an operator-added "linked" logger — but a config-only loggers[] entry of
    /// this kind carries its operator-tunable config (sampling) via the generic
    /// logger-config seam. Matches <c>PipelineStep.Filtering.Name</c>.
    /// </summary>
    public const string Filtering = "filtering";

    /// <summary>
    /// The async-queue step. Operator-tunable config (queue capacity + drop strategy)
    /// rides a loggers[] config bag and applies via <c>QuickLogBuilder.WithAsyncLogging</c>.
    /// Matches <c>PipelineStep.Async.Name</c>.
    /// </summary>
    public const string Async = "async";

    /// <summary>
    /// The batching step. Operator-tunable config (max batch size + max delay) rides a
    /// loggers[] config bag and applies via <c>QuickLogBuilder.WithBatching</c>. Matches
    /// <c>PipelineStep.Batching.Name</c>.
    /// </summary>
    public const string Batching = "batching";

    /// <summary>
    /// The template-rendering step. Its only knob is the deferred-rendering toggle, which
    /// applies via <c>QuickLogBuilder.WithDeferredRendering</c>. Matches
    /// <c>PipelineStep.Rendering.Name</c>.
    /// </summary>
    public const string Rendering = "rendering";

    /// <summary>
    /// The "Reshape Each Event" step. Its operator-tunable config (a list of redaction
    /// rules) rides a loggers[] config bag and applies via
    /// <c>QuickLogBuilder.WithCompiledRedaction</c> — the Community-tier event-processor
    /// seam. Matches <c>PipelineStep.EventProcessing.Name</c>.
    /// </summary>
    public const string EventProcessing = "eventProcessing";
}

/// <summary>
/// One entry in the per-pipeline loggers array. The <see cref="Kind"/> discriminator
/// names the logger type; the remaining fields are kind-specific. The shape stays an
/// open record (no <see cref="JsonPolymorphicAttribute"/> hierarchy) so a future kind
/// can add fields without breaking forward compatibility — unknown fields on a known
/// kind are round-tripped via System.Text.Json's default behavior (ignored on read,
/// not re-emitted on write — for now only the flight-recorder shape exists).
/// </summary>
internal sealed record LoggerEntry
{
    /// <summary>Discriminator. See <see cref="LoggerKinds"/> for the stable values.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>
    /// Operator-friendly identifier for the logger instance. Distinct from
    /// <see cref="Kind"/> so two-of-the-same-kind cases (hypothetical; the uniqueness
    /// rule forbids today) could coexist with stable per-instance ids.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// FlightRecorder only: the level NAME below which events get buffered. Resolved
    /// against the bootstrap's <see cref="PipelineBootstrap.Levels"/> at hydration. Null
    /// when the logger is not a flight-recorder kind, or when the operator hasn't picked
    /// a threshold (the hydrator falls back to the pipeline minimum).
    /// </summary>
    public string? MinimumLevel { get; init; }

    /// <summary>
    /// FlightRecorder only: ring-buffer capacity. Defaults to
    /// <c>FlightRecorderCommunityShape.BufferSize</c> (200) when the operator hasn't
    /// customised. Values outside that lock require Pro edition — the configurability
    /// gate runs Core-side; the FakeServer round-trips whatever the bootstrap carries.
    /// </summary>
    public int? BufferSize { get; init; }

    /// <summary>
    /// FlightRecorder only: the level NAME at-or-above which the buffer drains to the
    /// inner pipeline. Defaults to <c>"Error"</c> when null. Customising away from
    /// <c>"Error"</c> requires Pro edition (same gate as <see cref="BufferSize"/>).
    /// </summary>
    public string? TriggerLevel { get; init; }

    /// <summary>
    /// FlightRecorder only: armed state. Per the memory note the SPA gates the
    /// FR-button visibility on the entry's PRESENCE — when this field is false the
    /// button still shows but its toggle is off, preserving the operator's level pick
    /// across disarm/re-arm cycles. Toggling the button to off mutates this flag
    /// in-place rather than deleting the entry; deleting the entry removes the
    /// FlightRecorder from the pipeline entirely (button hidden).
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Opaque per-logger configuration bag. The generic logger-config endpoint
    /// (<c>PUT /loggers/{kind}/config</c>) writes a kind-specific JSON object here;
    /// <see cref="Demo.PipelineBootstrapToBuilder"/> reads it at build time and calls the
    /// matching QuickLogBuilder method. First consumer: the <c>filtering</c> step's
    /// sampling config (<c>{ "enableSampling": true, "sampleRate": 10 }</c>). The shape is
    /// owned by each logger kind, not by this record - this is the generic config seam
    /// the per-logger-config plan (the broader #2) builds on.
    /// </summary>
    public JsonElement? Config { get; init; }
}
