using System;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Tunables for the demo defaults applied when <see cref="FakeServerOptions.EnableDemoMode"/>
/// is set. Operators can override individual values via the fluent
/// <see cref="FakeServerBuilder"/> surface without giving up the rest of the demo bundle.
/// </summary>
/// <remarks>
/// Demo mode is one bundle of conveniences. The fields here are intentionally limited to the
/// knobs the marketing demo + Dashboard dev loop actually exercise. Anything more elaborate
/// belongs in a customer's own composition.
/// </remarks>
public sealed class DemoOptions
{
    /// <summary>
    /// Which live source the host runs. <see cref="DemoLiveSource.SeedTenantOnly"/> (the
    /// default) brings up the single seed tenant — the OSS / tokenless first impression
    /// that must never break. <see cref="DemoLiveSource.TwoTenantPro"/> opts into the
    /// two-company Pro demo: Company A + Company B over one shared pipeline, each with its
    /// own custom sink, gated on the <c>multi-tenant</c> grant.
    /// </summary>
    /// <remarks>
    /// This is the seam the Pro install tool (Wave 4) flips to select the two-tenant demo
    /// source. The default leaves the demo acme-only so a tokenless run is unchanged.
    /// </remarks>
    public DemoLiveSource LiveSource { get; set; } = DemoLiveSource.SeedTenantOnly;

    /// <summary>
    /// The two companies the Pro two-tenant demo brings up when
    /// <see cref="LiveSource"/> is <see cref="DemoLiveSource.TwoTenantPro"/>. Each carries
    /// its tenant id + display name + its own custom sink name, so A's events reach only
    /// A's sink and B's reach only B's. Ignored under <see cref="DemoLiveSource.SeedTenantOnly"/>.
    /// </summary>
    public TwoTenantProDemo ProTenants { get; set; } = TwoTenantProDemo.Default;

    /// <summary>Tenant id seeded into the in-memory store on startup.</summary>
    /// <remarks>
    /// Defaults to <c>"acme"</c> so the demo material carries a realistic-looking tenant name. The
    /// seeder always seeds an additional <c>"default"</c> tenant alongside this one (when this
    /// value is not already <c>"default"</c>) because the OSS-port Dashboard's boot path issues
    /// <c>GET /api/tenants/default/pipelines/default/sinks</c> unconditionally.
    /// </remarks>
    public TenantId SeedTenantId { get; set; } = new("acme");

    /// <summary>Display name attached to the seed tenant.</summary>
    public string SeedTenantDisplayName { get; set; } = "Acme Corp";

    /// <summary>Pipeline id seeded under <see cref="SeedTenantId"/>.</summary>
    /// <remarks>
    /// Matches the Phase 1 template pipeline id described in OSS-INSTALL-EXPERIENCE-PLAN
    /// section 5 ("console sink + memory buffer + info-level minimum"). The name is human-friendly;
    /// the Dashboard renders it as-is.
    /// </remarks>
    public PipelineId SeedPipelineId { get; set; } = new("default");

    /// <summary>Display name attached to the seed pipeline.</summary>
    public string SeedPipelineDisplayName { get; set; } = "Default Pipeline";

    /// <summary>Whether the synthetic SSE log-feed generator starts on host boot.</summary>
    public bool EnableSyntheticLogFeed { get; set; } = true;

    /// <summary>Lower bound for the synthetic feed's emission cadence.</summary>
    /// <remarks>Combined with <see cref="SyntheticLogFeedMaxInterval"/>, the feed emits roughly 1-10 events/sec.</remarks>
    public TimeSpan SyntheticLogFeedMinInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Upper bound for the synthetic feed's emission cadence.</summary>
    public TimeSpan SyntheticLogFeedMaxInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// User id stamped onto the static principal the no-auth path injects.
    /// </summary>
    /// <remarks>
    /// The static principal is granted system-administer + every Pro/Enterprise capability
    /// so the Dashboard exercises the full feature surface against the fake. Production hosts
    /// never run in this mode; the banner makes that explicit.
    /// </remarks>
    public string DemoPrincipalUserId { get; set; } = "demo-operator";

    /// <summary>
    /// Whether the startup banner is printed to the console.
    /// </summary>
    /// <remarks>
    /// Default true keeps the safety message visible in marketing demos. Tests turn it off so the
    /// xUnit output stays clean.
    /// </remarks>
    public bool PrintStartupBanner { get; set; } = true;

    /// <summary>
    /// Optional override for the on-disk directory that holds per-pipeline Live Viewer
    /// CHROME files (per-level / per-category / per-enricher style + active overlay).
    /// Relative paths anchor under the host's content root; absolute paths pass through.
    /// Null = default <c>data/live-viewer</c> under the content root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per the project-pipeline-json-bootstrap-chrome-split memory rule, the chrome file is
    /// optional. A pipeline with no chrome file renders default styles. Mutations through
    /// the chrome PATCHes (style / active / enricher-config) persist atomically back to the
    /// same path.
    /// </para>
    /// <para>
    /// The sibling <see cref="PipelineConfigDataDirectory"/> holds the BOOTSTRAP file
    /// (the QuickLogBuilder-producible identity + order document).
    /// </para>
    /// </remarks>
    public string? LiveViewerDataDirectory { get; set; }

    /// <summary>
    /// Optional override for the on-disk directory that holds per-pipeline BOOTSTRAP
    /// files (name / buffer / sinks / filters + ordered NAME arrays for levels,
    /// categories, enrichers + minimumLevel / flightRecorder name pointers).
    /// Relative paths anchor under the host's content root; absolute paths pass through.
    /// Null = default <c>data/pipelines</c> under the content root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per the project-pipeline-json-bootstrap-chrome-split memory rule, the bootstrap is
    /// the source of truth for pipeline identity. <c>PipelineConfigHydrator</c> reads every
    /// <c>{tenant}/{pipeline}.json</c> file inside and overlays it onto the seeded defaults
    /// at boot. Mutations through the pipeline-admin CRUD verbs AND the live-viewer admin's
    /// identity-touching verbs (Create / Delete / Reorder / SetMinLevel / SetFlightRecorder)
    /// persist atomically back to the same path.
    /// </para>
    /// </remarks>
    public string? PipelineConfigDataDirectory { get; set; }
}

/// <summary>
/// Selects which live source the DemoApp runs. The default keeps the OSS / tokenless
/// first impression a single seed tenant; the Pro variant opts into the two-company
/// proof on one shared pipeline.
/// </summary>
public enum DemoLiveSource
{
    /// <summary>Single seed tenant (the OSS / tokenless default). Never gated.</summary>
    SeedTenantOnly,

    /// <summary>
    /// Company A + Company B over one shared pipeline, each with its own custom sink.
    /// Both are gated on the <c>multi-tenant</c> grant: they come live only after a
    /// matching token activates.
    /// </summary>
    TwoTenantPro,
}

/// <summary>
/// One company in the Pro two-tenant demo: its tenant id, the operator-visible display
/// name, and the name of its OWN custom sink. The distinct sink name is what makes A's
/// events reach only A's destination and B's reach only B's — the isolation contract
/// made visible on the wire.
/// </summary>
/// <param name="TenantId">The tenant id (normalized by the host on bring-up).</param>
/// <param name="DisplayName">Operator-visible company name on the admin summary.</param>
/// <param name="SinkName">The company's own custom sink name (its distinct destination).</param>
public sealed record ProTenantSpec(string TenantId, string DisplayName, string SinkName);

/// <summary>
/// The two companies the Pro two-tenant demo brings up. Defaults to a realistic pair
/// (Northwind Trading + Contoso Finance) with distinct audit / archive sinks, matching
/// the host-direct two-tenant proof's shape.
/// </summary>
/// <param name="CompanyA">First company — its tenant + custom sink.</param>
/// <param name="CompanyB">Second company — its tenant + custom sink.</param>
public sealed record TwoTenantProDemo(ProTenantSpec CompanyA, ProTenantSpec CompanyB)
{
    /// <summary>The default pair shipped with the Pro demo.</summary>
    public static TwoTenantProDemo Default { get; } = new(
        CompanyA: new ProTenantSpec("northwind", "Northwind Trading", "northwind-audit"),
        CompanyB: new ProTenantSpec("contoso", "Contoso Finance", "contoso-archive"));
}
