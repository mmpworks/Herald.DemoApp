using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Stamps the canonical demo-mode watermark onto every drained event when the
/// active session runs in demo mode. The watermark is the pair the licensing
/// engine defines: <see cref="LicenseTierField"/> = <see cref="DemoTier"/>
/// alongside <see cref="LicenseDemoSourceField"/> carrying the demo-source name.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why properties, not context.</b> The watermark must ride to EVERY sink so an
/// auditor reading any destination sees the demo provenance. Properties are the
/// event field every sink serializes; the SSE <c>enrichers{}</c> surface whitelists
/// only enricher field keys, so the tag would not survive there. Stamping
/// properties keeps the tag on the event itself, all output — Steve's hard requirement.
/// </para>
/// <para>
/// <b>Source is the demo-source name string.</b> The DemoApp's activated demo token is an
/// <c>IssuedDemo</c> license (Pro Developer / marketing trial), so that is the source the
/// tagger stamps. The source flows in from the OSS-safe
/// <see cref="MMP.Herald.Licensing.LicenseSnapshot.DemoSource"/> string — the tagger needs
/// only the name, never the engine's <c>DemoModeSource</c> enum, which keeps this file
/// compiling against MMP.Licensing.Contracts alone. The <c>LicenseModeEnricher</c> in the
/// paid DLL stamps the same shape on the hot path; this drain-side tagger closes the gap
/// for the DemoApp's prebuilt events, exactly as the drain enricher does for enrichers.
/// </para>
/// <para>
/// <b>Idempotent + allocation-aware.</b> When demo mode is off the tagger is a
/// pass-through that returns the same event. When on, it appends two properties to
/// a record-with clone, never mutating the inbound event.
/// </para>
/// </remarks>
internal sealed class DemoModeTagger
{
    /// <summary>Canonical watermark property name. Pairs with <see cref="DemoTier"/>.</summary>
    public const string LicenseTierField = "LicenseTier";

    /// <summary>The watermark value the licensing engine defines for any Demo* state.</summary>
    public const string DemoTier = "Demo";

    /// <summary>Source-discriminator property name. Carries the demo-source name.</summary>
    public const string LicenseDemoSourceField = "LicenseDemoSource";

    /// <summary>
    /// The default demo-source name — an explicitly-issued Demo license. Matches the
    /// engine's <c>DemoModeSource.IssuedDemo</c> name so the wire value is identical
    /// whether the tag came from this drain-side tagger or the paid hot-path enricher.
    /// </summary>
    public const string IssuedDemoSource = "IssuedDemo";

    /// <summary>A tagger that does nothing — the non-demo, license-activated-as-paid path.</summary>
    public static DemoModeTagger Inactive { get; } = new(active: false, IssuedDemoSource);

    private readonly bool _active;
    private readonly string _sourceName;

    private DemoModeTagger(bool active, string sourceName)
    {
        _active = active;
        _sourceName = sourceName;
    }

    /// <summary>
    /// Builds an active tagger for the given demo-source name. The DemoApp's issued
    /// demo token yields <see cref="IssuedDemoSource"/>.
    /// </summary>
    public static DemoModeTagger For(string sourceName) => new(active: true, sourceName);

    /// <summary>True when this tagger stamps the watermark.</summary>
    public bool IsActive => _active;

    /// <summary>
    /// Returns <paramref name="logEvent"/> with the demo watermark appended, or the
    /// same event unchanged when this tagger is inactive. Never mutates the input.
    /// </summary>
    public LogEvent Tag(LogEvent logEvent)
    {
        if (!_active)
        {
            return logEvent;
        }

        // Append the two watermark properties onto a fresh array so the inbound
        // event's Properties stay untouched (records share the reference otherwise).
        var source = logEvent.Properties;
        var stamped = new LogProperty[source.Count + 2];
        for (var i = 0; i < source.Count; i++)
        {
            stamped[i] = source[i];
        }
        stamped[source.Count] = new LogProperty(LicenseTierField, DemoTier);
        stamped[source.Count + 1] = new LogProperty(LicenseDemoSourceField, _sourceName);

        return logEvent with { Properties = stamped };
    }
}
