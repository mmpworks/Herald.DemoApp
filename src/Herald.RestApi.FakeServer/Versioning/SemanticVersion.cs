using System;
using System.Globalization;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// A parsed major.minor.patch[-prerelease][+build] version, ordered per semver 2.0.
/// Pure value type: parsing, comparison, and delta classification have no I/O, which
/// is why the whole update-availability decision is testable without a network.
/// </summary>
/// <remarks>
/// Build metadata is parsed off and then ignored, exactly as semver specifies, so
/// 1.0.0+a and 1.0.0+b are the same version. A prerelease sorts BELOW its release
/// (1.0.0-rc.1 is older than 1.0.0), so a user on a prerelease is correctly told the
/// release is newer.
/// </remarks>
public readonly struct SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private SemanticVersion(int major, int minor, int patch, string prerelease, string text)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
        Text = text;
    }

    /// <summary>Major component.</summary>
    public int Major { get; }

    /// <summary>Minor component. Zero when the source text omitted it.</summary>
    public int Minor { get; }

    /// <summary>Patch component. Zero when the source text omitted it.</summary>
    public int Patch { get; }

    /// <summary>Prerelease label without the leading dash; empty for a release version.</summary>
    public string Prerelease { get; }

    /// <summary>True when this version carries a prerelease label.</summary>
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    /// <summary>
    /// The version as it should be displayed: the source text with build metadata
    /// stripped. Empty for a default-constructed value.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Parses <paramref name="text"/>. Returns false (leaving <paramref name="version"/>
    /// at its default) for null, empty, or malformed input rather than throwing: the
    /// inputs here are a NuGet feed version list and an assembly attribute, and one
    /// unparseable entry must not take the whole check down.
    /// </summary>
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var core = text!.Trim();

        // Build metadata is not part of precedence: strip it before anything else.
        var plus = core.IndexOf('+');
        if (plus >= 0)
        {
            core = core.Substring(0, plus);
        }

        var prerelease = string.Empty;
        var dash = core.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = core.Substring(dash + 1);
            core = core.Substring(0, dash);
            if (prerelease.Length == 0)
            {
                return false;
            }
        }

        var parts = core.Split('.');
        if (parts.Length == 0 || parts.Length > 4)
        {
            return false;
        }

        // NuGet publishes 4-part versions (1.2.3.4). The fourth field carries no semver
        // meaning; read the first three and drop the revision so such a version still
        // compares sensibly instead of being discarded outright.
        if (!TryReadComponent(parts, 0, out var major)
            || !TryReadComponent(parts, 1, out var minor)
            || !TryReadComponent(parts, 2, out var patch)
            || (parts.Length == 4 && !TryReadComponent(parts, 3, out _)))
        {
            return false;
        }

        var display = prerelease.Length == 0 ? core : core + "-" + prerelease;
        version = new SemanticVersion(major, minor, patch, prerelease, display);
        return true;
    }

    /// <summary>
    /// Reads component <paramref name="index"/> as a non-negative integer. A missing
    /// component is zero (1.2 means 1.2.0); a present-but-non-numeric component fails
    /// the parse.
    /// </summary>
    private static bool TryReadComponent(string[] parts, int index, out int value)
    {
        if (index >= parts.Length)
        {
            value = 0;
            return true;
        }

        return int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Classifies the step from <paramref name="current"/> to <paramref name="candidate"/>.
    /// Returns <see cref="VersionDelta.None"/> when the candidate is not newer, so a
    /// caller can treat "no delta" and "no update" as the same answer.
    /// </summary>
    /// <remarks>
    /// A difference that is prerelease-only (same numeric core) classifies as
    /// <see cref="VersionDelta.Patch"/>, the smallest step we can honestly claim.
    /// </remarks>
    public static VersionDelta Classify(SemanticVersion current, SemanticVersion candidate)
    {
        if (candidate.CompareTo(current) <= 0)
        {
            return VersionDelta.None;
        }
        if (candidate.Major != current.Major)
        {
            return VersionDelta.Major;
        }
        if (candidate.Minor != current.Minor)
        {
            return VersionDelta.Minor;
        }
        return VersionDelta.Patch;
    }

    /// <inheritdoc/>
    public int CompareTo(SemanticVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0) return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0) return result;
        result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;
        return ComparePrerelease(Prerelease, other.Prerelease);
    }

    /// <summary>
    /// Semver prerelease precedence: no label outranks any label; otherwise compare
    /// dot-separated identifiers left to right, numeric identifiers numerically and
    /// below alphanumeric ones, and a shorter identifier list below a longer one that
    /// matches on every shared field.
    /// </summary>
    private static int ComparePrerelease(string left, string right)
    {
        var leftEmpty = string.IsNullOrEmpty(left);
        var rightEmpty = string.IsNullOrEmpty(right);
        if (leftEmpty || rightEmpty)
        {
            if (leftEmpty && rightEmpty) return 0;
            return leftEmpty ? 1 : -1;
        }

        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var shared = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < shared; i++)
        {
            var result = CompareIdentifier(leftParts[i], rightParts[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftValue);
        var rightNumeric = int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightValue);

        if (leftNumeric && rightNumeric) return leftValue.CompareTo(rightValue);
        if (leftNumeric) return -1;
        if (rightNumeric) return 1;
        return string.CompareOrdinal(left, right);
    }

    /// <inheritdoc/>
    public bool Equals(SemanticVersion other) => CompareTo(other) == 0;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Major, Minor, Patch, StringComparer.Ordinal.GetHashCode(Prerelease ?? string.Empty));

    /// <inheritdoc/>
    public override string ToString() => Text ?? string.Empty;

    /// <summary>Equality by semver precedence (build metadata ignored).</summary>
    public static bool operator ==(SemanticVersion left, SemanticVersion right) => left.Equals(right);

    /// <summary>Inequality by semver precedence.</summary>
    public static bool operator !=(SemanticVersion left, SemanticVersion right) => !left.Equals(right);

    /// <summary>Orders by semver precedence.</summary>
    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;

    /// <summary>Orders by semver precedence.</summary>
    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;

    /// <summary>Orders by semver precedence.</summary>
    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;

    /// <summary>Orders by semver precedence.</summary>
    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;
}
