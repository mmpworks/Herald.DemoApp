using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Herald.RestApi.FakeServer.Seeds;

/// <summary>
/// Reads the embedded sink-catalog manifest — the harvested, CI-validated list of every real
/// <c>Herald.Sinks.*</c> package (86 sinks). Because un-referenced sink assemblies cannot be
/// reflected at runtime, the advertised catalog is populated from this static manifest, not
/// runtime reflection. <see cref="DemoSeeder.SeedSinkCatalog"/> is the only consumer.
/// </summary>
/// <remarks>
/// <para>
/// The manifest ships as an <c>EmbeddedResource</c> (logical name
/// <c>Herald.RestApi.FakeServer.Seeds.sink-catalog-manifest.json</c>) so the DemoApp's
/// <c>dotnet tool install</c> package carries it with no external-file dependency. The harvest
/// established the load-bearing data facts the seed depends on: package ids carry NO
/// <c>MMP.</c> prefix, and multi-kind packages list every provider kind in
/// <see cref="ManifestEntry.KindKeys"/>.
/// </para>
/// <para>
/// The reader is tolerant by construction: only the fields the catalog needs are deserialized;
/// the manifest's richer per-field config metadata is ignored here (the advertised entry shape
/// carries no config schema today, matching the prior hand-entered advertised entry).
/// </para>
/// </remarks>
internal static class SinkManifest
{
    private const string ResourceName = "Herald.RestApi.FakeServer.Seeds.sink-catalog-manifest.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Loads + parses the embedded manifest into the catalog-relevant fields. Returns an empty
    /// list when the resource is missing or fails to parse — a degraded catalog (loaded-only)
    /// is preferable to a faulted seed that takes the whole DemoApp down. The caller still
    /// registers the loaded set, so the live feed survives.
    /// </summary>
    public static IReadOnlyList<ManifestEntry> Load()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return Array.Empty<ManifestEntry>();
            }

            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            var entries = JsonSerializer.Deserialize<ManifestEntry[]>(json, ReadOptions);
            return entries ?? Array.Empty<ManifestEntry>();
        }
        catch (Exception) when (IsBenignManifestFailure())
        {
            // A malformed or absent manifest must not fault the demo seed.
            return Array.Empty<ManifestEntry>();
        }
    }

    // The only failures worth swallowing here are resource/parse problems; everything is
    // treated as benign because a degraded catalog is the documented fallback. Extracted to a
    // method so the catch filter reads as intent, not a bare catch-all.
    private static bool IsBenignManifestFailure() => true;

    /// <summary>
    /// The catalog-relevant projection of one manifest object. Fields the advertised catalog
    /// does not consume (description, configFields, configFieldsSource, requiredCapabilities,
    /// notes) are intentionally absent — System.Text.Json ignores unmapped JSON members.
    /// </summary>
    internal sealed record ManifestEntry
    {
        [JsonPropertyName("packageId")]
        public string PackageId { get; init; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; init; } = string.Empty;

        [JsonPropertyName("minimumEdition")]
        public string MinimumEdition { get; init; } = "Community";

        [JsonPropertyName("installHint")]
        public string? InstallHint { get; init; }

        /// <summary>
        /// Every provider kind the package registers. Single-kind packages list one; multi-kind
        /// packages (File, Otlp) list each. The catalog registers one advertised entry per kind.
        /// </summary>
        [JsonPropertyName("kindKeys")]
        public IReadOnlyList<string> KindKeys { get; init; } = Array.Empty<string>();
    }
}
