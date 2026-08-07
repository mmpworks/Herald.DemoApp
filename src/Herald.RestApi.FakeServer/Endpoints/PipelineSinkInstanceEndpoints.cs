using System.Linq;
using System.Text.Json;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/tenants/{tenantId}/pipelines/{pipelineId}/sinks</c> — the configured-sink
/// instance list the Dashboard's <c>pipelineEditStore.sinks</c> array hydrates from.
/// </summary>
/// <remarks>
/// <para>
/// Distinct from <c>GET /api/sinks</c>, which lists what kinds are available. This endpoint lists
/// what is currently attached to the named pipeline. The Dashboard fetches both: catalog for the
/// CatalogRail, instances for the SinksLane.
/// </para>
/// <para>
/// <b>Bootstrap-authoritative (ratified).</b> The instance list is PROJECTED from the pipeline's
/// authoritative <c>bootstrap.sinks[]</c> through <see cref="BootstrapSinkCodec"/> — it is NOT
/// read from the instance store. The store is a write-through cache; the bootstrap is the single
/// source of truth (feedback_json_is_source_of_truth). Projecting on read means the GET set is
/// always exactly the bootstrap set — a hand-edited bootstrap + restart, or any mutation, reflects
/// here with zero store-vs-bootstrap drift. runState (live|test|disabled) rides through verbatim.
/// </para>
/// <para>
/// Returns 404 when the pipeline does not exist; 200 with an empty array when the pipeline exists
/// but has no sinks. "No pipeline" is a fetch error; "no sinks" is a normal state.
/// </para>
/// </remarks>
internal static class PipelineSinkInstanceEndpoints
{
    internal static IEndpointRouteBuilder MapPipelineSinkInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks", (
            string tenantId,
            string pipelineId,
            InMemoryTenantStore tenants,
            SinkCatalog catalog,
            JsonSerializerOptions json) =>
        {
            var tId = new TenantId(tenantId);
            var pId = new PipelineId(pipelineId);

            var pipeline = tenants.SnapshotPipelines(tId)
                .FirstOrDefault(p => p.Id == pId);
            if (pipeline is null)
            {
                return Results.NotFound(new { error = $"Pipeline '{pipelineId}' in tenant '{tenantId}' was not found." });
            }

            // Project the authoritative bootstrap sinks[] -> instance read-model via the codec.
            var sinks = ReadBootstrapSinks(pipeline.ConfigJson, json);
            var instances = BootstrapSinkCodec.ToInstances(sinks, catalog);
            return Results.Ok(instances);
        }).WithTags("PipelineSinkInstances");

        return app;
    }

    /// <summary>
    /// Reads the <c>sinks</c> element out of a pipeline's bootstrap config JSON. Returns null
    /// when the config is empty / unparseable so the projection yields an empty instance list.
    /// </summary>
    private static JsonElement? ReadBootstrapSinks(string? configJson, JsonSerializerOptions json)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return null;
        try
        {
            var storageOptions = StorageJsonOptions.ForStorage(json);
            var bootstrap = JsonSerializer.Deserialize<PipelineBootstrap>(configJson, storageOptions);
            return PipelineBootstrapNormalizer.Normalize(bootstrap ?? new PipelineBootstrap()).Sinks;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
