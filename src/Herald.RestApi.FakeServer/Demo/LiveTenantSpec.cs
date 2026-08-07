using System;
using System.Collections.Generic;
using MMP.Herald.Quick;
using Herald.RestApi.FakeServer.Storage;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// One tenant's live-pipeline recipe: the tenant id, the bootstrap that supplies
/// the SHARED topology + that tenant's named-sink leaf, and any extra
/// builder-configuration the host applies after the bootstrap translation (the
/// per-tenant capture-sink bridge isolation tests wire in lives here).
/// </summary>
/// <remarks>
/// The bootstrap is the source of truth for the shared part (levels / enrichers /
/// strategy / fan-out). <see cref="ConfigureBuilder"/> is the seam a test or a
/// future feature uses to attach a per-tenant destination the bootstrap shape does
/// not express on its own — without it the recipe is just "build this tenant's
/// bootstrap," which is the production path.
/// </remarks>
internal sealed class LiveTenantSpec
{
    public LiveTenantSpec(string tenant, PipelineBootstrap bootstrap, Action<QuickLogBuilder>? configureBuilder = null)
    {
        Tenant = HeraldTenant.Normalize(tenant);
        Bootstrap = bootstrap ?? throw new ArgumentNullException(nameof(bootstrap));
        ConfigureBuilder = configureBuilder;
    }

    /// <summary>The normalized tenant id.</summary>
    public string Tenant { get; }

    /// <summary>The bootstrap supplying shared topology + this tenant's named-sink leaf.</summary>
    public PipelineBootstrap Bootstrap { get; }

    /// <summary>Optional extra builder configuration applied after the bootstrap translation.</summary>
    public Action<QuickLogBuilder>? ConfigureBuilder { get; }
}

/// <summary>
/// Supplies the set of tenants the <see cref="LivePipelineHost"/> runs live
/// pipelines for. The default DemoApp resolves a single seed tenant; the
/// two-tenant proof (and the isolation tests) supply Company A + Company B over
/// the same shared bootstrap.
/// </summary>
internal interface ILiveTenantSource
{
    /// <summary>
    /// Returns the tenants to bring up, each with its bootstrap + optional extra
    /// builder configuration. Called once on host bind, after the loopback URL is
    /// known so an http_json sink's <c>{loopback}</c> token can resolve.
    /// </summary>
    IReadOnlyList<LiveTenantSpec> Resolve(string loopbackUrl);
}
