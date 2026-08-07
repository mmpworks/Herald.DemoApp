using System;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Herald.RestApi.Host.Sse;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Http;

namespace Herald.RestApi.FakeServer.Sse;

/// <summary>
/// Decorator over <see cref="ILiveViewerAdminApi"/> that publishes a
/// <see cref="ConfigChangeEventEnvelope"/> into <see cref="EventStreamBuffer"/> after every
/// successful mutation. Implements live-viewer-port-plan §4's B3 SSE-on-PATCH broadcast.
/// </summary>
/// <remarks>
/// <para>
/// CUPID-Composable: the broadcaster knows nothing about the underlying store — it only
/// knows the <see cref="ILiveViewerAdminApi"/> contract. Failures inside the inner call
/// (NotFound / Conflict / Validation exceptions) propagate unchanged with no event published;
/// only 2xx-equivalent (no-throw) outcomes trigger a broadcast. That matches the §4 contract:
/// "on every successful PATCH."
/// </para>
/// <para>
/// The ETag carried in the envelope is read from the per-pipeline state AFTER the inner call
/// returns (under no lock — the read is best-effort cross-tab metadata, not authoritative state).
/// SPAs that need the canonical value still GET the pipeline; this hint just lets them fast-path
/// the If-Match cache when they trust the FakeServer's single-writer property.
/// </para>
/// </remarks>
public sealed class LiveViewerConfigChangeBroadcaster : ILiveViewerAdminApi
{
    /// <summary>
    /// Request-header name SPA tabs stamp with a per-tab origin token (typically a UUID).
    /// Captured into <see cref="ConfigChangeEventEnvelope.OriginToken"/> so the originating
    /// tab can drop self-echoes from the SSE fan-out without re-hydrating.
    /// </summary>
    public const string OriginTokenHeader = "X-Herald-Origin-Tab";

    private readonly ILiveViewerAdminApi _inner;
    private readonly EventStreamBuffer _buffer;
    private readonly InMemoryTenantStore _store;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly TimeProvider _clock;
    private long _sequence;

    /// <summary>Creates a broadcaster wrapping <paramref name="inner"/>.</summary>
    /// <param name="inner">The underlying live-viewer admin implementation.</param>
    /// <param name="buffer">SSE fanout buffer the envelopes publish into.</param>
    /// <param name="store">
    /// Backing store used to read the post-mutation ETag for the broadcast envelope.
    /// Same instance the <paramref name="inner"/> mutates.
    /// </param>
    /// <param name="httpContextAccessor">
    /// Optional accessor used to read the <see cref="OriginTokenHeader"/> off the inbound request
    /// so the broadcast envelope can carry it. Null in unit tests / non-HTTP entry points; in
    /// that case <see cref="ConfigChangeEventEnvelope.OriginToken"/> stays null and SPA self-echo
    /// dedup falls back to its <c>(kind, resourceId, scope)</c> pending-queue match.
    /// </param>
    /// <param name="clock">Optional clock for envelope timestamps; defaults to system.</param>
    public LiveViewerConfigChangeBroadcaster(
        ILiveViewerAdminApi inner,
        EventStreamBuffer buffer,
        InMemoryTenantStore store,
        IHttpContextAccessor? httpContextAccessor = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _buffer = buffer;
        _store = store;
        _httpContextAccessor = httpContextAccessor;
        _clock = clock ?? TimeProvider.System;
    }

    // --- Read (pass-through; no broadcast on reads) -----------------------

    /// <inheritdoc/>
    public Task<LiveViewerState> GetAsync(
        TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
        => _inner.GetAsync(tenantId, pipelineId, ct);

    // --- Per-level admin --------------------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> SetLevelStyleAsync(
        TenantId tenantId, PipelineId pipelineId, LevelId levelId,
        UpdateLevelStyleRequest request, CancellationToken ct)
    {
        var result = await _inner.SetLevelStyleAsync(tenantId, pipelineId, levelId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "update", levelId.Value, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetMinLevelAsync(
        TenantId tenantId, PipelineId pipelineId,
        SetMinLevelRequest request, CancellationToken ct)
    {
        var result = await _inner.SetMinLevelAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "set-min", resourceId: null, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetFlightRecorderAsync(
        TenantId tenantId, PipelineId pipelineId,
        SetFlightRecorderRequest request, CancellationToken ct)
    {
        var result = await _inner.SetFlightRecorderAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "set-flight-recorder", resourceId: null, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> ReorderLevelsAsync(
        TenantId tenantId, PipelineId pipelineId,
        ReorderLevelsRequest request, CancellationToken ct)
    {
        var result = await _inner.ReorderLevelsAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "reorder", resourceId: null, etag: ReadLevelsETag(tenantId, pipelineId));
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> CreateLevelAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateLevelRequest request, CancellationToken ct)
    {
        var result = await _inner.CreateLevelAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "create", resourceId: request.Name, etag: ReadLevelsETag(tenantId, pipelineId));
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteLevelAsync(
        TenantId tenantId, PipelineId pipelineId, LevelId levelId,
        DeleteLevelRequest request, CancellationToken ct)
    {
        var result = await _inner.DeleteLevelAsync(tenantId, pipelineId, levelId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "level", "delete", levelId.Value, etag: ReadLevelsETag(tenantId, pipelineId));
        return result;
    }

    // --- Per-category admin -----------------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> SetCategoryStyleAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        UpdateCategoryStyleRequest request, CancellationToken ct)
    {
        var result = await _inner.SetCategoryStyleAsync(tenantId, pipelineId, categoryId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "category", "update", categoryId.Value, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetCategoryActiveAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        SetCategoryActiveRequest request, CancellationToken ct)
    {
        var result = await _inner.SetCategoryActiveAsync(tenantId, pipelineId, categoryId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "category", "update", categoryId.Value, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> CreateCategoryAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateCategoryRequest request, CancellationToken ct)
    {
        var result = await _inner.CreateCategoryAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "category", "create", resourceId: request.Name, etag: ReadCategoriesETag(tenantId, pipelineId));
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteCategoryAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        DeleteCategoryRequest request, CancellationToken ct)
    {
        var result = await _inner.DeleteCategoryAsync(tenantId, pipelineId, categoryId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "category", "delete", categoryId.Value, etag: ReadCategoriesETag(tenantId, pipelineId));
        return result;
    }

    // --- Per-enricher admin -----------------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> SetEnricherStyleAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        UpdateEnricherStyleRequest request, CancellationToken ct)
    {
        var result = await _inner.SetEnricherStyleAsync(tenantId, pipelineId, enricherId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "enricher", "update", enricherId.Value, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetEnricherActiveAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        SetEnricherActiveRequest request, CancellationToken ct)
    {
        var result = await _inner.SetEnricherActiveAsync(tenantId, pipelineId, enricherId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "enricher", "update", enricherId.Value, etag: null);
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> CreateEnricherAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateEnricherRequest request, CancellationToken ct)
    {
        var result = await _inner.CreateEnricherAsync(tenantId, pipelineId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "enricher", "create", resourceId: request.Name, etag: ReadEnrichersETag(tenantId, pipelineId));
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteEnricherAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        DeleteEnricherRequest request, CancellationToken ct)
    {
        var result = await _inner.DeleteEnricherAsync(tenantId, pipelineId, enricherId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "enricher", "delete", enricherId.Value, etag: ReadEnrichersETag(tenantId, pipelineId));
        return result;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetEnricherConfigAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        UpdateEnricherConfigRequest request, CancellationToken ct)
    {
        var result = await _inner.SetEnricherConfigAsync(tenantId, pipelineId, enricherId, request, ct)
            .ConfigureAwait(false);
        Broadcast(tenantId, pipelineId, "enricher", "set-config", enricherId.Value, etag: null);
        return result;
    }

    // --- helpers ----------------------------------------------------------

    /// <summary>
    /// Publishes one <see cref="ConfigChangeEventEnvelope"/> into the SSE buffer. The envelope's
    /// EventId is a monotonic counter so SPA subscribers can dedupe under reconnect-replay.
    /// </summary>
    private void Broadcast(
        TenantId tenantId, PipelineId pipelineId,
        string resourceKind, string verb, string? resourceId, string? etag)
    {
        var envelope = new ConfigChangeEventEnvelope
        {
            EventId = "cfg-" + Interlocked.Increment(ref _sequence).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Timestamp = _clock.GetUtcNow(),
            TenantId = tenantId,
            PipelineId = pipelineId,
            ResourceKind = resourceKind,
            Verb = verb,
            ResourceId = resourceId,
            ETag = etag,
            OriginToken = ReadOriginToken(),
        };
        _buffer.Publish(envelope);
    }

    /// <summary>
    /// Reads <see cref="OriginTokenHeader"/> off the current request, when available. Returns
    /// null when there is no ambient HTTP context (unit tests, non-HTTP callers) or the header
    /// was absent. Empty / whitespace values normalise to null.
    /// </summary>
    private string? ReadOriginToken()
    {
        var headers = _httpContextAccessor?.HttpContext?.Request?.Headers;
        if (headers is null) return null;
        var raw = headers[OriginTokenHeader].ToString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    // The ETag accessors below run through SeedLiveViewerState because the
    // store's per-pipeline state record is internal — the seed builder is the
    // public read surface Glenn shipped for this purpose.

    private string? ReadLevelsETag(TenantId tenantId, PipelineId pipelineId) =>
        TryReadETag(tenantId, pipelineId, seed => seed.LevelsETag);

    private string? ReadCategoriesETag(TenantId tenantId, PipelineId pipelineId) =>
        TryReadETag(tenantId, pipelineId, seed => seed.CategoriesETag);

    private string? ReadEnrichersETag(TenantId tenantId, PipelineId pipelineId) =>
        TryReadETag(tenantId, pipelineId, seed => seed.EnrichersETag);

    private string? TryReadETag(
        TenantId tenantId, PipelineId pipelineId,
        Func<LiveViewerSeedBuilder, ETag> selector)
    {
        // The ETag read is best-effort metadata for cross-tab routing. If the pipeline was
        // deleted between the inner call and this read, swallow and emit a null ETag rather
        // than masking a successful mutation.
        try
        {
            ETag captured = default;
            _store.SeedLiveViewerState(tenantId, pipelineId, seed => captured = selector(seed));
            return captured.Value;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }
}
