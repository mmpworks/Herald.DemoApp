using System.Collections.Generic;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Builds a <see cref="LiveViewerStateFile"/> chrome envelope from the in-memory wire
/// <see cref="LiveViewerState"/>. The in-memory state is identity-bearing (the legacy
/// shape <see cref="Testing.PipelineLiveViewerState"/> still holds) — this snapshotter
/// projects it down to the chrome-only file shape: per-name style + active overlay,
/// keyed by the operator-typed name.
/// </summary>
/// <remarks>
/// <para>
/// Used by <see cref="JsonPersistingLiveViewerAdmin"/> after every chrome mutation to
/// produce the bytes that get written to disk. Pure projection; no mutation. The
/// returned envelope's ETag fields mirror the in-memory ETags exactly so a hand-edit
/// of the chrome file that bumps a token can collide with the next CRUD call.
/// </para>
/// </remarks>
internal static class LiveViewerChromeSnapshot
{
    /// <summary>
    /// Projects an in-memory wire <see cref="LiveViewerState"/> into the on-disk chrome
    /// envelope. Identity fields (DTO Id, Name, Priority) are intentionally dropped —
    /// the bootstrap file owns identity, the chrome file owns presentation.
    /// </summary>
    public static LiveViewerStateFile Build(
        TenantId tenantId,
        PipelineId pipelineId,
        LiveViewerState state,
        Dictionary<string, System.Text.Json.JsonElement> enricherConfigsByName,
        System.DateTimeOffset savedAt)
    {
        var levels = new Dictionary<string, LevelChrome>(state.Levels.Count);
        foreach (var l in state.Levels)
        {
            levels[l.Name] = new LevelChrome(l.Style);
        }
        var categories = new Dictionary<string, CategoryChrome>(state.Categories.Count);
        foreach (var c in state.Categories)
        {
            categories[c.Name] = new CategoryChrome(c.Style, c.Active);
        }
        var enrichers = new Dictionary<string, EnricherChrome>(state.Enrichers.Count);
        foreach (var e in state.Enrichers)
        {
            enrichers[e.Name] = new EnricherChrome(e.Style, e.Active);
        }
        return new LiveViewerStateFile
        {
            SchemaVersion = LiveViewerStateFile.CurrentSchemaVersion,
            TenantId = tenantId,
            PipelineId = pipelineId,
            SavedAt = savedAt,
            Levels = levels,
            LevelsETag = state.LevelsETag,
            Categories = categories,
            CategoriesETag = state.CategoriesETag,
            Enrichers = enrichers,
            EnrichersETag = state.EnrichersETag,
            EnricherConfigs = enricherConfigsByName,
        };
    }
}
