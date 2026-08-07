using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Resolves on-disk paths for per-pipeline Live Viewer JSON files and validates
/// tenant/pipeline ids before they are used in path construction.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists separately:</b> the JSON persistence decorator and the boot
/// hydrator both need to map (tenant, pipeline) to a file path. Putting the rules in
/// one place keeps the path shape, the safe-id regex, and the directory layout in a
/// single audit-able surface. A reviewer reads this file once to know every path the
/// FakeServer can write to under the data directory.
/// </para>
/// <para>
/// <b>Path traversal defense:</b> tenant/pipeline ids reach the FakeServer as raw
/// route segments (<c>/api/tenants/{tenantId}/pipelines/{pipelineId}/...</c>). Without
/// validation, an id like <c>../../windows/system32</c> would escape the data directory
/// at file-write time. The <see cref="SafeIdPattern"/> regex pins ids to the same
/// character class the in-memory store's slugger emits, so anything reaching the
/// persistence layer is rejected with a <see cref="ValidationException"/> before any
/// path is constructed.
/// </para>
/// </remarks>
internal static class LiveViewerStatePaths
{
    /// <summary>
    /// Default subdirectory under the host's content root where per-tenant state lives.
    /// </summary>
    public const string DefaultRelativeDirectory = "data/live-viewer";

    /// <summary>
    /// File extension applied to every per-pipeline state file. The <c>.json</c> shape
    /// keeps operator tooling (text editors, jq, diff) working without ceremony.
    /// </summary>
    public const string FileExtension = ".json";

    /// <summary>
    /// Regex pinning safe id values. Mirrors the character class
    /// <see cref="IdSlugger"/> emits — alphanumerics plus dot/underscore/hyphen.
    /// Names like <c>order-service</c>, <c>enricher.host-id</c>, <c>steve-level</c> all
    /// pass; ids containing path separators, parent-directory tokens, or control chars
    /// all fail.
    /// </summary>
    // Anchored start to end. The set is intentionally tight; broaden only with care.
    private static readonly Regex SafeIdPattern = new(
        @"^[A-Za-z0-9._-]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Validates an id and returns it unchanged when safe. Throws when the id contains
    /// any character outside <see cref="SafeIdPattern"/>.
    /// </summary>
    /// <exception cref="ValidationException">
    /// Thrown when the id is null/empty/whitespace or contains an unsafe character.
    /// </exception>
    public static string RequireSafeId(string id, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern.IsMatch(id))
        {
            throw new ValidationException(
                $"{fieldName} '{id}' is not safe for persistence; allowed characters: A-Z a-z 0-9 . _ -");
        }
        return id;
    }

    /// <summary>
    /// Resolves the absolute file path for the (tenant, pipeline) pair. Validates both
    /// ids before constructing the path. Creates the per-tenant directory on demand.
    /// </summary>
    public static string ResolveFilePath(
        string dataDirectory,
        TenantId tenantId,
        PipelineId pipelineId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var safeTenant = RequireSafeId(tenantId.Value, "tenantId");
        var safePipeline = RequireSafeId(pipelineId.Value, "pipelineId");
        var tenantDir = Path.Combine(dataDirectory, safeTenant);
        Directory.CreateDirectory(tenantDir);
        return Path.Combine(tenantDir, safePipeline + FileExtension);
    }

    /// <summary>
    /// Resolves the data directory from a relative or absolute path against the host's
    /// content root. Relative paths anchor under <paramref name="contentRoot"/>; absolute
    /// paths pass through (operators may point at a shared volume in a container).
    /// </summary>
    public static string ResolveDataDirectory(string contentRoot, string? configuredDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        var relativeOrAbsolute = string.IsNullOrWhiteSpace(configuredDirectory)
            ? DefaultRelativeDirectory
            : configuredDirectory!;
        return Path.IsPathRooted(relativeOrAbsolute)
            ? relativeOrAbsolute
            : Path.Combine(contentRoot, relativeOrAbsolute);
    }
}
