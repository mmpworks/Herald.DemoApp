using System;
using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Default <see cref="ILiveTenantSource"/>: brings up the single seed tenant from
/// its stored bootstrap, exactly as the single-tenant host did. This keeps the
/// DemoApp the N=1 case of the per-tenant model — one entry in the map, no separate
/// code path.
/// </summary>
/// <remarks>
/// The seed tenant is always admissible (it is <see cref="MMP.Herald.Quick.HeraldTenant.Default"/>
/// when DemoOptions leaves the default, or the configured <c>acme</c> tenant the
/// activation flow can unlock). A two-tenant proof replaces this registration with a
/// source that yields Company A + Company B over the same shared bootstrap.
/// </remarks>
internal sealed class SeedLiveTenantSource : ILiveTenantSource
{
    private readonly InMemoryTenantStore _store;
    private readonly IOptions<FakeServerOptions> _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<SeedLiveTenantSource> _logger;

    public SeedLiveTenantSource(
        InMemoryTenantStore store,
        IOptions<FakeServerOptions> options,
        JsonSerializerOptions jsonOptions,
        ILogger<SeedLiveTenantSource> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _jsonOptions = jsonOptions ?? throw new ArgumentNullException(nameof(jsonOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyList<LiveTenantSpec> Resolve(string loopbackUrl)
    {
        var demo = _options.Value.Demo;
        var bootstrap = ReadSeedBootstrap(demo.SeedTenantId, demo.SeedPipelineId);
        return new[] { new LiveTenantSpec(demo.SeedTenantId.Value, bootstrap) };
    }

    private PipelineBootstrap ReadSeedBootstrap(TenantId tenant, PipelineId pipeline)
    {
        try
        {
            foreach (var p in _store.SnapshotPipelines(tenant))
            {
                if (p.Id != pipeline)
                {
                    continue;
                }
                if (string.IsNullOrWhiteSpace(p.ConfigJson))
                {
                    return new PipelineBootstrap();
                }
                var raw = JsonSerializer.Deserialize<PipelineBootstrap>(p.ConfigJson, _jsonOptions);
                return raw is null ? new PipelineBootstrap() : PipelineBootstrapNormalizer.Normalize(raw);
            }
        }
        catch (Exception ex) when (ex is JsonException or NotFoundException)
        {
            _logger.LogWarning(ex,
                "Failed to read seed bootstrap for {Tenant}/{Pipeline}; starting with empty bootstrap.",
                tenant.Value, pipeline.Value);
        }
        return new PipelineBootstrap();
    }
}
