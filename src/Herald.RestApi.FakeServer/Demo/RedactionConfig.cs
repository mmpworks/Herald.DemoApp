using System.Collections.Generic;
using System.Text.Json;
using MMP.Herald.Output.Rendering;
using MMP.Herald.Pipeline.Processors;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Parses the "Reshape Each Event" (eventProcessing) step's <c>rules</c> config bag
/// into Community-tier <see cref="CompiledRedactionRule"/> values — the single source
/// of truth for redaction-rule construction in the DemoApp.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two consumers, one parser.</b> <see cref="PipelineBootstrapToBuilder"/> wires the
/// rules onto the builder via <c>WithCompiledRedaction</c> so any template-logger call
/// (the kernel/factory hot path) redacts in-pipeline. <see cref="DrainRedactor"/> applies
/// the SAME rules to the PRE-BUILT events the demo drain feeds — those events arrive via
/// <c>logger.Log(prebuiltEvent)</c>, which bypasses both the kernel transforms and the
/// event-factory, so the in-pipeline redactor never sees them. This mirrors exactly the
/// <see cref="DrainEnricher"/> "single reconstruction site, two consumers" pattern: the
/// prebuilt-event path bypasses the factory, so the drain runs the configured transform
/// honestly rather than letting the secret reach a sink unredacted.
/// </para>
/// <para>
/// <b>Config shape.</b> A <c>rules</c> array, each entry naming a property <c>field</c>
/// and a <c>mode</c> (<c>remove</c> | <c>mask</c> | <c>hash</c>), with optional
/// <c>maskChar</c>, <c>visibleChars</c>, and <c>patternKind</c> (<c>glob</c> | <c>regex</c>;
/// absent reads as an exact name). Each rule maps 1:1 to the in-code
/// <see cref="CompiledRedactionRule"/> constructor — the path Community and Pro callers
/// use directly, NOT the Enterprise DSL parser. Unknown modes / missing fields are skipped
/// with a warning so one bad rule never faults the build.
/// </para>
/// </remarks>
internal static class RedactionConfig
{
    /// <summary>
    /// Reads the eventProcessing config bag's <c>rules</c> array into compiled rules.
    /// Returns an empty list when the bag has no usable rule — the caller then wires no
    /// redactor and the step stays dormant.
    /// </summary>
    public static IReadOnlyList<CompiledRedactionRule> ParseRules(JsonElement? config, ILogger logger)
    {
        if (config is not { ValueKind: JsonValueKind.Object } bag
            || !bag.TryGetProperty("rules", out var rules)
            || rules.ValueKind != JsonValueKind.Array)
        {
            return System.Array.Empty<CompiledRedactionRule>();
        }

        var compiled = new List<CompiledRedactionRule>();
        foreach (var rule in rules.EnumerateArray())
        {
            if (TryReadRule(rule, logger) is { } compiledRule)
            {
                compiled.Add(compiledRule);
            }
        }
        return compiled;
    }

    /// <summary>
    /// Builds a <see cref="CompiledRedactionProcessor"/> from the config bag, or null when
    /// the bag carries no usable rule. The processor is the same Community-tier type the
    /// builder wires; the drain runs it against prebuilt events.
    /// </summary>
    public static CompiledRedactionProcessor? BuildProcessor(JsonElement? config, ILogger logger)
    {
        var rules = ParseRules(config, logger);
        if (rules.Count == 0)
        {
            return null;
        }
        var array = new CompiledRedactionRule[rules.Count];
        for (var i = 0; i < rules.Count; i++)
        {
            array[i] = rules[i];
        }
        return new CompiledRedactionProcessor(array);
    }

    /// <summary>
    /// Reads one redaction rule. Returns null (and logs) when the rule omits a field or
    /// names an unknown mode, so a single malformed entry is skipped rather than faulting.
    /// </summary>
    private static CompiledRedactionRule? TryReadRule(JsonElement rule, ILogger logger)
    {
        if (rule.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var field = ReadString(rule, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            logger.LogWarning("Event processing: skipping a redaction rule with no 'field'.");
            return null;
        }

        var mode = ParseMode(ReadString(rule, "mode"));
        if (mode is null)
        {
            logger.LogWarning(
                "Event processing: skipping redaction rule for '{Field}' — unknown mode '{Mode}'.",
                field, ReadString(rule, "mode") ?? "(none)");
            return null;
        }

        return new CompiledRedactionRule(
            PropertyNamePattern: field,
            Mode: mode,
            MaskChar: ReadMaskChar(rule),
            VisibleChars: ReadInt(rule, "visibleChars") is { } v && v > 0 ? v : 0,
            PatternKind: ParsePatternKind(ReadString(rule, "patternKind")));
    }

    /// <summary>Maps the bag's mode string to a <see cref="RedactionMode"/>; null when unknown.</summary>
    private static RedactionMode? ParseMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "remove" => RedactionMode.Remove,
        "mask" => RedactionMode.Mask,
        "hash" => RedactionMode.Hash,
        _ => null,
    };

    /// <summary>
    /// Maps the bag's patternKind string to a <see cref="RedactionPatternKind"/>. Absent or
    /// unrecognized reads as <see cref="RedactionPatternKind.ExactName"/> — the common case
    /// and the fast O(1) lookup path in the processor.
    /// </summary>
    private static RedactionPatternKind ParsePatternKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "glob" => RedactionPatternKind.GlobPattern,
        "regex" => RedactionPatternKind.RegexPattern,
        _ => RedactionPatternKind.ExactName,
    };

    /// <summary>Reads the mask character from the bag; first char of a non-empty string, else '*'.</summary>
    private static char ReadMaskChar(JsonElement rule)
    {
        var mask = ReadString(rule, "maskChar");
        return string.IsNullOrEmpty(mask) ? '*' : mask[0];
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;
}
