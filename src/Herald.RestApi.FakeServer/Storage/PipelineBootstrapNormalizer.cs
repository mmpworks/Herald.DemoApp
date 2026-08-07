using System.Collections.Generic;
using System.Linq;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Forward-migrates a freshly-deserialized <see cref="PipelineBootstrap"/> from the
/// legacy root-field flight-recorder shape to the canonical <see cref="PipelineBootstrap.Loggers"/>
/// array. Pure function — one input, one output, no IO, no state.
/// </summary>
/// <remarks>
/// <para>
/// <b>What "legacy" means here:</b> before the flight-recorder-becomes-logger migration
/// (see project_flight_recorder_becomes_logger memory), the bootstrap carried
/// <c>flightRecorder</c> (level name) and <c>flightRecorderEnabled</c> (bool) as root
/// fields. The new shape moves the same configuration into a <see cref="LoggerEntry"/>
/// with kind <see cref="LoggerKinds.FlightRecorder"/> inside the <see cref="PipelineBootstrap.Loggers"/>
/// array. This normalizer is the one-way door from old to new.
/// </para>
/// <para>
/// <b>Why one normalizer instead of two:</b> the persister parses bootstrap JSON every
/// time it mutates; the hydrator parses bootstrap JSON every time it boots. Both would
/// otherwise need the same legacy-hoist logic. Funneling through this function keeps
/// the migration single-sourced — when the legacy fields finally retire, this file is
/// the only one to delete.
/// </para>
/// <para>
/// <b>Precedence rule:</b> when BOTH a legacy root field and a loggers-array entry are
/// present, the loggers-array entry wins. That covers the case where a half-migrated
/// hand-edited file carries both (the loggers entry is the operator's deliberate
/// expression; the root field is the stale leftover). The normalizer does NOT delete
/// the legacy fields from the output bootstrap — the persister always writes the
/// normalized shape via a fresh record construction that omits them, so the next write
/// to disk drops the legacy fields cleanly.
/// </para>
/// </remarks>
internal static class PipelineBootstrapNormalizer
{
    /// <summary>
    /// Returns a bootstrap with the legacy flight-recorder root fields hoisted into the
    /// loggers array (when there is no existing loggers entry of that kind) and cleared
    /// from the returned record. Idempotent — re-normalizing an already-normalized
    /// bootstrap is a no-op.
    /// </summary>
    public static PipelineBootstrap Normalize(PipelineBootstrap bootstrap)
    {
        System.ArgumentNullException.ThrowIfNull(bootstrap);

        // Heal the enrichers[] EXECUTION list to deduped Core CLASS names. A file the
        // old save path corrupted carries field-names (machine_name) and tint-only
        // fields (invoice_id); ClassesForFields reverse-maps field->class, dedupes
        // (process_id + process_name -> one ProcessIdLogEnricher), and drops tint-only
        // entries. A list already in class-name form is returned unchanged (a class name
        // is not a known field-name, so it survives only if... see HealEnrichers). This
        // is the single self-heal funnel: the persister + hydrator both call Normalize,
        // so every read produces a clean list and the next persist rewrites the file.
        var healedEnrichers = HealEnrichers(bootstrap.Enrichers);
        var enrichersChanged = !SequenceEqualOrdinal(healedEnrichers, bootstrap.Enrichers);

        var hasLoggersFrEntry = HasFlightRecorderEntry(bootstrap.Loggers);
        var legacyPresent = !string.IsNullOrWhiteSpace(bootstrap.LegacyFlightRecorder)
                            || bootstrap.LegacyFlightRecorderEnabled is not null;

        // Two no-op fast paths so the common steady-state cost is one boolean check
        // per parse: post-migration files have no legacy fields at all; a pre-migration
        // file that's been touched once already has its loggers entry installed.
        if (!legacyPresent && bootstrap.LegacyFlightRecorder is null
            && bootstrap.LegacyFlightRecorderEnabled is null
            && !enrichersChanged)
        {
            return bootstrap;
        }

        IReadOnlyList<LoggerEntry> loggers = bootstrap.Loggers;
        if (legacyPresent && !hasLoggersFrEntry)
        {
            // Hoist legacy root fields into a synthesized flight-recorder entry. Default
            // name "fr" matches the seed convention; bufferSize / triggerLevel stay null
            // so the hydrator + downstream Core code apply their canonical defaults.
            var hoisted = new LoggerEntry
            {
                Kind = LoggerKinds.FlightRecorder,
                Name = "fr",
                MinimumLevel = string.IsNullOrWhiteSpace(bootstrap.LegacyFlightRecorder)
                    ? null
                    : bootstrap.LegacyFlightRecorder,
                Enabled = bootstrap.LegacyFlightRecorderEnabled ?? false,
            };
            var combined = new List<LoggerEntry>(bootstrap.Loggers.Count + 1);
            combined.AddRange(bootstrap.Loggers);
            combined.Add(hoisted);
            loggers = combined;
        }

        return bootstrap with
        {
            LegacyFlightRecorder = null,
            LegacyFlightRecorderEnabled = null,
            Loggers = loggers,
            Enrichers = healedEnrichers,
        };
    }

    /// <summary>
    /// Collapses an enrichers[] list toward its deduped Core CLASS form. A known
    /// field-name (machine_name) reverse-maps to its backing class
    /// (MachineNameLogEnricher); a known Core class name passes through; entries the map
    /// does not recognise (an unknown plugin class, or a tint-only field like
    /// invoice_id) pass through unchanged and are de-duplicated.
    /// </summary>
    /// <remarks>
    /// This is a PURE function with no registry, so it cannot tell an unknown plugin
    /// CLASS from a tint-only FIELD - both are "names the map does not back". It keeps
    /// them rather than guess, so a legitimate plugin class is never lost. Authoritative
    /// removal of tint-only fields happens on the SAVE path
    /// (<c>SnapshotEnricherNames</c> -> <c>EnricherFieldMap.ClassesForFields</c>), which
    /// knows its input is the live-viewer panel and drops every non-Core field. At load,
    /// <c>DrainEnricher.Reconstruct</c> skips any leftover tint-only entry, so execution
    /// is correct regardless; the on-disk file fully cleans on the next save. Idempotent:
    /// a clean class-name list returns an equal list.
    /// </remarks>
    private static IReadOnlyList<string> HealEnrichers(IReadOnlyList<string> entries)
    {
        if (entries.Count == 0) return entries;
        var result = new List<string>(entries.Count);
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var resolved = Demo.EnricherFieldMap.FieldToClass.TryGetValue(entry, out var className)
                ? className
                : entry;
            if (seen.Add(resolved)) result.Add(resolved);
        }
        return result;
    }

    private static bool SequenceEqualOrdinal(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], System.StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// Returns the single flight-recorder logger entry when present, or null. The
    /// uniqueness rule from project-pipeline-logger-uniqueness-rule pins each kind to at
    /// most one entry; this helper enforces "at most one" by returning the first match
    /// and letting callers decide whether to fault on a second.
    /// </summary>
    public static LoggerEntry? FindFlightRecorder(IReadOnlyList<LoggerEntry> loggers)
    {
        System.ArgumentNullException.ThrowIfNull(loggers);
        foreach (var entry in loggers)
        {
            if (string.Equals(entry.Kind, LoggerKinds.FlightRecorder, System.StringComparison.Ordinal))
            {
                return entry;
            }
        }
        return null;
    }

    private static bool HasFlightRecorderEntry(IReadOnlyList<LoggerEntry> loggers) =>
        loggers.Any(static l => string.Equals(l.Kind, LoggerKinds.FlightRecorder, System.StringComparison.Ordinal));
}
