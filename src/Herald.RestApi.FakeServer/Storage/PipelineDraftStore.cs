using System;
using System.Collections.Concurrent;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Per-(tenant, pipeline) draft buffer that holds the next config JSON until the operator clicks
/// Publish. Backs the new <c>POST /api/pipeline/{name}/publish</c> endpoint introduced in
/// OSS-INSTALL-EXPERIENCE-PLAN section 5 (Max M6 closure of Nancy C6).
/// </summary>
/// <remarks>
/// <para>
/// The Dashboard edits a pipeline locally as the operator changes sinks/strategy/steps. The draft
/// is captured server-side via <see cref="PutDraft"/> as the operator mutates. The Publish click
/// reads the draft, hands it to the <see cref="InMemoryPipelineAdmin"/> through a normal
/// <c>UpdateAsync</c> call, and clears the draft when the underlying admin accepts.
/// </para>
/// <para>
/// The shape stays minimal because the workflow is minimal: store the JSON, look it up later.
/// Real customer hosts will likely persist drafts through a transactional database; the fake's
/// in-memory dictionary is the shape that interface contract requires, not a full implementation.
/// </para>
/// </remarks>
public sealed class PipelineDraftStore
{
    private readonly ConcurrentDictionary<(TenantId, PipelineId), DraftEntry> _drafts = new();

    /// <summary>Stores or replaces the draft for the named pipeline.</summary>
    public DraftEntry PutDraft(TenantId tenantId, PipelineId pipelineId, string configJson, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(configJson);
        var entry = new DraftEntry(configJson, displayName, DateTimeOffset.UtcNow);
        _drafts[(tenantId, pipelineId)] = entry;
        return entry;
    }

    /// <summary>Looks up the active draft; returns null when nothing is staged.</summary>
    public DraftEntry? TryGet(TenantId tenantId, PipelineId pipelineId) =>
        _drafts.TryGetValue((tenantId, pipelineId), out var entry) ? entry : null;

    /// <summary>Removes the active draft and returns whether one existed.</summary>
    public bool Clear(TenantId tenantId, PipelineId pipelineId) =>
        _drafts.TryRemove((tenantId, pipelineId), out _);

    /// <summary>One staged edit.</summary>
    /// <param name="ConfigJson">The serialized pipeline configuration the operator is about to publish.</param>
    /// <param name="DisplayName">Optional display-name change paired with the config edit.</param>
    /// <param name="DraftedAt">Timestamp the draft was last updated.</param>
    public sealed record DraftEntry(string ConfigJson, string? DisplayName, DateTimeOffset DraftedAt);
}
