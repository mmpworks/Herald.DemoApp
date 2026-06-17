using MMP.Herald.Events;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// A drained event paired with the tenant it belongs to. The
/// <see cref="LogEventSource"/> emits these so the <see cref="LivePipelineHost"/>
/// drain can route each event to that tenant's own pipeline without smuggling the
/// tenant id into a <see cref="LogEvent"/> domain field.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a transport record, not <c>LogEvent.GenSource</c>.</b> <c>GenSource</c>
/// already pairs with <c>GenSourceGatedSink</c> and carries provenance-gating
/// semantics. Overloading it with tenant routing would make two unrelated
/// concerns share one field — a Predictable-property (CUPID) violation. The
/// tenant rides alongside the event as explicit transport metadata instead; the
/// event itself stays exactly what the pipeline built.
/// </para>
/// <para>
/// <b>Single-tenant stays the N=1 case.</b> The Fake source stamps the seed
/// tenant when only one is registered, and the Outside endpoint enqueues against
/// the seed tenant. So the single-tenant DemoApp is one entry in the per-tenant
/// map — no separate code path.
/// </para>
/// </remarks>
internal readonly record struct TenantLogEvent(string Tenant, LogEvent Event);
