using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// CRUD endpoints for sink instances attached to a pipeline, plus a per-kind
/// config-schema endpoint the SPA calls when the operator selects a sink from
/// the catalog rail.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> FakeServer-local (not in <c>Herald.RestApi.Contracts</c>).
/// The real Server will ship its own instance-management surface once the
/// contract stabilises; the FakeServer leads as a DemoApp-facing prototype
/// so the SPA can develop the add-sink-from-left-panel flow now.
/// </para>
/// <para>
/// <b>Persistence.</b> Mutations update the in-memory
/// <see cref="PipelineSinkInstanceStore"/> AND mutate the bootstrap JSON's
/// <c>sinks[]</c> array through <see cref="IPipelineConfigPersister"/>. The
/// rebuild coordinator fires on every bootstrap mutation, so a sink add or
/// remove triggers a live pipeline swap — the Herald.OSS runtime picks up
/// the new sink set on the next event.
/// </para>
/// </remarks>
internal static class SinkMutationEndpoints
{
    internal static IEndpointRouteBuilder MapSinkMutationEndpoints(this IEndpointRouteBuilder app)
    {
        // --- Sink instance CRUD on a pipeline ---
        app.MapPost(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks",
            HandleAddSinkAsync)
            .WithTags("PipelineSinkInstances");

        app.MapPut(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks/{sinkId}",
            HandleUpdateSinkAsync)
            .WithTags("PipelineSinkInstances");

        app.MapDelete(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks/{sinkId}",
            HandleDeleteSinkAsync)
            .WithTags("PipelineSinkInstances");

        // --- Editable-config round-trip (D3) ---
        // GET the SYMMETRIC editable sink config: the round-trippable shape the SPA edits and
        // sends back verbatim through the draft → publish path. Reading this and PUT-ing it
        // straight back is an identity round-trip, so editing sinks RESTORES them rather than
        // wiping them. The SPA reads THIS shape instead of inventing bare-string entries.
        app.MapGet(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks/editable-config",
            HandleGetEditableConfig)
            .WithTags("PipelineSinkInstances");

        // --- Per-kind config schema ---
        app.MapGet(
            "/api/sinks/{kindKey}/config-schema",
            HandleGetConfigSchema)
            .WithTags("SinkCatalog");

        // --- Install (NuGet pull simulation): advertised -> loaded ---
        // SEPARATE from adding to a pipeline. Installing makes the provider available;
        // the operator then adds it to a pipeline (in TEST) as a distinct action.
        app.MapPost(
            "/api/sinks/{kindKey}/install",
            HandleInstallSink)
            .WithTags("SinkCatalog");

        return app;
    }

    // --- POST /sinks — add a new sink instance ---

    private static async Task<IResult> HandleAddSinkAsync(
        string tenantId,
        string pipelineId,
        [FromBody] AddSinkRequest request,
        PipelineSinkInstanceStore instanceStore,
        SinkCatalog catalog,
        IPipelineConfigPersister persister,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.KindKey))
        {
            return Results.BadRequest(new { error = "kindKey is required." });
        }

        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);
        var catalogEntry = catalog.TryGetEntry(request.KindKey);

        var instance = SinkInstanceFactory.Create(
            request.KindKey,
            request.Name ?? catalogEntry?.DisplayName ?? request.KindKey,
            catalogEntry,
            request.Config);

        instanceStore.Add(tId, pId, instance);

        // ONE write path (R3): persist the WHOLE instance set through the codec, exactly like
        // update/delete. The new sink is TEST (not wired) until set Live, so the bootstrap
        // grows by exactly one not-emitting entry — no phantom wiring of other instances.
        await PersistCurrentSinkList(instanceStore, persister, tId, pId, ct).ConfigureAwait(false);

        return Results.Created($"/api/tenants/{tenantId}/pipelines/{pipelineId}/sinks/{instance.Id}", instance);
    }

    // --- PUT /sinks/{sinkId} — update a sink's config ---

    private static async Task<IResult> HandleUpdateSinkAsync(
        string tenantId,
        string pipelineId,
        string sinkId,
        [FromBody] UpdateSinkRequest request,
        PipelineSinkInstanceStore instanceStore,
        IPipelineConfigPersister persister,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);

        var updated = instanceStore.Update(tId, pId, sinkId, existing =>
        {
            var newName = string.IsNullOrWhiteSpace(request.Name) ? existing.Name : request.Name;
            var newRunState = string.IsNullOrWhiteSpace(request.RunState) ? existing.RunState : request.RunState;
            var newFields = request.Config is { Count: > 0 }
                ? OverlayFields(existing.Fields, request.Config)
                : existing.Fields;
            return existing with
            {
                Name = newName,
                RunState = newRunState,
                // B-9: TestMode must track RunState, not the create-time value. A sink
                // promoted to "live" is wired and must report TestMode=false. Computed the
                // same way BootstrapSinkCodec.FromBootstrap does (test => true) so the
                // update-path instance and the GET reprojection never disagree.
                TestMode = string.Equals(newRunState, BootstrapSinkCodec.Test, StringComparison.OrdinalIgnoreCase),
                Fields = newFields,
                Customised = request.Config is { Count: > 0 } || existing.Customised,
            };
        });

        if (updated is null)
        {
            return Results.NotFound(new { error = $"Sink '{sinkId}' not found." });
        }

        // Persist so rebuild coordinator fires. The bootstrap sinks array is
        // name-keyed by kind + name; a full Replace is simplest because the
        // in-memory store is already updated.
        await PersistCurrentSinkList(instanceStore, persister, tId, pId, ct).ConfigureAwait(false);
        return Results.Ok(updated);
    }

    // --- DELETE /sinks/{sinkId} ---

    private static async Task<IResult> HandleDeleteSinkAsync(
        string tenantId,
        string pipelineId,
        string sinkId,
        PipelineSinkInstanceStore instanceStore,
        IPipelineConfigPersister persister,
        CancellationToken ct)
    {
        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);

        if (!instanceStore.Remove(tId, pId, sinkId))
        {
            // Idempotent: return 204 even when the sink didn't exist (same
            // posture the level DELETE uses per the existing REST contract).
            return Results.NoContent();
        }

        await PersistCurrentSinkList(instanceStore, persister, tId, pId, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    // --- GET /sinks/editable-config — the symmetric round-trip read ---

    /// <summary>
    /// Returns the pipeline's sinks in the SYMMETRIC editable-config shape. The SPA reads this,
    /// edits it, and sends it back through <c>PUT .../draft</c> + <c>POST /api/pipeline/{name}/publish</c>;
    /// the publish path round-trips it through the codec so editing sinks restores them. Reads the
    /// AUTHORITATIVE bootstrap (the pipeline's ConfigJson), not the instance store, so the editable
    /// view is a pure function of what is actually persisted. A pipeline with no sinks (or a
    /// malformed config blob) yields an empty list rather than a 500 — the editor is the public
    /// surface and must not crash on a bad config.
    /// </summary>
    private static IResult HandleGetEditableConfig(
        string tenantId,
        string pipelineId,
        InMemoryTenantStore tenants)
    {
        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);

        var pipeline = tenants.SnapshotPipelines(tId)
            .FirstOrDefault(p => p.Id == pId);
        if (pipeline is null)
        {
            return Results.NotFound(new { error = $"Pipeline '{pipelineId}' not found in tenant '{tenantId}'." });
        }

        var editable = ReadEditableSinks(pipeline.ConfigJson);
        return Results.Ok(new EditableSinkConfigResponse(
            TenantId: tId,
            PipelineId: pId,
            Sinks: editable));
    }

    // Parses the authoritative bootstrap sinks[] out of the pipeline's ConfigJson and projects
    // it to the editable shape. Tolerant: empty / malformed config yields an empty list so the
    // editor surface never 500s on a bad config blob (the defensive-programming direction).
    private static IReadOnlyList<EditableSink> ReadEditableSinks(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return Array.Empty<EditableSink>();
        }
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            JsonElement? sinks = doc.RootElement.TryGetProperty("sinks", out var s) ? s.Clone() : null;
            return BootstrapSinkCodec.ToEditableConfig(sinks);
        }
        catch (JsonException)
        {
            return Array.Empty<EditableSink>();
        }
    }

    // --- GET /sinks/{kindKey}/config-schema ---

    private static IResult HandleGetConfigSchema(
        string kindKey,
        SinkCatalog catalog)
    {
        var entry = catalog.TryGetEntry(kindKey);
        if (entry is null)
        {
            return Results.NotFound(new { error = $"Sink kind '{kindKey}' not found in catalog." });
        }
        return Results.Ok(new SinkConfigSchemaResponse(
            KindKey: entry.KindKey,
            DisplayName: entry.DisplayName,
            CapabilityYaml: entry.CapabilityYaml,
            FormSchema: entry.FormSchema));
    }

    // --- POST /sinks/{kindKey}/install — advertised -> loaded (NuGet pull) ---

    /// <summary>
    /// Simulates installing a sink's NuGet package: promotes the kind from ADVERTISED to
    /// LOADED in the catalog so its provider is now available. This does NOT add the sink
    /// to any pipeline — that is a separate POST /sinks. Idempotent: installing an
    /// already-loaded kind returns 200 with the loaded entry.
    /// </summary>
    private static IResult HandleInstallSink(
        string kindKey,
        SinkCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(kindKey))
        {
            return Results.BadRequest(new { error = "kindKey is required." });
        }

        var loaded = catalog.Install(kindKey);
        if (loaded is null)
        {
            return Results.NotFound(new { error = $"Sink kind '{kindKey}' is not in the catalog (neither loaded nor advertised)." });
        }

        return Results.Ok(new SinkInstallResponse(
            KindKey: loaded.KindKey,
            DisplayName: loaded.DisplayName,
            PackageId: loaded.PackageId,
            Status: "loaded"));
    }

    // --- Bootstrap persistence helpers ---

    /// <summary>
    /// Snapshots the current in-memory sink list and writes it into the
    /// bootstrap's <c>Sinks</c> field (a pass-through <see cref="JsonElement"/>).
    /// One round-trip — the rebuild coordinator fires once and the pipeline
    /// picks up the full new sink set.
    /// </summary>
    private static async Task PersistCurrentSinkList(
        PipelineSinkInstanceStore instanceStore,
        IPipelineConfigPersister persister,
        TenantId tId, PipelineId pId, CancellationToken ct)
    {
        // ONE write path: project the current instance read-model back to the authoritative
        // bootstrap sinks[] through the codec. The instance store is itself a projection of
        // the bootstrap (seed + GET derive it), so this round-trips a consistent shape — the
        // bootstrap never grows phantom sinks. runState rides as the tri-state (S3); only
        // live entries are wired by the builder.
        //
        // Snapshot INSIDE the mutator so it runs under the persister's per-pipeline gate.
        // Snapshotting outside the gate opened a lost-update window: a stale snapshot taken
        // before the gate could be the last to write and clobber a concurrent add. Reading
        // the store under the gate guarantees every persisted set is the latest, so 8
        // concurrent adds all survive in ConfigJson (which GET /sinks reprojects from).
        await persister.MutateAsync(tId, pId,
            current => current with
            {
                Sinks = BootstrapSinkCodec.ToBootstrapArray(instanceStore.SnapshotFor(tId, pId)),
            },
            ct).ConfigureAwait(false);
    }


    /// <summary>
    /// Overlays operator-supplied config values on top of the existing field
    /// set. Fields the operator didn't supply keep their current value; new
    /// keys the operator supplied that don't match an existing field become
    /// new <c>text</c> fields so the round-trip preserves arbitrary config.
    /// </summary>
    private static IReadOnlyList<SinkInstanceField> OverlayFields(
        IReadOnlyList<SinkInstanceField> existing,
        IReadOnlyDictionary<string, object?> overlay)
    {
        var result = new List<SinkInstanceField>(existing.Count + overlay.Count);
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in existing)
        {
            if (overlay.TryGetValue(field.Id, out var newValue))
            {
                result.Add(field with { Value = newValue });
                consumed.Add(field.Id);
            }
            else
            {
                result.Add(field);
            }
        }
        foreach (var kvp in overlay)
        {
            if (!consumed.Contains(kvp.Key))
            {
                result.Add(new SinkInstanceField(
                    Id: kvp.Key,
                    Kind: "text",
                    Label: kvp.Key,
                    Value: kvp.Value));
            }
        }
        return result;
    }
}

// --- DTOs (FakeServer-local) ---

/// <summary>
/// Request body for <c>POST /api/tenants/{t}/pipelines/{p}/sinks</c>.
/// </summary>
internal sealed record AddSinkRequest(
    string KindKey,
    string? Name = null,
    IReadOnlyDictionary<string, object?>? Config = null);

/// <summary>
/// Request body for <c>PUT /api/tenants/{t}/pipelines/{p}/sinks/{sinkId}</c>.
/// All fields optional — only supplied fields are applied.
/// </summary>
internal sealed record UpdateSinkRequest(
    string? Name = null,
    IReadOnlyDictionary<string, object?>? Config = null,
    string? RunState = null);

/// <summary>
/// Response body for <c>GET /api/sinks/{kindKey}/config-schema</c>.
/// Returns the raw CAPABILITY.yaml + FormSchema so the SPA can parse
/// the <c>dashboard_config</c> section client-side without requiring
/// a YAML parser on the server.
/// </summary>
internal sealed record SinkConfigSchemaResponse(
    string KindKey,
    string DisplayName,
    string? CapabilityYaml,
    string? FormSchema);

/// <summary>
/// Response body for <c>POST /api/sinks/{kindKey}/install</c>. Confirms the kind is now
/// loaded (provider available). Distinct from adding the sink to a pipeline.
/// </summary>
internal sealed record SinkInstallResponse(
    string KindKey,
    string DisplayName,
    string PackageId,
    string Status);

/// <summary>
/// Response body for <c>GET /api/tenants/{t}/pipelines/{p}/sinks/editable-config</c>. Carries
/// the SYMMETRIC editable sink list the SPA edits and sends back through the draft → publish
/// path. The <c>sinks</c> array IS the round-trippable shape — the SPA stages exactly this
/// list (inside the published <c>configJson.sinks</c>) and the codec round-trips it cleanly.
/// </summary>
/// <param name="TenantId">The tenant the pipeline belongs to.</param>
/// <param name="PipelineId">The pipeline whose sinks these are.</param>
/// <param name="Sinks">The editable sink list — read it, edit it, send it straight back.</param>
public sealed record EditableSinkConfigResponse(
    TenantId TenantId,
    PipelineId PipelineId,
    IReadOnlyList<EditableSink> Sinks);

/// <summary>
/// Factory that produces <see cref="SinkInstance"/> records from a catalog
/// entry + operator-supplied config. Centralises the id-generation +
/// default-population logic so the POST endpoint and any future seeder
/// call the same code.
/// </summary>
internal static class SinkInstanceFactory
{
    /// <summary>
    /// Creates a new <see cref="SinkInstance"/> with a generated id,
    /// default <c>RunState = "test"</c> (Echo G1.5 — a newly added sink does NOT emit to
    /// the live pipeline until the operator promotes it to Live), and fields populated
    /// from the catalog entry's shape or from the operator's supplied config values.
    /// </summary>
    public static SinkInstance Create(
        string kindKey,
        string name,
        SinkCatalogEntry? catalogEntry,
        IReadOnlyDictionary<string, object?>? config)
    {
        // Id = name: aligns the factory-created instance with the codec projection
        // (BootstrapSinkCodec.FromBootstrap sets Id = parsed.Name). The instance store
        // and GET /sinks must share ONE id space (the sink NAME) so PUT/DELETE — which
        // address the store by the URL sinkId the SPA derives from the name-keyed GET —
        // resolve the same entry the POST created. A guid id diverged the two spaces and
        // 404'd every edit/delete of a freshly added sink.
        var id = name;
        var displayName = catalogEntry?.DisplayName ?? kindKey;
        var tier = catalogEntry?.MinimumEdition ?? "Community";
        var registered = catalogEntry is not null;

        var fields = new List<SinkInstanceField>();
        if (config is { Count: > 0 })
        {
            foreach (var kvp in config)
            {
                fields.Add(new SinkInstanceField(
                    Id: kvp.Key,
                    Kind: "text",
                    Label: kvp.Key,
                    Value: kvp.Value));
            }
        }

        return new SinkInstance(
            Id: id,
            Name: name,
            Kind: "sink",
            SinkKind: kindKey,
            Icon: ResolveIcon(kindKey),
            Tier: tier,
            // New sinks start in TEST: visible + configurable, but NOT emitting to the
            // live pipeline until the operator sets Live (which triggers a hot-swap).
            RunState: "test",
            TestMode: true,
            Domain: ResolveDomain(kindKey),
            Scope: "tenant",
            Customised: config is { Count: > 0 },
            Registered: registered,
            Status: registered ? "loaded" : "advertised",
            Summary: $"{displayName} sink",
            PerSecond: 0,
            PackageId: catalogEntry?.PackageId,
            PackageVersion: null,
            Fields: fields);
    }

    /// <summary>
    /// Maps a sink kind key to an icon key the Dashboard resolves. Falls back
    /// to "plug" for unknown kinds so the SPA always renders something.
    /// </summary>
    private static string ResolveIcon(string kindKey) => kindKey switch
    {
        "herald.console" => "terminal",
        "http_json" => "globe",
        "tcp_jsonline" or "udp_jsonline" => "network",
        "elasticsearch" => "search",
        "slack_webhook" or "generic_webhook" => "bell",
        _ => "plug",
    };

    /// <summary>
    /// Maps a sink kind key to a capability domain for grouping.
    /// </summary>
    private static string ResolveDomain(string kindKey) => kindKey switch
    {
        "herald.console" or "text_file" or "json_file" or "protobuf_file" => "io",
        "http_json" or "tcp_jsonline" or "udp_jsonline" or "elasticsearch" or "otlp_json" or "otlp_protobuf" => "observability",
        "slack_webhook" or "generic_webhook" or "email" => "alerting",
        "signalFx" or "datadog" => "observability",
        _ => "io",
    };
}
