using System;
using MMP.Herald;
using MMP.Herald.Licensing;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Resolves the current <see cref="DemoModeTagger"/> from live license state. The
/// host queries this per dispatch so a mid-session activation (the server boots
/// waiting, then a demo token is submitted) flips tagging on without a restart.
/// </summary>
internal interface IDemoModeTagSource
{
    /// <summary>The tagger for the current session — active when demo mode is in effect.</summary>
    DemoModeTagger Current { get; }
}

/// <summary>
/// Default tag source. Demo tagging is in effect when EITHER the host runs in
/// DemoApp demo mode (<see cref="FakeServerOptions.EnableDemoMode"/>) OR the active
/// license grants <see cref="EditionCapabilityPresets.DemoWatermark"/>. Both resolve
/// to the <c>IssuedDemo</c> source — the DemoApp is an issued demo, never an
/// expired-paid escalation.
/// </summary>
/// <remarks>
/// The capability check reads the same <see cref="HeraldCapabilityGate"/> the rest of
/// the paid gates consult, so "is demo-watermark granted" has one source of truth and
/// an activated <c>IssuedDemo</c> token turns tagging on the moment it lands. The
/// activated license snapshot's <see cref="LicenseSnapshot.DemoSource"/> is consulted
/// only to confirm the source-discriminator name; the capability is the authoritative
/// on/off. The source is read through the OSS-safe <see cref="ILicenseActivation"/>
/// snapshot — no engine state-machine import — so this file compiles in the OSS host
/// against MMP.Licensing.Contracts alone.
/// </remarks>
internal sealed class DemoModeTagSource : IDemoModeTagSource
{
    private readonly bool _demoModeHost;
    private readonly ILicenseActivation _activation;

    public DemoModeTagSource(bool demoModeHost, ILicenseActivation activation)
    {
        _demoModeHost = demoModeHost;
        _activation = activation ?? throw new ArgumentNullException(nameof(activation));
    }

    public DemoModeTagger Current
    {
        get
        {
            if (_demoModeHost || GrantsDemoWatermark())
            {
                return DemoModeTagger.For(ResolveSourceName());
            }
            return DemoModeTagger.Inactive;
        }
    }

    // The demo-watermark cap is the authoritative "stamp every event" sentinel
    // (its own catalog doc says so). Read the live gate, not a construction snapshot,
    // so a just-activated demo token turns tagging on.
    private static bool GrantsDemoWatermark() =>
        HeraldCapabilityGate.AllowsFeature(EditionCapabilityPresets.DemoWatermark);

    // The DemoApp is always an IssuedDemo demo. When a license snapshot is active we use
    // its DemoSource discriminator name; absent a snapshot (host-only demo mode, or the
    // OSS stub that never activates) it is still IssuedDemo — the long-running developer /
    // trial path, never an escalation.
    private string ResolveSourceName()
    {
        if (_activation.ActiveLicense is { DemoSource: { } source } && !string.IsNullOrWhiteSpace(source))
        {
            return source;
        }
        return DemoModeTagger.IssuedDemoSource;
    }
}
