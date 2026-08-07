using System;
using System.Collections.Generic;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// What the bootstrap-to-builder translation could NOT wire, captured as a
/// structured surface instead of a Debug-only log line. This is the graceful-degrade
/// observability the build path was missing: a sink the operator set <c>live</c> that
/// the host cannot build leaves a record here, so the control plane never shows a
/// green "live" sink over a pipeline that silently drops it.
/// </summary>
/// <remarks>
/// <para>
/// Two reasons a live sink fails to wire, both surfaced here:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <b>Unmapped</b> — the kind has no case in <see cref="PipelineBootstrapToBuilder"/>'s
///     dispatch (an advertised-but-not-installed kind like <c>datadog</c>). The build keeps
///     running; the other sinks wire; the operator sees the skip here instead of guessing
///     why a "live" sink emits nothing.
///   </description></item>
///   <item><description>
///     <b>ProviderUnavailable</b> — the kind IS mapped, but constructing its provider threw
///     an assembly-load failure (the package was removed after the bootstrap was written).
///     That ONE sink degrades to errored; the rest of the pipeline still builds.
///   </description></item>
/// </list>
/// <para>
/// The instance read-model (<c>GET /sinks</c>) derives a per-sink <c>errored</c>/<c>unavailable</c>
/// projection from the same fact (live + not-loaded) at the codec; this diagnostic is the
/// build-side companion that the live host carries so a host-level health probe can read
/// "pipeline is degraded: N sinks unavailable" without re-deriving it.
/// </para>
/// </remarks>
internal sealed record SinkBuildDiagnostics(IReadOnlyList<SkippedSink> Skipped)
{
    /// <summary>An empty diagnostics set — every requested sink wired cleanly.</summary>
    public static readonly SinkBuildDiagnostics None = new(Array.Empty<SkippedSink>());

    /// <summary>True when at least one live sink could not be wired.</summary>
    public bool HasSkips => Skipped.Count > 0;
}

/// <summary>
/// One live sink the build could not wire. <see cref="Kind"/> + <see cref="Name"/> identify
/// it for the operator; <see cref="Reason"/> says why; <see cref="Detail"/> carries the
/// exception message when a provider threw (null for a plain unmapped kind).
/// </summary>
internal sealed record SkippedSink(string Kind, string Name, SinkSkipReason Reason, string? Detail = null);

/// <summary>Why a live sink could not be wired into the live pipeline.</summary>
internal enum SinkSkipReason
{
    /// <summary>The kind has no dispatch mapping (advertised, not installed).</summary>
    Unmapped,

    /// <summary>The kind is mapped but its provider assembly failed to load.</summary>
    ProviderUnavailable,
}
