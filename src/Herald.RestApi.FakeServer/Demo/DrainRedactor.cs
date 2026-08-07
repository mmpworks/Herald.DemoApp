using System;
using MMP.Herald.Events;
using MMP.Herald.Pipeline.Processors;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Runs the live pipeline's configured redaction rules against a PRE-BUILT
/// <see cref="LogEvent"/> at drain time, returning the redacted event (or null when a
/// rule drops it). The drain-time mirror of the in-pipeline
/// <see cref="CompiledRedactionProcessor"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> Demo events reach the drain already built — the Fake source
/// hand-constructs them; the Outside endpoint parses them from NDJSON. Both paths call
/// <c>logger.Log(prebuiltEvent)</c>, which bypasses BOTH the kernel transforms (the
/// fast-path redactor only runs on the template/compact dispatch path) AND the
/// event-factory. So the eventProcessing step's in-pipeline
/// <see cref="CompiledRedactionProcessor"/> never sees a drained event, and a secret-named
/// field would reach the sinks unredacted.
/// </para>
/// <para>
/// This type closes that gap the same way <see cref="DrainEnricher"/> closes the enricher
/// gap: it runs the real Core redaction processor against the prebuilt event before it is
/// handed to the pipeline. Same processor type, same rules (parsed once by
/// <see cref="RedactionConfig"/>), so a real app calling <c>logger.Info("...", password)</c>
/// and the demo replaying an ingested event are redacted by the identical Core code — the
/// only difference is WHERE the processor is invoked, which is dictated by the prebuilt-vs-
/// factory path, not by a second redaction implementation.
/// </para>
/// <para>
/// <b>Honesty boundary.</b> The processor is the genuine
/// <see cref="CompiledRedactionProcessor"/> from Herald.OSS Core — no FakeServer
/// re-implementation of masking / hashing. A rule that returns null
/// (<c>dropEvent</c>) drops the event from the drain exactly as it would in-pipeline; the
/// caller forwards nothing.
/// </para>
/// </remarks>
internal sealed class DrainRedactor
{
    private readonly CompiledRedactionProcessor _processor;

    private DrainRedactor(CompiledRedactionProcessor processor) => _processor = processor;

    /// <summary>
    /// Wraps a processor, or returns null when there is nothing to redact. A null
    /// <see cref="DrainRedactor"/> is the dormant case — the drain skips the redaction
    /// step entirely, no allocation, no per-event cost.
    /// </summary>
    public static DrainRedactor? From(CompiledRedactionProcessor? processor) =>
        processor is null ? null : new DrainRedactor(processor);

    /// <summary>
    /// Applies the configured redaction to a prebuilt event. Returns the redacted event,
    /// the original unchanged when no rule matched, or null when a rule dropped the event.
    /// A null <paramref name="redactor"/> folds to a pass-through so the drain's call site
    /// stays branch-light.
    /// </summary>
    public static LogEvent? Apply(LogEvent logEvent, DrainRedactor? redactor)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        return redactor is null ? logEvent : redactor._processor.Process(logEvent);
    }
}
