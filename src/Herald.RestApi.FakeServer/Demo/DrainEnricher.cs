using System;
using System.Collections.Generic;
using MMP.Herald.Enrichers;
using MMP.Herald.Events;
using MMP.Herald.Templating;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Runs the live pipeline configured enricher chain against a PRE-BUILT
/// <see cref="LogEvent"/> at drain time, returning a new immutable event that
/// carries whatever context and properties the enrichers contributed.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> Demo events arrive at the drain already built (the
/// Fake source hand-constructs them; the Outside endpoint parses them from
/// NDJSON). Both paths call logger.Log(prebuiltEvent), which bypasses
/// LogEventFactory entirely, so the configured enricher chain never runs on
/// them. This type closes that gap HONESTLY: it runs the real ILogEnricher
/// classes (the same instances the builder wired) against the event, so
/// machineName / processId / threadId / correlationId are produced by the
/// actual enricher code, never hand-placed.
/// </para>
/// <para>
/// <b>Not a second factory.</b> LogEventFactory parses and renders the template,
/// caps sizes, and freezes pooled collections. None of that is repeated here.
/// The event is already rendered, so this type only seeds a
/// LogEventEnrichmentContext from the event existing properties/context, invokes
/// ILogEnricher.Enrich, and copies the enricher-touched collections onto a
/// record-with clone. No re-render, no pooled-collection freeze machinery.
/// </para>
/// <para>
/// <b>Honesty boundary.</b> An enricher that needs ambient state it cannot find
/// (no Activity.Current, no CorrelationScope, no exception in context, no
/// serviceName) writes nothing, exactly as on the real hot path. The drain does
/// not fabricate that state. The one ambient scope the drain DOES establish
/// honestly is a CorrelationScope keyed off the event own id (see
/// LivePipelineHost): a per-event correlation id is a true identity for that
/// event, produced by the real CorrelationIdEnricher reading the real AsyncLocal.
/// </para>
/// </remarks>
internal static class DrainEnricher
{
    /// <summary>
    /// Reconstruct the enricher instances named in the bootstrap enrichers[]
    /// array via the public EnricherKindRegistry. Unknown kinds are logged and
    /// skipped (mirroring ApplySinks tolerance); an enricher whose reconstruction
    /// throws (ServiceIdentityEnricher with no serviceName) is logged and skipped
    /// rather than faulting the whole build.
    /// </summary>
    /// <remarks>
    /// SINGLE reconstruction site. Both consumers share it:
    /// PipelineBootstrapToBuilder adds the result to the builder EnricherSet (so
    /// the factory hot path also runs them for any template-logger call), and
    /// LivePipelineHost hands the same list to <see cref="Enrich"/> at the drain.
    /// One reconstruction, two consumers, no duplicated kind-to-instance logic.
    /// </remarks>
    public static IReadOnlyList<ILogEnricher> Reconstruct(
        IReadOnlyList<string> enricherKinds,
        EnricherKindRegistry registry,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(enricherKinds);
        ArgumentNullException.ThrowIfNull(registry);
        logger ??= NullLogger.Instance;

        if (enricherKinds.Count == 0)
        {
            return Array.Empty<ILogEnricher>();
        }

        // Tolerant load + self-heal. Each entry may be a CLASS name (the correct
        // execution identity) OR a FIELD name (a previously-corrupted file where the
        // save path wrote panel field-names into bootstrap.enrichers[]). Normalize
        // field-names back to their backing class via EnricherFieldMap, dedupe (so a
        // corrupted {process_id, process_name} folds to one ProcessIdLogEnricher), and
        // drop tint-only field-names with no Core backing. The result is the same
        // deduped class set the save path now writes - so an old on-disk file recovers
        // without a manual reset.
        var classNames = NormalizeToClassNames(enricherKinds, registry, logger);

        var resolved = new List<ILogEnricher>(classNames.Count);
        foreach (var className in classNames)
        {
            try
            {
                resolved.Add(registry.Reconstruct(className, properties: null));
            }
            catch (Exception ex)
            {
                // Reconstruct throws when a stateful enricher is missing a required
                // property (ServiceIdentityEnricher needs serviceName). The demo
                // bootstrap carries names only, so this is expected for those kinds:
                // log and skip, do not fault Build.
                logger.LogDebug(ex, "Bootstrap enricher kind {Kind} could not be reconstructed (missing config?); skipping.", className);
            }
        }
        return resolved;
    }

    /// <summary>
    /// Normalizes a bootstrap enrichers[] list to a deduped list of registered CLASS
    /// names. A registered class name passes through; an unregistered name that is a
    /// known FIELD name is reverse-mapped to its backing class (self-heal for files the
    /// old save path corrupted); anything else (unknown plugin kind, or a tint-only
    /// field with no Core backing) is logged and dropped.
    /// </summary>
    private static IReadOnlyList<string> NormalizeToClassNames(
        IReadOnlyList<string> entries, EnricherKindRegistry registry, ILogger logger)
    {
        var result = new List<string>(entries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;

            string? className = null;
            if (registry.IsRegistered(entry))
            {
                className = entry; // already a class name
            }
            else if (EnricherFieldMap.FieldToClass.TryGetValue(entry, out var mapped))
            {
                // Field-name from a corrupted file - reverse-map to its backing class.
                className = mapped;
                logger.LogDebug(
                    "Bootstrap enricher entry {Entry} is a field-name; healing to class {Class}.", entry, mapped);
            }
            else
            {
                // Unknown plugin kind OR a tint-only field with no Core backing
                // (invoice_id, an operator inline-token enricher). Drop it - it has no
                // execution identity.
                logger.LogDebug("Bootstrap enricher entry {Entry} has no Core backing; skipping.", entry);
                continue;
            }

            if (seen.Add(className)) result.Add(className);
        }
        return result;
    }

    /// <summary>
    /// Runs <paramref name="enricher"/> against <paramref name="logEvent"/> and
    /// returns a new event carrying the enricher-contributed context and
    /// properties. Returns the original event unchanged when the chain is a
    /// no-op, so the common nothing-active path allocates nothing extra.
    /// </summary>
    public static LogEvent Enrich(LogEvent logEvent, ILogEnricher enricher)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(enricher);

        // Seed a mutable enrichment context from the event CURRENT state so an
        // enricher that reads context (ExceptionDetailEnricher looks for an
        // exception key) sees what the event already carries. The public ctor
        // copies its inputs, so the original event collections stay untouched.
        var ctx = new LogEventEnrichmentContext(
            logEvent.Level,
            logEvent.Category,
            logEvent.MessageTemplate,
            logEvent.Properties,
            logEvent.Context);

        enricher.Enrich(ctx);

        // Fast path: nothing changed. ExceptionDetailEnricher adds properties;
        // the context enrichers set context values. If neither happened the
        // counts match the originals and we hand back the same event.
        var contextGrew = ctx.WasContextModified;
        var propertiesGrew = ctx.Properties.Count != logEvent.Properties.Count;
        if (!contextGrew && !propertiesGrew)
        {
            return logEvent;
        }

        // Copy the enricher-touched collections onto an immutable clone. A
        // record with-clone, not a factory rebuild: no template re-render.
        return logEvent with
        {
            Properties = propertiesGrew ? FreezeProperties(ctx.Properties) : logEvent.Properties,
            Context = contextGrew ? FreezeContext(ctx.Context) : logEvent.Context,
        };
    }

    // Snapshot the enrichment context mutable list into a right-sized array so
    // the returned event owns an immutable copy (the ctx list is discarded after
    // this call). Mirrors LogEventFactory freeze intent without its pooled
    // collection machinery.
    private static IReadOnlyList<LogProperty> FreezeProperties(IReadOnlyList<LogProperty> properties)
    {
        if (properties.Count == 0) return LogEvent.EmptyProperties;
        var copy = new LogProperty[properties.Count];
        for (var i = 0; i < properties.Count; i++)
        {
            copy[i] = properties[i];
        }
        return copy;
    }

    private static IReadOnlyDictionary<string, object?> FreezeContext(IReadOnlyDictionary<string, object?> context)
    {
        if (context.Count == 0) return LogEvent.EmptyContext;
        return new Dictionary<string, object?>(context, StringComparer.Ordinal);
    }
}
