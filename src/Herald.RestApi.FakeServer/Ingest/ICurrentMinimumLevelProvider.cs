using System;
using System.Text.Json;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.Extensions.Options;
using MMP.Herald.Levels;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Supplies the pipeline's CURRENT minimum-visible level KEY at decode time. The
/// OTLP-unspecified-severity rule (level-gating contract) resolves a level-less
/// OTLP record to "the current min": the read must reflect a runtime min change,
/// so this is a live read, not a boot-time snapshot.
/// </summary>
/// <remarks>
/// One-method role interface: the decoder asks "what is the floor right now?" and
/// nothing else. Keeping it behind an interface lets the conformance tests inject
/// a fixed min without standing up the store.
/// </remarks>
internal interface ICurrentMinimumLevelProvider
{
    /// <summary>
    /// The canonical Herald key (<c>info</c>, <c>warn</c>, ...) of the live
    /// minimum level. Never null/empty — falls back to a sane floor when no
    /// minimum is configured.
    /// </summary>
    string CurrentMinimumLevelKey { get; }
}

/// <summary>
/// Reads the live minimum level from the seed pipeline's persisted bootstrap —
/// the SAME source <c>SeedLogLevelRegistryFromBootstrap</c> and the rebuild
/// coordinator read, so it reflects a runtime <c>SetMin</c> the moment the
/// bootstrap is rewritten. Maps the stored level NAME to a canonical key with the
/// same <see cref="PipelineBootstrapToBuilder.NameToKey"/> bridge the builder
/// uses, so the floor read here and the floor the pipeline enforces agree.
/// </summary>
internal sealed class BootstrapCurrentMinimumLevelProvider : ICurrentMinimumLevelProvider
{
    private readonly InMemoryTenantStore _store;
    private readonly DemoOptions _demo;
    private readonly JsonSerializerOptions _json;

    // The hard fallback when the bootstrap names no minimum AND the store read
    // fails (boot race, malformed config). "info" is the conventional production
    // floor and keeps a level-less OTLP record visible without flooding the feed
    // with trace/debug.
    private const string DefaultFloorKey = LevelVocabulary.Info;

    public BootstrapCurrentMinimumLevelProvider(
        InMemoryTenantStore store,
        IOptions<FakeServerOptions> options,
        JsonSerializerOptions json)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(options);
        _demo = options.Value.Demo;
        _json = json ?? throw new ArgumentNullException(nameof(json));
    }

    public string CurrentMinimumLevelKey
    {
        get
        {
            var minName = ReadSeedMinimumNameOrNull();
            return string.IsNullOrWhiteSpace(minName)
                ? DefaultFloorKey
                : PipelineBootstrapToBuilder.NameToKey(minName);
        }
    }

    // Reads MinimumLevel off the seed pipeline's stored config. Returns null on
    // any miss (unknown pipeline, empty config, malformed JSON) so the caller
    // applies the default floor instead of throwing on a hot decode path.
    private string? ReadSeedMinimumNameOrNull()
    {
        try
        {
            foreach (var pipeline in _store.SnapshotPipelines(_demo.SeedTenantId))
            {
                if (pipeline.Id != _demo.SeedPipelineId || string.IsNullOrWhiteSpace(pipeline.ConfigJson))
                {
                    continue;
                }
                var bootstrap = JsonSerializer.Deserialize<PipelineBootstrap>(pipeline.ConfigJson, _json);
                return bootstrap?.MinimumLevel;
            }
        }
        catch (JsonException)
        {
            // Malformed config — fall back to the default floor.
        }
        return null;
    }
}
