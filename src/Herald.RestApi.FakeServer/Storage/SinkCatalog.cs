using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// In-memory catalog of sinks exposed via <c>GET /api/sinks?include=loaded,advertised</c>.
/// </summary>
/// <remarks>
/// <para>
/// "Loaded" sinks are the ones the running host has provider assemblies for; "advertised" are
/// known but not installed (the Dashboard renders them as locked cards that open an
/// NuGet-install dialog when clicked). See OSS-INSTALL-EXPERIENCE-PLAN section 7, Journey 3.
/// </para>
/// <para>
/// The fake stores both lists as <see cref="SinkCatalogEntry"/> records and surfaces them
/// through a single endpoint. Customer hosts build a richer catalog by introspecting their
/// own <c>ILogSinkProvider</c> registry; the fake just publishes whatever was seeded.
/// </para>
/// </remarks>
public sealed class SinkCatalog
{
    private readonly ConcurrentDictionary<string, SinkCatalogEntry> _loaded = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SinkCatalogEntry> _advertised = new(StringComparer.Ordinal);

    /// <summary>Registers a loaded sink in the catalog.</summary>
    public SinkCatalog RegisterLoaded(SinkCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _loaded[entry.KindKey] = entry;
        return this;
    }

    /// <summary>Registers an advertised (not-yet-installed) sink in the catalog.</summary>
    public SinkCatalogEntry RegisterAdvertised(SinkCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _advertised[entry.KindKey] = entry;
        return entry;
    }

    /// <summary>Snapshot of registered loaded sinks in <c>kindKey</c>-ascending order.</summary>
    public IReadOnlyList<SinkCatalogEntry> Loaded =>
        _loaded.Values.OrderBy(e => e.KindKey, StringComparer.Ordinal).ToArray();

    /// <summary>Snapshot of registered advertised sinks in <c>kindKey</c>-ascending order.</summary>
    public IReadOnlyList<SinkCatalogEntry> Advertised =>
        _advertised.Values.OrderBy(e => e.KindKey, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Looks up a catalog entry by <paramref name="kindKey"/> across both loaded and
    /// advertised lists. Loaded entries take precedence when a kind appears in both.
    /// </summary>
    public SinkCatalogEntry? TryGetEntry(string kindKey)
    {
        if (_loaded.TryGetValue(kindKey, out var loaded)) return loaded;
        if (_advertised.TryGetValue(kindKey, out var advertised)) return advertised;
        return null;
    }

    /// <summary>
    /// Simulates a NuGet install: moves an ADVERTISED sink into the LOADED set so the
    /// running host now has its provider. Idempotent and tolerant:
    /// <list type="bullet">
    ///   <item><description>Already loaded -> returns it unchanged (idempotent re-install).</description></item>
    ///   <item><description>Advertised -> promoted to loaded, dropped from advertised, returned.</description></item>
    ///   <item><description>Unknown kind -> returns null (caller 404s).</description></item>
    /// </list>
    /// This is the download/install concern ONLY — it does not add the sink to any
    /// pipeline. Adding to a pipeline is a separate POST /sinks call. Keeping the two
    /// apart is the deliberate "the install button is not the add-to-pipeline button"
    /// separation from the install-experience plan.
    /// </summary>
    public SinkCatalogEntry? Install(string kindKey)
    {
        if (string.IsNullOrWhiteSpace(kindKey)) return null;
        if (_loaded.TryGetValue(kindKey, out var alreadyLoaded)) return alreadyLoaded;
        if (!_advertised.TryRemove(kindKey, out var advertised)) return null;

        // Promote: the loaded shape drops the InstallHint (it's installed now) but keeps
        // the package id + edition. CapabilityYaml/FormSchema stay whatever the advertised
        // record carried (the real host would read them from the now-present assembly; the
        // fake keeps the advertised metadata so the config-schema endpoint still answers).
        var loaded = advertised with { InstallHint = null };
        _loaded[kindKey] = loaded;
        return loaded;
    }

    /// <summary>True when the kind is in the LOADED set (provider present).</summary>
    public bool IsLoaded(string kindKey) => _loaded.ContainsKey(kindKey);
}

/// <summary>
/// One entry in the sink catalog. Mirrors the shape OSS-INSTALL-EXPERIENCE-PLAN section 7
/// pins for <c>GET /api/sinks?include=loaded,advertised</c>.
/// </summary>
/// <param name="KindKey">The sink kind identifier, e.g. <c>"herald.console"</c>.</param>
/// <param name="DisplayName">Human-readable label rendered in the Dashboard catalog rail.</param>
/// <param name="MinimumEdition">Minimum Herald edition that can use this sink (Community, Pro, Enterprise).</param>
/// <param name="PackageId">NuGet package id; populated for both loaded and advertised entries.</param>
/// <param name="InstallHint">Shell command operators paste to install an advertised sink. Null for loaded.</param>
/// <param name="CapabilityYaml">Optional capability YAML the loaded provider ships; null for advertised.</param>
/// <param name="FormSchema">Optional configuration JSON Schema; null for advertised.</param>
public sealed record SinkCatalogEntry(
    string KindKey,
    string DisplayName,
    string MinimumEdition,
    string PackageId,
    string? InstallHint = null,
    string? CapabilityYaml = null,
    string? FormSchema = null);
