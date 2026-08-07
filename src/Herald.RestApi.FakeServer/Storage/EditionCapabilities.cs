using System.Collections.Generic;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Render-gate envelope returned by <c>GET /api/system/edition-capabilities</c>.
/// </summary>
/// <remarks>
/// <para>
/// Per OSS-INSTALL-EXPERIENCE-PLAN section 6, this is the new envelope the Dashboard reads on
/// mount to decide which surfaces to render. Phase 1 ships the Community capability set; Phase 2
/// extends it with Pro/Enterprise capabilities.
/// </para>
/// <para>
/// The fake's default mirrors the Community shape so Dashboard development against the fake
/// observes the same gate behaviour Phase 1 production observes. Operators that want to develop
/// against the Pro shape replace the seed via <see cref="FakeServerBuilder.WithEditionCapabilities"/>.
/// </para>
/// </remarks>
/// <param name="Edition">Edition label: <c>"Community"</c>, <c>"Pro"</c>, <c>"Enterprise"</c>, <c>"Compliance"</c>.</param>
/// <param name="Features">Feature flags the running edition advertises (e.g. <c>"multi-tenant"</c>, <c>"audit-chain"</c>).</param>
/// <param name="PaidSurfacesAvailable">When true, the Dashboard renders the Pro/Enterprise composition.</param>
public sealed record EditionCapabilities(
    string Edition,
    IReadOnlyList<string> Features,
    bool PaidSurfacesAvailable)
{
    /// <summary>The Community-edition default — what an unlicensed install advertises.</summary>
    public static EditionCapabilities Community { get; } = new(
        Edition: "Community",
        Features: new[] { "pipeline-edit", "sink-catalog", "live-log-feed" },
        PaidSurfacesAvailable: false);
}
