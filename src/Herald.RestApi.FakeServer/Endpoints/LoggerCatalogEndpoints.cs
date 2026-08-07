using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMP.Herald.Configuration;
using MMP.Herald.Pipeline;
using MMP.Herald.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Pipeline-scoped logger + filter catalog with <c>linked</c> state.
///
/// The SPA has ZERO knowledge of loggers or filter templates.
/// It discovers them by requesting this endpoint.
/// The server computes <c>linked</c> from the pipeline's current chain.
/// The SPA renders unlinked items in the left panel.
/// </summary>
internal static class LoggerCatalogEndpoints
{
    internal static IEndpointRouteBuilder MapLoggerCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        // Pipeline-scoped: the linked state depends on which pipeline the operator is viewing.
        app.MapGet("/api/tenants/{tenantId}/pipelines/{pipelineId}/components/catalog",
            HandleGetCatalog).WithTags("PipelineCatalog");

        // Keep the old global route as a convenience (returns linked: false for everything).
        app.MapGet("/api/pipeline/loggers/catalog",
            HandleGetGlobalCatalog).WithTags("PipelineCatalog");

        return app;
    }

    private static IResult HandleGetCatalog(
        string tenantId,
        string pipelineId,
        InMemoryTenantStore store,
        IOptions<FakeServerOptions> options,
        JsonSerializerOptions json)
    {
        // Read the bootstrap ONCE: the linked set, the level options for the level
        // dropdown, and the current minimum-level selection all come from it.
        var bootstrap = ReadBootstrap(tenantId, pipelineId, store, json);
        var linkedSet = BuildLinkedSet(bootstrap);
        var levels = new LevelChoices(bootstrap?.Levels, bootstrap?.MinimumLevel);
        var liveConfig = BuildLiveConfigMap(bootstrap);
        return Results.Ok(BuildCatalog(linkedSet, levels, liveConfig));
    }

    private static IResult HandleGetGlobalCatalog()
    {
        // No pipeline context, so no live levels/config to overlay; the level field stays
        // a plain string and config fields show their static schema defaults.
        return Results.Ok(BuildCatalog(new HashSet<string>(), LevelChoices.None,
            new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Maps each logger kind to its persisted <see cref="LoggerEntry.Config"/> bag so the
    /// catalog can overlay the operator's SAVED values onto the static schema defaults.
    /// This is the config-preserved read-back: GET shows what the operator configured,
    /// not the Core defaults. Same per-request pattern as the level dropdown.
    /// </summary>
    private static Dictionary<string, JsonElement> BuildLiveConfigMap(PipelineBootstrap? bootstrap)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (bootstrap is null) return map;
        foreach (var entry in bootstrap.Loggers)
        {
            if (!string.IsNullOrWhiteSpace(entry.Kind)
                && entry.Config is { ValueKind: JsonValueKind.Object } cfg)
            {
                map[entry.Kind] = cfg;
            }
        }
        return map;
    }

    /// <summary>
    /// The pipeline's current level NAMES + the active minimumLevel NAME, read from the
    /// bootstrap so the Level Filtering step's minimumLevel field can render as a
    /// dropdown of the real levels with the active value pre-selected. Empty when no
    /// pipeline context (global route) so the field falls back to a plain string.
    /// </summary>
    private sealed record LevelChoices(IReadOnlyList<string>? Names, string? Current)
    {
        public static LevelChoices None { get; } = new(null, null);
        public bool HasLevels => Names is { Count: > 0 };
    }

    private static ComponentsCatalog BuildCatalog(
        HashSet<string> linkedKindKeys, LevelChoices levels,
        Dictionary<string, JsonElement> liveConfig)
    {
        var currentEdition = MMP.Herald.HeraldEdition.Community;
        var loggers = new List<LoggerCatalogEntry>();

        foreach (var stepName in PipelineStep.AllNames)
        {
            var step = PipelineStep.FromName(stepName);
            if (step is null) continue;
            if (!currentEdition.Includes(step.MinimumEdition)) continue;
            if (stepName.StartsWith("preset:", StringComparison.OrdinalIgnoreCase)) continue;
            if (stepName.StartsWith("filter.", StringComparison.OrdinalIgnoreCase)) continue;
            if (step.Structural) continue;   // structural steps aren't operator-addable

            var schema = ComponentSchemaRegistry.GetSchema(stepName);
            liveConfig.TryGetValue(step.Name, out var stepConfig);
            var configFields = schema?.Select(f => new LoggerConfigField(
                Name: f.Name,
                FieldType: f.FieldType,
                DefaultValue: f.DefaultValue,
                Description: f.Description,
                Required: f.Required,
                Options: f.Options,
                Help: f.Help))
                .Select(field => OverrideLevelField(field, levels))
                .Select(field => OverlayLiveConfig(field, stepConfig)).ToArray();

            loggers.Add(new LoggerCatalogEntry(
                KindKey: step.Name,
                DisplayName: step.DisplayName,
                Description: step.Description,
                Help: step.Help,
                MinimumEdition: step.MinimumEdition.Name,
                Loaded: true,
                Linked: linkedKindKeys.Contains(step.Name),
                ConfigSchema: configFields ?? Array.Empty<LoggerConfigField>()));
        }

        // Predicate-filter templates removed (2026-05-26): the filter.* kinds were a
        // dead forward seam - no kind registry, always-empty list, no apply path. The
        // catalog now carries loggers only.
        return new ComponentsCatalog(loggers);
    }

    /// <summary>
    /// Reads + normalizes the pipeline's bootstrap once. Returns null when the pipeline
    /// is absent / has no config / fails to parse — callers degrade to "no linked
    /// loggers" + "no level dropdown" rather than failing the catalog.
    /// </summary>
    private static PipelineBootstrap? ReadBootstrap(
        string tenantId, string pipelineId, InMemoryTenantStore store, JsonSerializerOptions json)
    {
        try
        {
            var tid = new TenantId(tenantId);
            foreach (var p in store.SnapshotPipelines(tid))
            {
                if (!string.Equals(p.Id.Value, pipelineId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(p.ConfigJson))
                    return null;

                var storageOptions = StorageJsonOptions.ForStorage(json);
                var bootstrap = JsonSerializer.Deserialize<PipelineBootstrap>(p.ConfigJson, storageOptions);
                return bootstrap is null ? null : PipelineBootstrapNormalizer.Normalize(bootstrap);
            }
        }
        catch
        {
            // Bootstrap read failure — caller degrades gracefully.
        }
        return null;
    }

    /// <summary>
    /// Builds the set of logger kind keys currently "linked" — explicitly placed in the
    /// pipeline's bootstrap.loggers[] array. Strategy-implicit steps (async, filtering)
    /// are NOT linked; they're infrastructure managed by the strategy, not the operator.
    /// </summary>
    private static HashSet<string> BuildLinkedSet(PipelineBootstrap? bootstrap)
    {
        var linked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (bootstrap is null) return linked;
        foreach (var logger in bootstrap.Loggers)
        {
            if (string.IsNullOrWhiteSpace(logger.Kind)) continue;
            // Strategy-implicit steps (filtering, async, ...) can appear in loggers[] as
            // config-only entries (holding operator-tunable config via the logger-config
            // seam). They are NOT operator-added chain steps, so they must not show as
            // "linked" — that would put them in the add/remove chain rail.
            if (IsStrategyImplicit(logger.Kind)) continue;
            linked.Add(logger.Kind);
        }
        return linked;
    }

    /// <summary>
    /// True for pipeline steps the STRATEGY manages (always present), as opposed to
    /// operator-added chain loggers. These can carry a config-only loggers[] entry but are
    /// never "linked" chain steps. Mirrors PipelineStep.Structural plus filtering, which
    /// is implicit in PipelineStrategy.Default.
    /// </summary>
    private static bool IsStrategyImplicit(string kind) =>
        string.Equals(kind, LoggerKinds.Filtering, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Turns a level-valued config field into a dropdown of the pipeline's CURRENT level
    /// names, with the active minimumLevel pre-selected. Only the <c>minimumLevel</c>
    /// field is rewritten — sampling / throttling / category fields pass through
    /// untouched (category is pass-through, not gated, so no category dropdown). The
    /// Core static schema declares minimumLevel as a plain string with no options
    /// (it can't know the live level set); the FakeServer knows the levels per-request,
    /// so it injects them here. Resolving per request keeps the options in step with
    /// add/remove-level mutations.
    /// </summary>
    private static LoggerConfigField OverrideLevelField(LoggerConfigField field, LevelChoices levels)
    {
        if (!levels.HasLevels || !string.Equals(field.Name, "minimumLevel", StringComparison.Ordinal))
        {
            return field;
        }

        // "choice" is the wire FieldType the JSX maps to a <select> (it accepts
        // "choice" | "select"). DefaultValue carries the active selection so the
        // dropdown opens on the current minimumLevel.
        return field with
        {
            FieldType = "choice",
            Options = levels.Names,
            DefaultValue = levels.Current ?? field.DefaultValue,
        };
    }

    /// <summary>
    /// Overlays the operator's PERSISTED config value onto a field's DefaultValue, so the
    /// catalog GET shows the saved value (config-preserved read-back) instead of the
    /// static Core schema default. When the live config bag has a key matching the field
    /// name, that value wins; otherwise the static default stands. JSON values are
    /// unwrapped to bool/int/string so the SPA's mapSchemaToField coerces them the same
    /// way it does the schema defaults.
    /// </summary>
    private static LoggerConfigField OverlayLiveConfig(LoggerConfigField field, JsonElement stepConfig)
    {
        if (stepConfig.ValueKind != JsonValueKind.Object
            || !stepConfig.TryGetProperty(field.Name, out var value))
        {
            return field;
        }
        object? unwrapped = value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt64(out var i) ? i : value.GetDouble(),
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => field.DefaultValue,
        };
        return field with { DefaultValue = unwrapped };
    }
}

/// <summary>
/// Components catalog response: the operator-addable logger steps with linked state.
/// The SPA renders unlinked loggers in the left panel. Predicate-filter templates were
/// removed (2026-05-26) — that seam never had a kind registry or an apply path.
/// </summary>
internal sealed record ComponentsCatalog(
    IReadOnlyList<LoggerCatalogEntry> Loggers);

internal sealed record LoggerCatalogEntry(
    string KindKey,
    string DisplayName,
    string Description,
    string Help,
    string MinimumEdition,
    bool Loaded,
    bool Linked,
    IReadOnlyList<LoggerConfigField> ConfigSchema);

internal sealed record LoggerConfigField(
    string Name,
    string FieldType,
    object? DefaultValue,
    string Description,
    bool Required,
    IReadOnlyList<string>? Options,
    string Help);
