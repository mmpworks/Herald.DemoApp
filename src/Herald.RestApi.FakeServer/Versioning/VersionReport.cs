using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// How big a step it is from the running version to the latest published one.
/// Reported alongside the flag so a UI can phrase a patch update as safe and a
/// major one as worth reading the release notes first.
/// </summary>
[JsonConverter(typeof(LowerCaseVersionDeltaConverter))]
public enum VersionDelta
{
    /// <summary>Nothing newer is published.</summary>
    None = 0,

    /// <summary>Same major and minor. Also covers a prerelease-only difference.</summary>
    Patch = 1,

    /// <summary>Same major, higher minor.</summary>
    Minor = 2,

    /// <summary>Higher major.</summary>
    Major = 3,
}

/// <summary>
/// Serializes <see cref="VersionDelta"/> as "none" / "patch" / "minor" / "major"
/// so the wire value is stable and lowercase regardless of the host JSON options.
/// </summary>
internal sealed class LowerCaseVersionDeltaConverter : JsonStringEnumConverter
{
    public LowerCaseVersionDeltaConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

/// <summary>
/// What is known about one package: the version running in this process, the newest
/// version published to the feed, and the step between them.
/// </summary>
/// <param name="Package">NuGet package id, e.g. <c>Herald.OSS</c>.</param>
/// <param name="Current">The version running in this process.</param>
/// <param name="Latest">
/// The newest published version. Equals <paramref name="Current"/> when the feed was
/// unreachable or the check is disabled, so a consumer never has to null-check it.
/// </param>
/// <param name="UpdateAvailable">True when <paramref name="Latest"/> is newer than <paramref name="Current"/>.</param>
/// <param name="Delta">Size of the step. <see cref="VersionDelta.None"/> whenever <paramref name="UpdateAvailable"/> is false.</param>
/// <param name="FeedReachable">
/// False when the check was disabled, timed out, or the feed answered with anything
/// other than a usable version list. False is a normal state on an offline demo box,
/// not an error.
/// </param>
public sealed record PackageVersionAdvice(
    string Package,
    string Current,
    string Latest,
    bool UpdateAvailable,
    VersionDelta Delta,
    bool FeedReachable);

/// <summary>
/// The version envelope served by <c>GET /api/system/version</c> and read by the
/// startup banner.
/// </summary>
/// <param name="Product">The installed tool package id.</param>
/// <param name="UpdateAvailable">
/// Mirrors the TOOL package, because <paramref name="UpdateCommand"/> is what fixes it.
/// A newer Herald.OSS that the tool has not been repacked against shows up as an update
/// on its own entry in <paramref name="Packages"/> while this stays false: running the
/// command would get the user nothing.
/// </param>
/// <param name="UpdateCommand">The exact command a user runs to update. Always present, copy-friendly.</param>
/// <param name="Packages">
/// Per-package advice, each entry carrying its own <see cref="PackageVersionAdvice.Package"/>.
/// A list rather than a map because the host JSON options camel-case dictionary KEYS, which
/// would put "herald.OSS" on the wire and make the package id unusable as a lookup.
/// </param>
public sealed record VersionReport(
    string Product,
    bool UpdateAvailable,
    string UpdateCommand,
    IReadOnlyList<PackageVersionAdvice> Packages)
{
    /// <summary>
    /// The advice for <paramref name="packageId"/>, or <see langword="null"/> when the
    /// report does not cover that package. Case-insensitive, as NuGet ids are.
    /// </summary>
    public PackageVersionAdvice? Find(string packageId)
    {
        foreach (var advice in Packages)
        {
            if (string.Equals(advice.Package, packageId, StringComparison.OrdinalIgnoreCase))
            {
                return advice;
            }
        }
        return null;
    }
}
