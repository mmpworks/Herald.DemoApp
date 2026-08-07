using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Reads published versions from the public NuGet flat-container index, the same
/// unauthenticated endpoint <c>dotnet tool update</c> itself reads.
/// </summary>
/// <remarks>
/// Privacy: the request is a plain GET with an empty body. The only outbound
/// information is the package id, which is a compile-time constant. No telemetry,
/// no identifiers, nothing about the user or the machine leaves the process.
/// </remarks>
public sealed class NuGetFlatContainerFeed : INuGetVersionFeed, IDisposable
{
    private const string FlatContainerRoot = "https://api.nuget.org/v3-flatcontainer/";

    private static readonly JsonSerializerOptions IndexJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;

    /// <summary>Creates the feed with the supplied per-request timeout.</summary>
    public NuGetFlatContainerFeed(TimeSpan timeout)
    {
        _http = new HttpClient { Timeout = timeout };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>?> GetPublishedVersionsAsync(
        string packageId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return null;
        }

        try
        {
            // Flat-container paths are lowercase by protocol.
            var url = new Uri(FlatContainerRoot + packageId.ToLowerInvariant() + "/index.json");
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var index = await JsonSerializer
                .DeserializeAsync<FlatContainerIndex>(stream, IndexJsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return index?.Versions;
        }
        catch (Exception)
        {
            // Fail-soft by contract: a timeout, a DNS failure, a proxy 407, a malformed
            // body, or a cancelled wait all mean the same thing to the caller, which is
            // "we do not know". An offline demo box must behave exactly like an online
            // one that happens to be current. See INuGetVersionFeed for the contract.
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    /// <summary>Shape of the flat-container index document: a single version array.</summary>
    private sealed record FlatContainerIndex(
        [property: JsonPropertyName("versions")] IReadOnlyList<string>? Versions);
}
