using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MMP.Herald.Enrichers;
using MMP.Herald.Events;
using MMP.Herald.Pipeline;
using MMP.Herald.Quick;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// One tenant's slice of the live runtime: its own <see cref="QuickLogResult"/>
/// (built from the SHARED bootstrap topology with that tenant's OWN named-sink
/// set), the enricher chain + redactor reconstructed for it, and its readable
/// health. The <see cref="LivePipelineHost"/> holds one of these per tenant and
/// routes each drained <see cref="TenantLogEvent"/> to the matching instance.
/// </summary>
/// <remarks>
/// <para>
/// <b>Shared topology, per-tenant leaf.</b> Every tenant's pipeline is built from
/// the same bootstrap shape — same levels, same enrichers, same strategy, same
/// fan-out — so the cross-tenant claim "one shared pipeline" is structural, not a
/// slogan. The only thing that differs by tenant is the named-sink leaf. That is
/// the whole isolation contract: shared config identity, distinct destinations.
/// </para>
/// <para>
/// <b>Drain-side enrich + redact + tag.</b> Prebuilt events bypass the in-pipeline
/// factory, so this holder carries the same enricher / redactor instances the
/// builder wired and applies them at drain time, mirroring the single-tenant host.
/// The demo watermark is applied by the host's shared <see cref="DemoModeTagger"/>
/// before routing, so both tenants carry the identical tag.
/// </para>
/// </remarks>
internal sealed class TenantPipeline : IAsyncDisposable
{
    private readonly object _swapGate = new();

    private QuickLogResult _result;
    private volatile ILogEnricher _enricher;
    private volatile DrainRedactor? _redactor;
    private volatile PipelineHealthState _health;
    private volatile string? _healthDetail;
    private volatile SinkBuildDiagnostics _buildDiagnostics;

    private TenantPipeline(
        string tenant,
        QuickLogResult result,
        ILogEnricher enricher,
        DrainRedactor? redactor,
        SinkBuildDiagnostics diagnostics)
    {
        Tenant = tenant;
        _result = result;
        _enricher = enricher;
        _redactor = redactor;
        _buildDiagnostics = diagnostics;
        _health = diagnostics.HasSkips ? PipelineHealthState.Degraded : PipelineHealthState.Healthy;
        _healthDetail = diagnostics.HasSkips
            ? $"{diagnostics.Skipped.Count} live sink(s) unavailable"
            : null;
    }

    /// <summary>The normalized tenant id this pipeline serves.</summary>
    public string Tenant { get; }

    /// <summary>The entry-point logger. Stable across rebuilds (SwappableLogger swaps the inner chain).</summary>
    public StructuredLogger Logger => _result.Logger;

    /// <summary>This tenant's current health snapshot.</summary>
    public PipelineHealthSnapshot HealthSnapshot =>
        new(_health, _healthDetail, _buildDiagnostics.Skipped);

    /// <summary>
    /// Builds and commits a tenant pipeline from a translated bootstrap build. The
    /// build is committed here so the buildable sinks flow immediately; the holder
    /// owns the result's disposal.
    /// </summary>
    public static TenantPipeline Create(string tenant, PipelineBootstrapToBuilder.BuildResult built)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        // Hot-reload on so a later RebuildFrom produces a SwappableLogger to swap into.
        built.Builder.WithHotReload();
        var result = built.Builder.BuildAndCommit();
        return new TenantPipeline(
            tenant,
            result,
            Compose(built.Enrichers),
            DrainRedactor.From(built.Builder.EventProcessors.Get<MMP.Herald.Pipeline.Processors.CompiledRedactionProcessor>()),
            built.Diagnostics);
    }

    /// <summary>
    /// Runs this tenant's drain transforms on a prebuilt event and forwards it into
    /// the tenant's pipeline. Redact (a rule may drop the event) → enrich → log. The
    /// reads are volatile so a concurrent rebuild's swap is observed on the next event.
    /// </summary>
    /// <remarks>
    /// <b>Level-membership guard.</b> The prebuilt event's <see cref="LogEvent.Level"/> was
    /// stamped by the SOURCE side (the Fake generator / the ingest parser) against the DI
    /// level registry. That registry and THIS pipeline's live registry can diverge after an
    /// operator mutates the pipeline's level list at runtime (e.g. drops Verbose). The
    /// pipeline's level filter looks the level up by key and THROWS
    /// <see cref="System.Collections.Generic.KeyNotFoundException"/> on a level it does not
    /// know — which, uncaught, faults the whole tenant on one stray event. Drop a level the
    /// live pipeline cannot rank instead: one event is lost, the pipeline stays up. This is
    /// the defensive-degrade posture — a bad field shape never takes the feed down.
    /// </remarks>
    public void DispatchDrained(LogEvent logEvent, Func<LogEvent, LogEvent> enrich)
    {
        var redacted = DrainRedactor.Apply(logEvent, _redactor);
        if (redacted is null)
        {
            return;
        }
        if (!_result.LevelRegistry.Contains(redacted.Level.Key))
        {
            // The live pipeline does not know this level (source/pipeline level-set drift).
            // Drop the one event rather than let the level filter throw and fault the tenant.
            return;
        }
        Logger.Log(enrich(redacted));
    }

    /// <summary>The current drain enricher chain (volatile read; pairs with the live inner pipeline).</summary>
    public ILogEnricher CurrentEnricher => _enricher;

    /// <summary>
    /// Atomically swaps this tenant's pipeline for a rebuilt one, publishing the new
    /// enricher chain + redactor in lockstep so the drain never pairs a new chain with
    /// a torn pipeline. Returns false when the live pipeline cannot hot-swap.
    /// </summary>
    public bool RebuildFrom(PipelineBootstrapToBuilder.BuildResult built)
    {
        built.Builder.WithHotReload();
        // Publish the new chain + redactor first; a brief window pairing the new chain
        // with the old pipeline is harmless (both produce valid events) and resolves on
        // the next event once the swap returns.
        _enricher = Compose(built.Enrichers);
        _redactor = DrainRedactor.From(built.Builder.EventProcessors.Get<MMP.Herald.Pipeline.Processors.CompiledRedactionProcessor>());

        bool swapped;
        lock (_swapGate)
        {
            swapped = _result.RebuildFrom(built.Builder);
        }
        if (swapped)
        {
            ApplyHealth(built.Diagnostics);
        }
        return swapped;
    }

    /// <summary>Records a fault on this tenant's pipeline (e.g. its drain dispatch threw).</summary>
    public void MarkFaulted(string detail)
    {
        _health = PipelineHealthState.Faulted;
        _healthDetail = detail;
    }

    private void ApplyHealth(SinkBuildDiagnostics diagnostics)
    {
        _buildDiagnostics = diagnostics;
        _health = diagnostics.HasSkips ? PipelineHealthState.Degraded : PipelineHealthState.Healthy;
        _healthDetail = diagnostics.HasSkips
            ? $"{diagnostics.Skipped.Count} live sink(s) unavailable"
            : null;
    }

    private static ILogEnricher Compose(IReadOnlyList<ILogEnricher> enrichers) =>
        enrichers.Count switch
        {
            0 => NullLogEnricher.Instance,
            1 => enrichers[0],
            _ => new CompositeLogEnricher(System.Linq.Enumerable.ToArray(enrichers)),
        };

    /// <summary>Tears the tenant down — flushes + disposes its owned pipeline result.</summary>
    public ValueTask DisposeAsync() => _result.DisposeAsync();
}
