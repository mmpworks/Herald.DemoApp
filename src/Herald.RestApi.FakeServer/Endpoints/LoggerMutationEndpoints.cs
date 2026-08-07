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
using MMP.Herald.Configuration;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// CRUD endpoints for logger instances in a pipeline's bootstrap.loggers[] array.
///
/// POST adds a logger entry with default config; DELETE removes it by kind.
/// Both mutate the bootstrap JSON through <see cref="IPipelineConfigPersister"/>
/// so the rebuild coordinator fires and the live pipeline picks up the change.
///
/// Per the project-pipeline-logger-uniqueness-rule, each kind can appear at most
/// once in the pipeline. POST rejects duplicates; DELETE identifies by kind (not
/// by instance name) because uniqueness pins kind to one entry.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> FakeServer-local (not in Herald.RestApi.Contracts). Same pattern
/// as <see cref="SinkMutationEndpoints"/> — the FakeServer leads as a DemoApp-facing
/// prototype so the SPA can develop the drag-to-add / delete-from-chain flow now.
/// </para>
/// </remarks>
internal static class LoggerMutationEndpoints
{
    internal static IEndpointRouteBuilder MapLoggerMutationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/loggers",
            HandleAddLoggerAsync)
            .WithTags("PipelineLoggerInstances");

        app.MapDelete(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/loggers/{kind}",
            HandleDeleteLoggerAsync)
            .WithTags("PipelineLoggerInstances");

        // Generic per-logger config: PUT the kind-specific config bag onto the
        // bootstrap loggers[] entry for {kind}. The build path reads it and calls the
        // matching QuickLogBuilder method. First consumer: filtering -> sampling.
        app.MapPut(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/loggers/{kind}/config",
            HandleSetLoggerConfigAsync)
            .WithTags("PipelineLoggerInstances");

        return app;
    }

    // --- POST /loggers — add a logger entry to bootstrap.loggers[] ---

    private static async Task<IResult> HandleAddLoggerAsync(
        string tenantId,
        string pipelineId,
        [FromBody] AddLoggerRequest request,
        IPipelineConfigPersister persister,
        InMemoryTenantStore store,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Kind))
        {
            return Results.BadRequest(new { error = "kind is required." });
        }

        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);

        // Validate: the kind must be a registered PipelineStep.
        var step = PipelineStep.FromName(request.Kind);
        if (step is null)
        {
            return Results.BadRequest(new { error = $"Unknown logger kind '{request.Kind}'." });
        }

        // Check uniqueness: at most one entry per kind.
        var duplicate = false;
        await persister.MutateAsync(tId, pId,
            current =>
            {
                var normalized = PipelineBootstrapNormalizer.Normalize(current);

                foreach (var existing in normalized.Loggers)
                {
                    if (string.Equals(existing.Kind, request.Kind, StringComparison.OrdinalIgnoreCase))
                    {
                        duplicate = true;
                        return current; // No mutation — return unchanged.
                    }
                }

                // Build a default entry. Use the step's name for both Kind and Name;
                // flight-recorder gets special defaults matching the seed convention.
                var entry = new LoggerEntry
                {
                    Kind = step.Name,
                    Name = step.Name.Length > 0
                        ? char.ToLowerInvariant(step.Name[0]) + step.Name[1..]
                        : step.Name,
                    Enabled = true,
                };

                var loggers = new List<LoggerEntry>(normalized.Loggers.Count + 1);
                loggers.AddRange(normalized.Loggers);
                loggers.Add(entry);

                return normalized with { Loggers = loggers };
            },
            ct).ConfigureAwait(false);

        if (duplicate)
        {
            return Results.Conflict(new { error = $"Logger kind '{request.Kind}' is already in the pipeline." });
        }

        // Keep the live-viewer read model in step with loggers[] (the source of truth):
        // adding the FR logger makes the FR pill present. The hydrator recomputes this
        // from loggers[] on the next boot; this sync covers the live session.
        if (string.Equals(request.Kind, LoggerKinds.FlightRecorder, StringComparison.OrdinalIgnoreCase))
        {
            SyncFlightRecorderPresent(store, tId, pId, present: true);
        }

        return Results.Created(
            $"/api/tenants/{tenantId}/pipelines/{pipelineId}/loggers/{request.Kind}",
            new { kind = request.Kind, status = "added" });
    }

    // --- DELETE /loggers/{kind} — remove a logger entry by kind ---

    private static async Task<IResult> HandleDeleteLoggerAsync(
        string tenantId,
        string pipelineId,
        string kind,
        IPipelineConfigPersister persister,
        InMemoryTenantStore store,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return Results.BadRequest(new { error = "kind is required." });
        }

        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);

        await persister.MutateAsync(tId, pId,
            current =>
            {
                var normalized = PipelineBootstrapNormalizer.Normalize(current);
                var remaining = new List<LoggerEntry>(normalized.Loggers.Count);

                foreach (var entry in normalized.Loggers)
                {
                    if (!string.Equals(entry.Kind, kind, StringComparison.OrdinalIgnoreCase))
                    {
                        remaining.Add(entry);
                    }
                }

                var result = normalized with { Loggers = remaining };

                // Fan-Out (SafeCompositeLogger) is what allows MULTIPLE sinks. Deleting it
                // drops the pipeline to a single sink slot, so reconcile sinks[] to the
                // FIRST entry only - the rest cannot be wired without Fan-Out and would
                // otherwise be silently ignored at build, leaving the persisted sinks[]
                // lying about what the pipeline actually does. Trimming here keeps the
                // bootstrap honest: it stores exactly the one sink that survives.
                if (string.Equals(kind, LoggerKinds.FanOut, StringComparison.OrdinalIgnoreCase))
                {
                    result = result with { Sinks = TrimSinksToFirst(result.Sinks) };
                }

                return result;
            },
            ct).ConfigureAwait(false);

        // Keep the live-viewer read model in step with loggers[]: removing the FR
        // logger clears the FR pill. loggers[] is the source of truth, so this also
        // disarms - an absent FR cannot be armed.
        if (string.Equals(kind, LoggerKinds.FlightRecorder, StringComparison.OrdinalIgnoreCase))
        {
            SyncFlightRecorderPresent(store, tId, pId, present: false);
        }

        // Idempotent: 204 whether the kind existed or not (same posture as
        // SinkMutationEndpoints.HandleDeleteSinkAsync).
        return Results.NoContent();
    }

    /// <summary>
    /// Reconciles the in-memory live-viewer FR read-model with loggers[] (the source of
    /// truth). Present=false also disarms, because an absent FR cannot be armed - that
    /// keeps the wire honest the moment the operator removes FR, not just after restart.
    /// </summary>
    private static void SyncFlightRecorderPresent(
        InMemoryTenantStore store, TenantId tenantId, PipelineId pipelineId, bool present)
    {
        try
        {
            store.SeedLiveViewerState(tenantId, pipelineId, seed =>
            {
                seed.WithFlightRecorderPresent(present);
                if (!present)
                {
                    seed.WithFlightRecorder(priority: 1, enabled: false);
                }
            });
        }
        catch (NotFoundException)
        {
            // Live-viewer state not yet seeded for this pipeline - the next hydrate
            // computes present from loggers[] anyway, so nothing to do here.
        }
    }

    // --- PUT /loggers/{kind}/config — set a logger's config bag ---

    private static async Task<IResult> HandleSetLoggerConfigAsync(
        string tenantId,
        string pipelineId,
        string kind,
        [FromBody] JsonElement config,
        IPipelineConfigPersister persister,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return Results.BadRequest(new { error = "kind is required." });
        }
        if (config.ValueKind != JsonValueKind.Object)
        {
            return Results.BadRequest(new { error = "config body must be a JSON object." });
        }

        var tId = new TenantId(tenantId);
        var pId = new PipelineId(pipelineId);
        // Clone the body so the stored JsonElement is detached from the request buffer
        // (the request's JsonDocument is disposed after the handler returns).
        var stored = config.Clone();

        await persister.MutateAsync(tId, pId,
            current => UpsertLoggerConfig(PipelineBootstrapNormalizer.Normalize(current), kind, stored),
            ct).ConfigureAwait(false);

        return Results.Ok(new { kind, status = "configured" });
    }

    /// <summary>
    /// Upserts the <see cref="LoggerEntry.Config"/> bag on the loggers[] entry for
    /// <paramref name="kind"/>. When no entry exists (e.g. <c>filtering</c> is a
    /// strategy-implicit step not normally in loggers[]), one is created to HOLD the
    /// config - it carries Config only, not a chain position. The linked-set + chain
    /// render exclude strategy-implicit kinds, so this config-only entry does not appear
    /// as an operator-added chain step.
    /// </summary>
    private static PipelineBootstrap UpsertLoggerConfig(
        PipelineBootstrap current, string kind, JsonElement config)
    {
        var loggers = new List<LoggerEntry>(current.Loggers.Count + 1);
        var replaced = false;
        foreach (var entry in current.Loggers)
        {
            if (!replaced && string.Equals(entry.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                loggers.Add(entry with { Config = config });
                replaced = true;
            }
            else
            {
                loggers.Add(entry);
            }
        }
        if (!replaced)
        {
            loggers.Add(new LoggerEntry { Kind = kind, Name = kind, Enabled = true, Config = config });
        }
        return current with { Loggers = loggers };
    }

    /// <summary>
    /// Returns a sinks JSON array containing only the FIRST element of
    /// <paramref name="sinks"/>, or the input unchanged when it is null / not an array /
    /// already has 0-1 entries. Used when Fan-Out is deleted: only the first sink
    /// survives, so the persisted bootstrap reflects exactly that.
    /// </summary>
    private static JsonElement? TrimSinksToFirst(JsonElement? sinks)
    {
        if (sinks is not { ValueKind: JsonValueKind.Array } array)
        {
            return sinks;
        }
        if (array.GetArrayLength() <= 1)
        {
            return sinks;
        }
        var first = array.EnumerateArray().First();
        // Re-parse a one-element array from the first sink's raw JSON so the result is a
        // standalone JsonElement detached from the original document.
        using var doc = JsonDocument.Parse("[" + first.GetRawText() + "]");
        return doc.RootElement.Clone();
    }
}

/// <summary>
/// Request body for <c>POST /api/tenants/{t}/pipelines/{p}/loggers</c>.
/// </summary>
internal sealed record AddLoggerRequest(string Kind);
