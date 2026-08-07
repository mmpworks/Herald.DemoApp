using System.Collections.Generic;
using MMP.Herald.Services;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// The single source of truth for the enricher-field identity model: it maps
/// each Herald canonical context/property key an <c>ILogEnricher</c> writes to
/// the snake_case wire key the SSE envelope exposes and the SPA tints by.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two identity spaces, one bridge.</b> The bootstrap enrichers[] array is
/// keyed by Core CLASS name (MachineNameLogEnricher) because that is what
/// EnricherKindRegistry.Reconstruct needs and what survives hot-swap. But a
/// class can emit several fields (ProcessIdLogEnricher writes processId AND
/// processName; ServiceIdentityEnricher writes four), and the viewer tints per
/// FIELD, not per class. So the wire + chrome + panel identity is the emitted
/// FIELD, in snake_case. This table is the class-to-fields expansion plus the
/// canonical-key to snake-key translation, owned in one place so the seed, the
/// envelope mapper, and the Nancy spec all agree on the exact same ids.
/// </para>
/// <para>
/// <b>Why snake_case on the wire.</b> The SPA matches an enricher panel entry by
/// snakeFromPascal(token) for template tokens; for enricher fields (which are
/// NOT template tokens) the panel entry id must equal the wire key verbatim. We
/// publish snake_case so a single id threads chrome -> envelope -> tint-match
/// with no transform on the SPA side.
/// </para>
/// <para>
/// <b>What is NOT here.</b> ExceptionDetailEnricher writes its exception.* keys
/// to Properties (not Context) and only when an exception is present. Those are
/// out of the demo trio/correlation lit-up set, so the table covers the
/// context-writing enrichers whose fields the demo surfaces. Exception fields,
/// when present, stay in properties as today.
/// </para>
/// </remarks>
internal static class EnricherFieldMap
{
    /// <summary>
    /// Herald canonical context key -> snake_case wire key. The envelope mapper
    /// walks the enriched event Context and, for every key present in this map,
    /// emits snakeKey -> value into the distinct enrichers{} object.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ContextKeyToWireKey =
        new Dictionary<string, string>(System.StringComparer.Ordinal)
        {
            [LogContextKeys.MachineName] = "machine_name",
            [LogContextKeys.ProcessId] = "process_id",
            [LogContextKeys.ProcessName] = "process_name",
            [LogContextKeys.ThreadId] = "thread_id",
            [LogContextKeys.IsThreadPoolThread] = "is_thread_pool_thread",
            [LogContextKeys.CorrelationId] = "correlation_id",
            [LogContextKeys.TraceId] = "trace_id",
            [LogContextKeys.SpanId] = "span_id",
            [LogContextKeys.ServiceName] = "service_name",
            [LogContextKeys.ServiceVersion] = "service_version",
            [LogContextKeys.ServiceRegion] = "service_region",
            [LogContextKeys.ServiceEnvironment] = "service_environment",
        };

    /// <summary>
    /// One emitted field of a Core enricher class: the snake_case wire key (also the
    /// chrome key, the panel id, and the SSE enrichers{} key - a single id), a default
    /// color the operator can recolor, and whether the demo lights it up out of the box.
    /// </summary>
    public readonly record struct Field(string WireKey, string DefaultColor, bool ActiveByDefault);

    /// <summary>
    /// The class-to-fields expansion: maps each bootstrap enricher CLASS name to the
    /// ordered fields it emits. This is the bridge between the two identity spaces - the
    /// bootstrap enrichers[] (class names, drives execution) and the live-viewer panel +
    /// chrome (field names, drives color/active/tint). Owned here so the seed and the
    /// hydrator expand the SAME way; a class missing from this map contributes no panel
    /// fields (e.g. ExceptionDetailEnricher writes properties on demand, not steady
    /// context, so it has no panel field).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<Field>> ClassToFields =
        new Dictionary<string, IReadOnlyList<Field>>(System.StringComparer.Ordinal)
        {
            ["MachineNameLogEnricher"] = new[]
            {
                new Field("machine_name", "#C4B5FD", ActiveByDefault: true),
            },
            ["ProcessIdLogEnricher"] = new[]
            {
                new Field("process_id", "#FCD34D", ActiveByDefault: true),
                new Field("process_name", "#FDE68A", ActiveByDefault: false),
            },
            ["ThreadIdLogEnricher"] = new[]
            {
                new Field("thread_id", "#5EEAD4", ActiveByDefault: true),
                new Field("is_thread_pool_thread", "#99F6E4", ActiveByDefault: false),
            },
            ["CorrelationIdEnricher"] = new[]
            {
                // Honest via the drain CorrelationScope (see LivePipelineHost).
                new Field("correlation_id", "#FCA5A5", ActiveByDefault: true),
            },
            ["ActivityEnricher"] = new[]
            {
                // No real Activity on the synthetic feed -> inactive (renders blank).
                new Field("trace_id", "#86EFAC", ActiveByDefault: false),
                new Field("span_id", "#6EE7B7", ActiveByDefault: false),
            },
            ["ServiceIdentityEnricher"] = new[]
            {
                // No service config on the demo feed -> inactive.
                new Field("service_name", "#7DD3FC", ActiveByDefault: false),
                new Field("service_version", "#93C5FD", ActiveByDefault: false),
                new Field("service_region", "#A5B4FC", ActiveByDefault: false),
                new Field("service_environment", "#C7D2FE", ActiveByDefault: false),
            },
        };

    /// <summary>
    /// Expands an ordered list of bootstrap enricher CLASS names into the ordered,
    /// de-duplicated list of emitted fields. The single expansion both the seed and the
    /// hydrator use, so the live-viewer panel is identical whether it comes from the seed
    /// path or the chrome-join path.
    /// </summary>
    public static IReadOnlyList<Field> ExpandClasses(IReadOnlyList<string> classNames)
    {
        var fields = new List<Field>();
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var className in classNames)
        {
            if (string.IsNullOrWhiteSpace(className)) continue;
            if (!ClassToFields.TryGetValue(className, out var classFields)) continue;
            foreach (var field in classFields)
            {
                if (seen.Add(field.WireKey)) fields.Add(field);
            }
        }
        return fields;
    }

    /// <summary>
    /// Reverse of <see cref="ClassToFields"/>: snake field-name -> backing Core CLASS
    /// name. Built once from ClassToFields so the two directions cannot drift. A
    /// field-name absent here is TINT-ONLY (an inline template-token field like
    /// invoice_id / order_id, or an operator-created enricher with no Core backing) -
    /// it has NO execution identity and must never enter bootstrap.enrichers[].
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> FieldToClass = BuildFieldToClass();

    private static Dictionary<string, string> BuildFieldToClass()
    {
        var map = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (var pair in ClassToFields)
        {
            foreach (var field in pair.Value)
            {
                map[field.WireKey] = pair.Key;
            }
        }
        return map;
    }

    /// <summary>
    /// Reduces a list of live-viewer panel field-names to the DEDUPED set of backing
    /// Core CLASS names that the bootstrap enrichers[] (execution list) needs. Order is
    /// the first-seen order of the backing classes; tint-only field-names (no backing
    /// class) are dropped. This is the SAVE-direction bridge: it reverses the
    /// class-to-field expansion so a panel of {machine_name, process_id, process_name,
    /// inv} collapses to {MachineNameLogEnricher, ProcessIdLogEnricher} - process_id and
    /// process_name fold into one class, and the tint-only "inv" is dropped.
    /// </summary>
    public static IReadOnlyList<string> ClassesForFields(IEnumerable<string> fieldNames)
    {
        var classes = new List<string>();
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var fieldName in fieldNames)
        {
            if (string.IsNullOrWhiteSpace(fieldName)) continue;
            if (!FieldToClass.TryGetValue(fieldName, out var className)) continue; // tint-only: drop
            if (seen.Add(className)) classes.Add(className);
        }
        return classes;
    }

    /// <summary>
    /// True when <paramref name="name"/> is the snake field-name of a Core-backed
    /// enricher field (so it has an execution identity via <see cref="FieldToClass"/>).
    /// Used by the tolerant load path to tell a field-name from a class-name.
    /// </summary>
    public static bool IsKnownFieldName(string name) => FieldToClass.ContainsKey(name);
}
