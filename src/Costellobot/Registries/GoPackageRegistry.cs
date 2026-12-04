// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Hybrid;

namespace MartinCostello.Costellobot.Registries;

/// <summary>
/// A class representing the Go module proxy.
/// </summary>
/// <param name="client">The HTTP client to use to query the Go module proxy.</param>
/// <param name="cache">The cache to use for responses from the Go module proxy.</param>
public sealed partial class GoPackageRegistry(
    HttpClient client,
    HybridCache cache) : PackageRegistry(client)
{
    private const string GitHubHost = "github.com";

    private static readonly HybridCacheEntryOptions CacheEntryOptions = new() { Expiration = TimeSpan.FromHours(1) };
    private static readonly string[] CacheTags = ["all", "go-pkg"];

    public override DependencyEcosystem Ecosystem => DependencyEcosystem.GoModules;

    public override async Task<IReadOnlyList<string>> GetPackageOwnersAsync(
        RepositoryId repository,
        string id,
        string version,
        CancellationToken cancellationToken)
    {
        var normalizedVersion = $"v{version}";

        if (version.Length is 0 ||
            !TryCreateRequestUri(id, normalizedVersion, out var uri))
        {
            return [];
        }

        // The owner is derived from the origin of the module's source code as recorded by the Go module proxy,
        // rather than from the module's path, so that modules with vanity import paths (e.g. "go.opentelemetry.io/otel")
        // can be attributed to the owner of the repository the module's code is actually served from.
        // See https://go.dev/ref/mod#goproxy-protocol.
        string? owner = await cache.GetOrCreateAsync(
            $"go-mod:{id}@{normalizedVersion}",
            (Client, uri, id, normalizedVersion),
            static async (context, token) =>
            {
                ModuleInfo? module;

                try
                {
                    module = await context.Client.GetFromJsonAsync(context.uri, GoPackageJsonSerializerContext.Default.ModuleInfo, token);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    return null;
                }

                return GetOwner(context.id, context.normalizedVersion, module);
            },
            CacheEntryOptions,
            CacheTags,
            cancellationToken);

        return owner is null ? [] : [owner];
    }

    private static string? GetOwner(string id, string version, ModuleInfo? module)
    {
        // Only consider the module's owner if the specific version exists.
        if (module is null || !string.Equals(version, module.Version, StringComparison.Ordinal))
        {
            return null;
        }

        // The owner is only identified for modules whose source is hosted in GitHub
        // (e.g. "github.com/martincostello"), as other hosts do not have a consistent
        // notion of an owner that can be derived from the URL of the repository.
        if (module.Origin?.Url is { Length: > 0 } url)
        {
            return TryGetGitHubOwner(url);
        }

        // Older entries in the proxy may not have the origin of the module recorded. If the module's
        // path is in GitHub then its source can only have come from there, so the module's path is
        // sufficient to identify the owner (e.g. "github.com/martincostello/costellobot").
        if (id.StartsWith($"{GitHubHost}/", StringComparison.Ordinal))
        {
            var parts = id.Split('/', StringSplitOptions.None);

            if (parts.Length > 2 && parts[1].Length > 0)
            {
                return string.Join('/', parts.Take(2));
            }
        }

        return null;
    }

    private static string? TryGetGitHubOwner(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) &&
            string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase))
        {
            // The first segment of the path is the owner; the second is the repository.
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length > 1)
            {
                return $"{GitHubHost}/{segments[0]}";
            }
        }

        return null;
    }

    private static bool TryCreateRequestUri(
        string id,
        string version,
        [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;

        // Avoid any value that could be used to alter the path of the request.
        // See https://go.dev/ref/mod#go-mod-file-ident for the valid characters.
        var parts = id.Split('/');

        // A module path may consist solely of a domain (e.g. "go4.org"), so
        // the only requirement of the first element is that it contains a dot.
        if (!parts[0].Contains('.', StringComparison.Ordinal) ||
            !parts.All(static (part) => IsValidName(part, allowPlus: false)) ||
            !IsValidName(version, allowPlus: true))
        {
            return false;
        }

        // The proxy protocol requires that upper-case letters are
        // encoded as an exclamation mark followed by the lower-case letter.
        // No further escaping is required as all other characters have been validated as safe.
        var path = string.Join('/', parts.Select(static (part) => EscapeCase(part)));
        var escapedVersion = EscapeCase(version);

        uri = new Uri($"{path}/@v/{escapedVersion}.info", UriKind.Relative);
        return true;
    }

    private static bool IsValidName(string value, bool allowPlus)
    {
        if (value.Length is 0 || value is "." or "..")
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' || (allowPlus && c is '+')))
            {
                return false;
            }
        }

        return true;
    }

    private static string EscapeCase(string value)
    {
        var builder = new StringBuilder(value.Length);

        foreach (char c in value)
        {
            if (char.IsAsciiLetterUpper(c))
            {
                builder.Append('!').Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private sealed class ModuleInfo
    {
        [JsonPropertyName("Version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("Origin")]
        public ModuleOrigin? Origin { get; set; }
    }

    private sealed class ModuleOrigin
    {
        [JsonPropertyName("URL")]
        public string? Url { get; set; }
    }

    [ExcludeFromCodeCoverage]
    [JsonSerializable(typeof(ModuleInfo))]
    private sealed partial class GoPackageJsonSerializerContext : JsonSerializerContext;
}
