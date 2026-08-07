using System;
using System.Collections.Generic;
using System.Linq;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps the sink discovery endpoints introduced by OSS-INSTALL-EXPERIENCE-PLAN section 5:
/// <c>GET /api/sinks?include=loaded,advertised</c> and <c>GET /api/pipeline/catalog</c>.
/// </summary>
/// <remarks>
/// <para>
/// The <c>include</c> query parameter is a comma-separated set. Supported values are
/// <c>"loaded"</c> and <c>"advertised"</c>. Missing or empty <c>include</c> returns both.
/// </para>
/// <para>
/// The pipeline-catalog endpoint is intentionally aligned with the sink catalog — it surfaces
/// the same loaded entries plus advertised ones, and re-shapes them into the
/// CatalogRail-friendly format the Dashboard already consumes.
/// </para>
/// </remarks>
internal static class SinkCatalogEndpoints
{
    internal static IEndpointRouteBuilder MapSinkCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/sinks", (
            [Microsoft.AspNetCore.Mvc.FromQuery] string? include,
            SinkCatalog catalog) =>
        {
            var (wantLoaded, wantAdvertised) = ParseInclude(include);
            var payload = new SinkCatalogResponse(
                Loaded: wantLoaded ? catalog.Loaded : Array.Empty<SinkCatalogEntry>(),
                Advertised: wantAdvertised ? catalog.Advertised : Array.Empty<SinkCatalogEntry>());
            return Results.Ok(payload);
        }).WithTags("SinkCatalog");

        app.MapGet("/api/pipeline/catalog", (SinkCatalog catalog) =>
        {
            // The Dashboard CatalogRail consumes a flat list grouped by capability category.
            // The fake re-shapes the sink catalog into that flat form so the rail renders
            // without round-tripping through a richer ManagementApi.
            var entries = catalog.Loaded
                .Select(e => new PipelineCatalogEntry(
                    KindKey: e.KindKey,
                    DisplayName: e.DisplayName,
                    Category: ExtractCategory(e.CapabilityYaml),
                    PackageId: e.PackageId,
                    MinimumEdition: e.MinimumEdition,
                    Loaded: true,
                    InstallHint: null))
                .Concat(catalog.Advertised.Select(e => new PipelineCatalogEntry(
                    KindKey: e.KindKey,
                    DisplayName: e.DisplayName,
                    Category: "external",
                    PackageId: e.PackageId,
                    MinimumEdition: e.MinimumEdition,
                    Loaded: false,
                    InstallHint: e.InstallHint)))
                .ToArray();

            return Results.Ok(new PipelineCatalogResponse(entries));
        }).WithTags("PipelineCatalog");

        return app;
    }

    private static (bool Loaded, bool Advertised) ParseInclude(string? include)
    {
        if (string.IsNullOrWhiteSpace(include))
        {
            // Default: both. Operators who really want one specify it explicitly.
            return (true, true);
        }

        var tokens = include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var loaded = false;
        var advertised = false;
        foreach (var token in tokens)
        {
            if (token.Equals("loaded", StringComparison.OrdinalIgnoreCase))
            {
                loaded = true;
            }
            else if (token.Equals("advertised", StringComparison.OrdinalIgnoreCase))
            {
                advertised = true;
            }
        }
        return (loaded, advertised);
    }

    private static string ExtractCategory(string? capabilityYaml)
    {
        // The capability YAML the fake seeds is intentionally tiny; grep the category line rather
        // than pulling in a YAML parser. Customer hosts substitute their real capability resolution.
        if (string.IsNullOrEmpty(capabilityYaml))
        {
            return "uncategorised";
        }
        foreach (var line in capabilityYaml.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("category:", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring("category:".Length).Trim();
            }
        }
        return "uncategorised";
    }
}

/// <summary>Response body for <c>GET /api/sinks</c>.</summary>
/// <param name="Loaded">Sinks the running host has provider assemblies for.</param>
/// <param name="Advertised">Sinks known to exist but not currently installed.</param>
public sealed record SinkCatalogResponse(
    IReadOnlyList<SinkCatalogEntry> Loaded,
    IReadOnlyList<SinkCatalogEntry> Advertised);

/// <summary>Response body for <c>GET /api/pipeline/catalog</c>.</summary>
/// <param name="Entries">Flat list of pipeline-catalog entries.</param>
public sealed record PipelineCatalogResponse(IReadOnlyList<PipelineCatalogEntry> Entries);

/// <summary>One entry rendered by the Dashboard CatalogRail.</summary>
/// <param name="KindKey">The sink kind identifier.</param>
/// <param name="DisplayName">Human-readable label.</param>
/// <param name="Category">Capability category for sub-grouping in the rail.</param>
/// <param name="PackageId">NuGet package id.</param>
/// <param name="MinimumEdition">Minimum edition required to use this kind.</param>
/// <param name="Loaded">True when the host has the provider assembly; false for advertised entries.</param>
/// <param name="InstallHint">Shell command operators paste to install advertised kinds; null for loaded.</param>
public sealed record PipelineCatalogEntry(
    string KindKey,
    string DisplayName,
    string Category,
    string PackageId,
    string MinimumEdition,
    bool Loaded,
    string? InstallHint);
