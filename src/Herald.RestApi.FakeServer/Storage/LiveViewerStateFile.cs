using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// On-disk envelope for the per-pipeline LIVE VIEWER CHROME — the optional style +
/// active overlay the operator manages through the SPA. Sibling to
/// <see cref="PipelineConfigFile"/> (the QuickLogBuilder-producible bootstrap).
/// </summary>
/// <remarks>
/// <para>
/// <b>Chrome only — identity lives in the bootstrap.</b> Per the
/// project-pipeline-json-bootstrap-chrome-split memory rule:
/// </para>
/// <list type="bullet">
///   <item><description><b>In the bootstrap:</b> the ordered NAME arrays for levels,
///     categories, enrichers; the minimumLevel name pointer; the flightRecorder
///     name pointer. Those fields determine pipeline BEHAVIOR.</description></item>
///   <item><description><b>In this chrome envelope:</b> per-name style + active flag. Pure
///     operator-UX. A pipeline with no chrome file works fine — the SPA renders
///     defaults until the operator picks colors.</description></item>
/// </list>
/// <para>
/// <b>NAME-keyed maps:</b> the three collections are dictionaries keyed by the
/// operator-typed name. Lookups join against <see cref="PipelineBootstrap.Levels"/>
/// etc. at hydration. Entries with no matching bootstrap name are harmless dead
/// data — preserved on disk (the operator may bring the name back) and ignored when
/// the in-memory wire snapshot is built.
/// </para>
/// <para>
/// <b>What survives a chrome-file delete:</b> the bootstrap retains the operator's
/// levels / categories / enrichers and the pipeline keeps running. Default styles
/// render in the SPA. Operators can rebuild the chrome by re-styling through the
/// Settings dialog.
/// </para>
/// <para>
/// <b>Schema version contract:</b> a future binary that bumps <see cref="SchemaVersion"/>
/// to 2 MUST be able to read a v1 file or refuse and fall back to defaults without
/// overwriting the file. The current v1 reader refuses anything that is not
/// <see cref="CurrentSchemaVersion"/> and falls back; it preserves the file so a later
/// binary can read it.
/// </para>
/// </remarks>
internal sealed record LiveViewerStateFile
{
    /// <summary>Schema version the current binary writes. v1 = initial release.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The schema version embedded in this file.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>The tenant id the file's path encodes.</summary>
    public TenantId TenantId { get; init; }

    /// <summary>The pipeline id the file's path encodes.</summary>
    public PipelineId PipelineId { get; init; }

    /// <summary>UTC instant the most recent mutation finished writing.</summary>
    public DateTimeOffset SavedAt { get; init; }

    /// <summary>Per-level chrome keyed by level NAME (case-sensitive, exact match).</summary>
    public Dictionary<string, LevelChrome> Levels { get; init; } = new();

    /// <summary>Opaque list-version token for level reorder + delete optimistic-concurrency.</summary>
    public ETag LevelsETag { get; init; }

    /// <summary>Per-category chrome keyed by category NAME.</summary>
    public Dictionary<string, CategoryChrome> Categories { get; init; } = new();

    /// <summary>Opaque list-version token for category delete optimistic-concurrency.</summary>
    public ETag CategoriesETag { get; init; }

    /// <summary>Per-enricher chrome keyed by enricher NAME.</summary>
    public Dictionary<string, EnricherChrome> Enrichers { get; init; } = new();

    /// <summary>Opaque list-version token for enricher delete optimistic-concurrency.</summary>
    public ETag EnrichersETag { get; init; }

    /// <summary>
    /// Per-enricher opaque config blobs keyed by enricher NAME. ServerOSS treats the body
    /// as pass-through; ServerPro validates against the enricher's metadata schema.
    /// </summary>
    public Dictionary<string, JsonElement> EnricherConfigs { get; init; } = new();
}

/// <summary>Chrome overlay for a single level: style only (identity lives in bootstrap).</summary>
internal sealed record LevelChrome(LevelStyle Style);

/// <summary>Chrome overlay for a single category: style + active toggle.</summary>
internal sealed record CategoryChrome(CategoryStyle Style, bool Active);

/// <summary>Chrome overlay for a single enricher: style + active toggle.</summary>
internal sealed record EnricherChrome(EnricherStyle Style, bool Active);
