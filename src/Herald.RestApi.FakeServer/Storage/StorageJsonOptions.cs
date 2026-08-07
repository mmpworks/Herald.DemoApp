using System.Text.Json;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// JSON options the on-disk storage layer uses for bootstrap + chrome file IO.
/// Mirrors the host's wire options (so DTO field names stay camelCase) but disables
/// <see cref="JsonSerializerOptions.DictionaryKeyPolicy"/> — dictionary KEYS in the
/// chrome file ARE operator-typed level / category / enricher NAMES per the
/// project-pipeline-json-bootstrap-chrome-split memory rule, and System.Text.Json's
/// default camelCase-the-keys behavior would silently lowercase a seed name like
/// <c>"Fatal"</c> to <c>"fatal"</c> on first write, breaking the NAME-bound identity
/// contract on the next hydrator pass.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a separate options instance instead of mutating the shared one:</b> the
/// shared <c>HeraldJson</c> options drives every REST endpoint serializer. Wire JSON
/// objects (e.g. the <c>BatchResult.Entries[i].Key</c> typed dictionaries) intentionally
/// want camelCased keys because those keys are programmatic ids. The storage layer's
/// chrome file is the one place where the dictionary keys are operator-typed strings —
/// a one-off concern, satisfied by a one-off options instance.
/// </para>
/// <para>
/// <b>What we clone:</b> the property-naming policy (camelCase), null-ignore, the
/// converters list including the strongly-typed-id converters (LevelIdJsonConverter
/// etc). Only the dictionary-key policy differs.
/// </para>
/// </remarks>
internal static class StorageJsonOptions
{
    /// <summary>
    /// Builds a chrome-file-safe options instance by cloning the supplied wire
    /// options and clearing the dictionary-key policy.
    /// </summary>
    public static JsonSerializerOptions ForStorage(JsonSerializerOptions wireOptions)
    {
        System.ArgumentNullException.ThrowIfNull(wireOptions);
        // JsonSerializerOptions's copy constructor preserves the converters list,
        // naming policies, ignore-null, etc. We then clear the dictionary-key policy
        // so operator-typed dictionary keys round-trip verbatim.
        var copy = new JsonSerializerOptions(wireOptions)
        {
            DictionaryKeyPolicy = null,
        };
        return copy;
    }
}
