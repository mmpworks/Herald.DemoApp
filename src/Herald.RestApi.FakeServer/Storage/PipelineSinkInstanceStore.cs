using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// In-memory store of configured sink instances per (tenant, pipeline).
/// </summary>
/// <remarks>
/// <para>
/// Backs <c>GET /api/tenants/{tenantId}/pipelines/{pipelineId}/sinks</c>. The Dashboard's
/// <c>pipelineEditStore.sinks</c> array reads from this endpoint on mount; every entry is the
/// runtime state of one sink attached to the pipeline.
/// </para>
/// <para>
/// Distinct from <see cref="SinkCatalog"/>, which lists what KINDS exist. This store lists what
/// INSTANCES are configured. One Dashboard call hits each endpoint for separate concerns:
/// catalog = "what can I add", instances = "what is already added".
/// </para>
/// </remarks>
public sealed class PipelineSinkInstanceStore
{
    private readonly ConcurrentDictionary<(TenantId, PipelineId), List<SinkInstance>> _instances = new();

    /// <summary>
    /// Replaces the sink-instance list for the named pipeline. Sequential edits use the same
    /// (tenant, pipeline) key. The store does not enforce uniqueness on sink ids — callers
    /// supplying duplicates produce duplicates, matching the operator's pipeline.json semantics.
    /// </summary>
    public void Replace(TenantId tenantId, PipelineId pipelineId, IEnumerable<SinkInstance> sinks)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        _instances[(tenantId, pipelineId)] = sinks.ToList();
    }

    /// <summary>Snapshot of the configured sinks for the pipeline. Empty list when none seeded.</summary>
    public IReadOnlyList<SinkInstance> SnapshotFor(TenantId tenantId, PipelineId pipelineId)
    {
        if (_instances.TryGetValue((tenantId, pipelineId), out var list))
        {
            lock (list)
            {
                return list.ToArray();
            }
        }
        return Array.Empty<SinkInstance>();
    }

    /// <summary>
    /// True when the named (tenant, pipeline) has ever been seeded. Distinguishes "no sinks
    /// configured" from "pipeline not present" so the endpoint can return 404 vs empty array.
    /// </summary>
    public bool HasEntry(TenantId tenantId, PipelineId pipelineId) =>
        _instances.ContainsKey((tenantId, pipelineId));

    /// <summary>
    /// Appends a new sink instance to the pipeline's list. Assigns no ordering
    /// guarantee — instances appear in insertion order. Returns the added instance
    /// for the endpoint to wrap in a 201 response.
    /// </summary>
    public SinkInstance Add(TenantId tenantId, PipelineId pipelineId, SinkInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var list = _instances.GetOrAdd((tenantId, pipelineId), static _ => new List<SinkInstance>());
        lock (list)
        {
            list.Add(instance);
        }
        return instance;
    }

    /// <summary>
    /// Replaces a sink instance in-place by <see cref="SinkInstance.Id"/>. Returns the
    /// updated instance, or null when no match was found (caller returns 404).
    /// </summary>
    public SinkInstance? Update(TenantId tenantId, PipelineId pipelineId, string sinkId, Func<SinkInstance, SinkInstance> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        if (!_instances.TryGetValue((tenantId, pipelineId), out var list))
        {
            return null;
        }
        lock (list)
        {
            var idx = list.FindIndex(s => string.Equals(s.Id, sinkId, StringComparison.Ordinal));
            if (idx < 0) return null;
            list[idx] = mutator(list[idx]);
            return list[idx];
        }
    }

    /// <summary>
    /// Removes a sink instance by <see cref="SinkInstance.Id"/>. Returns true when the
    /// instance existed and was removed.
    /// </summary>
    public bool Remove(TenantId tenantId, PipelineId pipelineId, string sinkId)
    {
        if (!_instances.TryGetValue((tenantId, pipelineId), out var list))
        {
            return false;
        }
        lock (list)
        {
            return list.RemoveAll(s => string.Equals(s.Id, sinkId, StringComparison.Ordinal)) > 0;
        }
    }
}

/// <summary>
/// One configured sink attached to a pipeline. Field-for-field match with the Dashboard's
/// <c>SinkDef</c> TypeScript interface at
/// <c>dashboard-ui/src/data/pipelineData.ts</c> so Glenn's templates bind without remapping.
/// </summary>
/// <remarks>
/// <para>
/// Provisional shape — this record is the FakeServer's reasonable first pass. When the real
/// REST API team ratifies a canonical wire format, the FakeServer converges. Defined here in
/// the FakeServer namespace (not <c>Herald.RestApi.Contracts</c>) per the constraint.
/// </para>
/// </remarks>
/// <param name="Id">Stable per-instance identifier the Dashboard uses for list-key + selection.</param>
/// <param name="Name">Operator-visible label rendered on the SinkCard.</param>
/// <param name="Kind">Discriminator constant <c>"sink"</c>; kept for pattern-matching parity with companions/steps.</param>
/// <param name="SinkKind">Provider class identifier (e.g. <c>"RenderedOutputLogger"</c> or <c>"Splunk HEC"</c>).</param>
/// <param name="Icon">Icon key the Dashboard resolves to an inline SVG.</param>
/// <param name="Tier">Minimum edition the instance requires: <c>"Community" | "Pro" | "Enterprise"</c>.</param>
/// <param name="RunState">Dispatch state: <c>"live" | "disabled" | "test"</c>.</param>
/// <param name="TestMode">When true, the sink is wrapped with a test-mode decorator (verbose logging, no side effects).</param>
/// <param name="Domain">Capability category for grouping (observability / alerting / io / etc.).</param>
/// <param name="Scope">Tenant scope: <c>"global"</c> (shared across tenants) or <c>"tenant"</c> (single-tenant namespace).</param>
/// <param name="Customised">True when the operator has edited the sink config away from defaults.</param>
/// <param name="Registered">
/// True when the host has the provider assembly loaded; false when the sink is named in the
/// pipeline config but the package is not installed. Null when the distinction does not apply.
/// </param>
/// <param name="Status">
/// Derived chip-strip status: <c>"loaded"</c> when <see cref="Registered"/> is true, <c>"advertised"</c>
/// when false, <c>"errored"</c> when the provider failed to register. Composes from
/// <see cref="Registered"/> + future error state; surfaced as a separate field so the Dashboard's
/// chip-strip registry can read one canonical value.
/// </param>
/// <param name="Summary">Single-line summary rendered on the collapsed SinkCard.</param>
/// <param name="PerSecond">Recent dispatch rate (events/sec) for the runtime telemetry chip.</param>
/// <param name="PackageId">NuGet package id; populated when <see cref="Registered"/> is false so the install dialog has the package to fetch.</param>
/// <param name="PackageVersion">NuGet package version that satisfies the missing reference; nullable.</param>
/// <param name="Fields">Per-sink configuration fields the Dashboard renders in the DetailPanel.</param>
public sealed record SinkInstance(
    string Id,
    string Name,
    string Kind,
    string SinkKind,
    string Icon,
    string Tier,
    string RunState,
    bool TestMode,
    string Domain,
    string Scope,
    bool Customised,
    bool? Registered,
    string Status,
    string Summary,
    int PerSecond,
    string? PackageId,
    string? PackageVersion,
    IReadOnlyList<SinkInstanceField> Fields);

/// <summary>
/// One configuration field on a <see cref="SinkInstance"/>. Field-for-field match with the
/// Dashboard's <c>FieldDef</c> TypeScript interface so the DetailPanel renderer dispatches
/// directly off the wire payload.
/// </summary>
/// <param name="Id">Field id, unique within the sink.</param>
/// <param name="Kind">Field discriminator: <c>"info" | "toggle" | "select" | "number" | "list" | "text"</c>.</param>
/// <param name="Label">Operator-visible label.</param>
/// <param name="Value">Field value. Shape depends on <see cref="Kind"/>; the Dashboard renderer dispatches off the discriminator.</param>
/// <param name="Options">Allowed options for <c>"select"</c> fields; null otherwise.</param>
/// <param name="Help">Long-form help text shown in a tooltip / detail row.</param>
/// <param name="Hint">Short inline hint shown next to the input.</param>
/// <param name="Min">Minimum value for <c>"number"</c> fields.</param>
/// <param name="Max">Maximum value for <c>"number"</c> fields.</param>
/// <param name="Step">Step size for <c>"number"</c> fields.</param>
public sealed record SinkInstanceField(
    string Id,
    string Kind,
    string Label,
    object? Value,
    IReadOnlyList<string>? Options = null,
    string? Help = null,
    string? Hint = null,
    double? Min = null,
    double? Max = null,
    double? Step = null);
