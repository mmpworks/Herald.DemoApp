using System;
using System.Collections.Generic;
using System.Linq;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// The process-wide holder for the current edition envelope. The server boots
/// Community (no activation); a successful license activation swaps the held
/// envelope to the activated edition for the rest of the process. One writer
/// (the activation endpoint), many readers (<c>GET /api/system/edition-capabilities</c>
/// and the admin-summary endpoint), so reads must see the latest write without
/// re-resolving a DI singleton.
/// </summary>
/// <remarks>
/// <para>
/// The original wiring registered the immutable <see cref="EditionCapabilities"/>
/// record directly as a singleton, so activation had no place to record that the
/// session was now Pro — a reload re-ran the boot probe and read Community, and
/// the admin summary read the same stale record. This holder is the swappable
/// seam: the activation path calls <see cref="Activate"/>, and every reader
/// resolves the holder and reads <see cref="Current"/>, so the activated edition
/// survives for the life of the process (which is exactly as long as the
/// in-memory activation itself survives — the fake holds activation as session
/// state, not on disk).
/// </para>
/// <para>
/// Thread-safety: <see cref="Current"/> is published behind a <c>volatile</c>
/// reference so a reader always sees a fully-constructed envelope, and a write
/// is a single reference swap of an immutable record. No reader ever observes a
/// half-built envelope. The expected pattern is one activation per session, so
/// the swap is uncontended in practice.
/// </para>
/// </remarks>
public sealed class EditionCapabilityState
{
    private volatile EditionCapabilities _current;

    /// <summary>Builds the holder seeded with the supplied boot-time envelope (Community by default).</summary>
    public EditionCapabilityState(EditionCapabilities initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _current = initial;
    }

    /// <summary>The edition envelope the server currently advertises.</summary>
    public EditionCapabilities Current => _current;

    /// <summary>
    /// Swaps the held envelope to the activated edition. Called once on a
    /// successful activation; re-activation with a different license swaps
    /// cleanly. The label and feature set come from the verified license so the
    /// envelope reflects exactly what the token granted.
    /// </summary>
    /// <param name="edition">The activated edition label from the license (e.g. <c>"pro"</c>).</param>
    /// <param name="features">The capability set the activated license granted.</param>
    public void Activate(string edition, IEnumerable<string> features)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(edition);
        ArgumentNullException.ThrowIfNull(features);
        _current = new EditionCapabilities(
            Edition: DisplayLabelFor(edition),
            Features: features.ToArray(),
            // An activated paid license is the whole point of activation — the
            // SPA unlocks its paid surfaces and a reload stays unlocked because
            // the holder keeps reporting this envelope.
            PaidSurfacesAvailable: true);
    }

    // The license carries the edition as a lowercase wire claim ("pro"), but the
    // edition-capabilities wire contract — and the SPA's useEditionCapability
    // normalizer — expects the PascalCase display labels (Community / Pro /
    // Enterprise / Compliance). The normalizer FALLS BACK to Community on an
    // unrecognized label, so a raw "pro" would display as Community even though
    // paid surfaces unlocked. Mapping to the canonical display label here keeps
    // the edition the SPA shows aligned with the edition it activated. An unknown
    // edition passes through title-cased rather than guessing a tier.
    private static string DisplayLabelFor(string edition) => edition.ToLowerInvariant() switch
    {
        "community" => "Community",
        "pro" => "Pro",
        "enterprise" => "Enterprise",
        "compliance" => "Compliance",
        _ => char.ToUpperInvariant(edition[0]) + edition.Substring(1),
    };
}
