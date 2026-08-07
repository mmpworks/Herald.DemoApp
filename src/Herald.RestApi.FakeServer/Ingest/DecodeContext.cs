using System;
using MMP.Herald.Levels;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// The ambient inputs a decoder needs that are NOT in the wire line: the level
/// registry (to resolve a canonical key to a <see cref="LogLevel"/>) and the
/// current pipeline minimum level (for formats whose severity is legitimately
/// absent — OTLP <c>severityNumber</c> 0, per the level-gating contract).
/// </summary>
/// <remarks>
/// Passing this as one struct rather than two parameters keeps every decoder's
/// <c>TryDecode</c> signature identical and gives the decoder a single,
/// well-named place to resolve a level. <see cref="ResolveLevel"/> centralises
/// the key-to-<see cref="LogLevel"/> lookup so no decoder re-implements it.
/// </remarks>
internal readonly struct DecodeContext
{
    private readonly ILogLevelRegistry _registry;
    private readonly ICurrentMinimumLevelProvider _currentMin;

    public DecodeContext(ILogLevelRegistry registry, ICurrentMinimumLevelProvider currentMin)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _currentMin = currentMin ?? throw new ArgumentNullException(nameof(currentMin));
    }

    /// <summary>
    /// Resolves a canonical Herald level key (<c>info</c>, <c>warn</c>, ...) to a
    /// registered <see cref="LogLevel"/>. Returns null when the key resolves to
    /// nothing — the decoder treats that as malformed and skips the line.
    /// </summary>
    public LogLevel? ResolveLevel(string? canonicalKey) =>
        string.IsNullOrWhiteSpace(canonicalKey) ? null : _registry.GetByKeyOrNull(canonicalKey);

    /// <summary>
    /// The pipeline's current minimum level, resolved to a registered
    /// <see cref="LogLevel"/>. The fallback for a format that legitimately omits
    /// severity (OTLP unspecified): "just pretend it is the current min" — the
    /// event is admitted at the floor, visible, never inflated above min. Reads
    /// the LIVE min so a runtime min change takes effect on the next decode.
    /// </summary>
    public LogLevel? ResolveCurrentMinimum() =>
        _registry.GetByKeyOrNull(_currentMin.CurrentMinimumLevelKey);
}
