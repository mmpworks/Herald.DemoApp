using System.Runtime.CompilerServices;
using Herald.RestApi;

namespace Herald.RestApi.FakeServer.Sse;

/// <summary>
/// SSE envelope published by <see cref="LiveViewerConfigChangeBroadcaster"/> after every
/// successful <see cref="ILiveViewerAdminApi"/> mutation. Connected SPA tabs treat the event
/// as a hint to re-hydrate the affected pipeline slice — they do NOT consume state changes
/// directly from this payload (the GET against the canonical Pipeline envelope is authoritative).
/// </summary>
/// <remarks>
/// <para>
/// Shape matches live-viewer-port-plan §4 (the wave-3a B3 amendment): the originating tab gets
/// PATCH-200 first per §3 timing, so this envelope exists for cross-tab + cross-operator awareness
/// only. The originating tab can safely ignore events whose <see cref="ResourceId"/> matches an
/// in-flight PATCH it just made.
/// </para>
/// <para>
/// The kind discriminator is <c>"config-change"</c>; <see cref="ResourceKind"/> + <see cref="Verb"/>
/// give the SPA the routing information it needs to invalidate the right slice of its Pinia store
/// (level/category/enricher store + which mutator family fired). <see cref="ETag"/> is null for
/// style/active/min/flight-recorder mutations (those don't bump the list ETag) and carries the new
/// token for create/delete/reorder so the SPA can fast-path its If-Match cache without an extra GET.
/// </para>
/// <para>
/// The envelope registers via <see cref="ModuleInitializer"/> so callers never have to remember
/// a bootstrap step. Idempotent re-registration is safe (see <see cref="EventEnvelopeRegistry.TryRegister{TEnvelope}"/>).
/// </para>
/// </remarks>
public sealed record ConfigChangeEventEnvelope : EventEnvelope
{
    /// <summary>The kind discriminator carried on the wire (<c>config-change</c>).</summary>
    public static readonly EventKind ConfigChangeKind = new("config-change");

    /// <inheritdoc/>
    public override EventKind Kind => ConfigChangeKind;

    /// <summary>
    /// The resource family that changed: <c>"level"</c>, <c>"category"</c>, or <c>"enricher"</c>.
    /// </summary>
    public string ResourceKind { get; init; } = "";

    /// <summary>
    /// The verb that fired against the resource: <c>"create"</c>, <c>"update"</c>, <c>"delete"</c>,
    /// <c>"reorder"</c>, <c>"set-min"</c>, <c>"set-flight-recorder"</c>, <c>"set-config"</c>.
    /// </summary>
    public string Verb { get; init; } = "";

    /// <summary>
    /// The specific resource id that changed; null for list-scoped mutations
    /// (<c>reorder</c>, <c>set-min</c>, <c>set-flight-recorder</c>).
    /// </summary>
    public string? ResourceId { get; init; }

    /// <summary>
    /// The list-version token AFTER the mutation, for the resource family. Null on
    /// per-resource style/active/config mutations that don't bump the list ETag.
    /// Lets the SPA refresh its If-Match cache without an extra GET round-trip.
    /// </summary>
    public string? ETag { get; init; }

    /// <summary>
    /// Per-tab origin token captured from the <c>X-Herald-Origin-Tab</c> request header at the
    /// moment the broadcast envelope is built. Null when the mutation arrived without the header
    /// (server-issued change, batch job, external admin tool, etc.). When the originating SPA tab
    /// receives a fan-out event whose <c>OriginToken</c> matches its own token, it can drop the
    /// event without re-hydrating — the in-flight PATCH's 200 response already gave it the
    /// authoritative state.
    /// </summary>
    /// <remarks>
    /// Per Jared's wave-2 intent-confirmation: the <c>(resourceKind, verb)</c> envelope collapse
    /// folds <c>category-style</c> + <c>category-active</c> into <c>(category, update)</c>; without
    /// this origin correlation the originating tab can't reliably dedup its own echo against a
    /// pending queue entry. Defaults to null so non-SPA callers (FakeServer DemoSeeder, tests,
    /// future CLIs) don't have to stamp it.
    /// </remarks>
    public string? OriginToken { get; init; }
}

/// <summary>
/// Registers <see cref="ConfigChangeEventEnvelope"/> with <see cref="EventEnvelopeRegistry"/> at
/// module load. <see cref="EventEnvelopeRegistry.TryRegister{TEnvelope}"/> is idempotent on
/// same-type re-registration so multiple host bootstraps in the same process are safe.
/// </summary>
internal static class ConfigChangeEnvelopeRegistration
{
    // The analyzer flag CA2255 suggests ModuleInitializer is "intended for app code or source
    // generators." It is the right shape here for the same reason Contracts uses it for the
    // built-in kinds — seeding at assembly load means consumers never have to remember a
    // Bootstrap() call. Same exemption Contracts already applies.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        EventEnvelopeRegistry.TryRegister<ConfigChangeEventEnvelope>(
            ConfigChangeEventEnvelope.ConfigChangeKind);
    }
}
