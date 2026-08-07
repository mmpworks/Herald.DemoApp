using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps the pipeline-publish endpoint introduced by OSS-INSTALL-EXPERIENCE-PLAN section 5
/// (Max M6, closure of Nancy C6).
/// </summary>
/// <remarks>
/// <para>
/// The Dashboard captures local edits in a per-pipeline draft buffer. When the operator clicks
/// Publish the Dashboard <c>POST</c>s to <c>/api/pipeline/{name}/publish</c> with a body
/// describing the draft. The server merges the draft into the live pipeline, hot-reloads, and
/// returns the new <see cref="Pipeline"/> record.
/// </para>
/// <para>
/// Two routes ship:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <c>PUT /api/tenants/{tenantId}/pipelines/{pipelineId}/draft</c> — stages an edit (Dashboard
///     calls this on every operator mutation; idempotent replace semantics).
///   </description></item>
///   <item><description>
///     <c>POST /api/pipeline/{name}/publish</c> — applies the staged draft, clears the buffer,
///     returns the updated pipeline. The route uses the OSS plan's shape: a single bare
///     <c>{name}</c> segment and the tenant context inferred from the request body or default.
///   </description></item>
/// </list>
/// <para>
/// The tenant-prefixed draft endpoint is the symmetric pair to <c>POST /api/pipeline/{name}/publish</c>;
/// it scopes per-tenant storage cleanly. The publish endpoint stays single-segment to match the
/// shape pinned by section 5; the body carries the tenant identifier.
/// </para>
/// </remarks>
internal static class PipelinePublishEndpoints
{
    internal static IEndpointRouteBuilder MapPipelinePublishEndpoints(this IEndpointRouteBuilder app)
    {
        // Stage a draft. Idempotent replace — calling twice with different bodies leaves the
        // second body as the active draft.
        app.MapPut("/api/tenants/{tenantId}/pipelines/{pipelineId}/draft", (
            string tenantId,
            string pipelineId,
            PipelineDraftRequest request,
            PipelineDraftStore drafts,
            CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var tId = new TenantId(tenantId);
            var pId = new PipelineId(pipelineId);
            var entry = drafts.PutDraft(tId, pId, request.ConfigJson, request.DisplayName);
            return Results.Ok(new PipelineDraftResponse(
                TenantId: tId,
                PipelineId: pId,
                ConfigJson: entry.ConfigJson,
                DisplayName: entry.DisplayName,
                DraftedAt: entry.DraftedAt));
        }).WithTags("PipelinePublish");

        // Read the active draft. Returns 204 No Content when nothing is staged.
        app.MapGet("/api/tenants/{tenantId}/pipelines/{pipelineId}/draft", (
            string tenantId,
            string pipelineId,
            PipelineDraftStore drafts,
            CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var tId = new TenantId(tenantId);
            var pId = new PipelineId(pipelineId);
            var entry = drafts.TryGet(tId, pId);
            return entry is null
                ? Results.NoContent()
                : Results.Ok(new PipelineDraftResponse(
                    TenantId: tId,
                    PipelineId: pId,
                    ConfigJson: entry.ConfigJson,
                    DisplayName: entry.DisplayName,
                    DraftedAt: entry.DraftedAt));
        }).WithTags("PipelinePublish");

        // Publish the staged draft. The {name} segment matches the OSS plan's shape; the body
        // supplies the tenant identifier. Returns the updated pipeline; 404 when no draft is
        // staged; 404 when the pipeline doesn't exist.
        app.MapPost("/api/pipeline/{name}/publish", async (
            string name,
            PipelinePublishRequest request,
            PipelineDraftStore drafts,
            IPipelineAdminApi pipelines,
            CancellationToken ct) =>
        {
            var pId = new PipelineId(name);
            var tId = request.TenantId;

            var draft = drafts.TryGet(tId, pId);
            if (draft is null)
            {
                return Results.NotFound(new { error = $"No draft staged for pipeline '{name}' in tenant '{tId.Value}'." });
            }

            // D3 round-trip: normalize the staged config's sinks[] through the ONE codec
            // before it lands in Pipeline.ConfigJson. Whatever shape the SPA staged — the
            // symmetric editable-config objects OR legacy bare strings — becomes the
            // canonical bootstrap sink shape, which is exactly what GET /sinks and the admin
            // summary read back through ToInstances. Without this, a draft of editable/bare
            // sinks would persist a shape ToInstances can't read, and the admin table would
            // show "no destinations yet" after a save.
            var normalizedConfig = NormalizeDraftSinks(draft.ConfigJson);

            var updated = await pipelines.UpdateAsync(
                tId,
                pId,
                new UpdatePipelineRequest(DisplayName: draft.DisplayName, ConfigJson: normalizedConfig),
                ct).ConfigureAwait(false);

            drafts.Clear(tId, pId);
            return Results.Ok(updated);
        }).WithTags("PipelinePublish");

        return app;
    }

    // Rewrites the staged config's sinks[] into the canonical bootstrap shape through the ONE
    // codec, leaving every other field untouched. The codec tolerates the editable-config
    // objects AND legacy bare strings, so either shape the SPA staged round-trips into the
    // form GET /sinks + the admin summary read. A config with no sinks[] or a malformed blob
    // passes through unchanged — the publish must not crash on a bad draft (defensive posture),
    // and a downstream parse will surface the malformed config honestly.
    private static string NormalizeDraftSinks(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return configJson;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("sinks", out var sinks))
            {
                return configJson;
            }

            // Project sinks[] to the editable shape and straight back to the canonical
            // bootstrap array — an identity round-trip for already-canonical sinks, a heal
            // for editable/bare-string sinks.
            var editable = BootstrapSinkCodec.ToEditableConfig(sinks.Clone());
            var canonicalSinks = BootstrapSinkCodec.ApplyEditableConfig(editable);

            return RewriteSinks(root, canonicalSinks);
        }
        catch (JsonException)
        {
            // Malformed draft — pass through; the persister's own parse surfaces it.
            return configJson;
        }
    }

    // Re-emits the config object with sinks[] replaced by the canonical array, every other
    // property copied verbatim. Kept tiny so the publish body stays a single read.
    private static string RewriteSinks(JsonElement root, JsonElement canonicalSinks)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "sinks", StringComparison.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    canonicalSinks.WriteTo(writer);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>Body for <c>PUT /api/tenants/{tenantId}/pipelines/{pipelineId}/draft</c>.</summary>
/// <param name="ConfigJson">Serialised pipeline config the Dashboard is staging.</param>
/// <param name="DisplayName">Optional display-name change to apply alongside the config edit.</param>
public sealed record PipelineDraftRequest(string ConfigJson, string? DisplayName = null);

/// <summary>Response body for the draft GET/PUT endpoints.</summary>
public sealed record PipelineDraftResponse(
    TenantId TenantId,
    PipelineId PipelineId,
    string ConfigJson,
    string? DisplayName,
    System.DateTimeOffset DraftedAt);

/// <summary>Body for <c>POST /api/pipeline/{name}/publish</c>.</summary>
/// <param name="TenantId">The tenant the named pipeline belongs to.</param>
public sealed record PipelinePublishRequest(TenantId TenantId);
