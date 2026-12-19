// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using MartinCostello.Costellobot.Registries;
using NuGet.Versioning;
using Octokit;
using YamlDotNet.Serialization;
using DependencyUpdate = (string Name, string? Version, string? UpdateType, string? Previous);

namespace MartinCostello.Costellobot;

public sealed partial class GitCommitAnalyzer(
    GitHubWebhookContext context,
    IEnumerable<IPackageRegistry> registries,
    ITrustStore trustStore,
    ILogger<GitCommitAnalyzer> logger)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly SearchValues<char> NewLineCharacters = SearchValues.Create("\r\n\f\u0085\u2028\u2029");
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();
    private static readonly IDeserializer YamlDeserializer = new StaticDeserializerBuilder(new AppYamlSerializerContext())
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly (string Prefix, string Suffix)[] VersionPatterns =
    [
        (@"(Bumps|Updates) ", @" from (?<from>\d[^ ]*) to (?<to>\d[^ \n]*)\."), // Normal version updates
        (@"(Bumps|Updates) `", @"` from (?<from>\d[^ ]*) to (?<to>\d[^ \n]*)\.?\r?$"), // Normal version updates with escaped name
        (@"(Bumps|Updates) \[", @"\]\(.*\) from (?<from>\d[^ ]*) to (?<to>\d[^ \n]*)\.?\r?$"), // Normal version updates with link to repo
        (@"(Bumps|Updates) `?", @"`? from \`(?<from>[\da-f][^ ]*)\` to \`(?<to>[\da-f][^ \n]*)\`\.?\r?$"), // Git submodule updates
        (@"(Bumps|Updates) \[", @"\]\(.*\) from \`(?<from>[\da-f][^ ]*)\` to \`(?<to>[\da-f][^ \n]*)\`\.?"), // Git submodule updates with link to repo
        (@"\[", @"\]\(.*\)\.\s+\- \[Commits\]\(.*\/(?<from>\d[^ ]*)\.\.\.(?<to>\d[^ \n]*)\)"), // Grouped version update that updates one package
    ];

    private readonly ImmutableList<IPackageRegistry> _registries = [.. registries];

    public static bool TryParseVersionNumber(
        string commitMessage,
        string dependencyName,
        [NotNullWhen(true)] out string? version)
    {
        version = null;

        // All of the patterns require the dependency name to appear
        // verbatim, so avoid evaluating any regular expressions if it does not.
        if (!commitMessage.Contains(dependencyName, StringComparison.Ordinal))
        {
            return false;
        }

        // Extract the version numbers from the commit message.
        // See https://github.com/dependabot/fetch-metadata/blob/d9606730415777cc0dc46d64c4ce0e16624bd714/src/dependabot/update_metadata.ts#L30
        string escapedName = Regex.Escape(dependencyName).Replace("/", @"\/", StringComparison.Ordinal);

        foreach ((var prefix, var suffix) in VersionPatterns)
        {
            var pattern = string.Concat(prefix, escapedName, suffix);
            var match = Regex.Match(commitMessage, pattern, RegexOptions.Multiline, RegexTimeout);
            var group = match.Groups["to"];

            if (group.Success)
            {
                version = group.Value.Trim().TrimEnd('.');
                return true;
            }
        }

        return false;
    }

    public async Task<(DependencyEcosystem Ecosystem, IDictionary<string, (bool Trusted, string? Version)> Dependencies)> GetDependencyTrustAsync(
        RepositoryId repository,
        string? reference,
        GitHubCommit commit,
        Func<CancellationToken, Task<string?>> diff,
        CancellationToken cancellationToken)
    {
        return await GetDependencyTrustCoreAsync(
            repository,
            reference,
            commit.Sha,
            commit.Commit.Message,
            diff,
            cancellationToken);
    }

    public async Task<(DependencyEcosystem Ecosystem, IDictionary<string, (bool Trusted, string? Version)> Dependencies)> GetDependencyTrustAsync(
        RepositoryId repository,
        string? reference,
        string sha,
        string commitMessage,
        string? diff,
        CancellationToken cancellationToken)
    {
        return await GetDependencyTrustCoreAsync(
            repository,
            reference,
            sha,
            commitMessage,
            (_) => Task.FromResult(diff),
            cancellationToken);
    }

    public async Task<bool> IsTrustedDependencyUpdateAsync(
        RepositoryId repository,
        string? reference,
        GitHubCommit commit,
        Func<CancellationToken, Task<string?>> diff,
        CancellationToken cancellationToken)
    {
        return await IsTrustedDependencyUpdateCoreAsync(
            repository,
            reference,
            commit.Sha,
            commit.Commit.Message,
            diff,
            cancellationToken);
    }

    public async Task<bool> IsTrustedDependencyUpdateAsync(
        RepositoryId repository,
        string? reference,
        string sha,
        string commitMessage,
        string? diff,
        CancellationToken cancellationToken)
    {
        return await IsTrustedDependencyUpdateCoreAsync(
            repository,
            reference,
            sha,
            commitMessage,
            (_) => Task.FromResult(diff),
            cancellationToken);
    }

    internal static List<DependencyUpdate> ParseDependencies(string commitMessage)
    {
        var updates = new HashSet<DependencyUpdate>();

        // Look for dependabot YAML metadata in the commit message
        if (TryGetDependabotYaml(commitMessage, out var yaml))
        {
            ParseDependabotYaml(yaml, updates);
        }
        else
        {
            // Look for renovate Markdown metadata in the commit message.
            int start = commitMessage.IndexOf('|', StringComparison.Ordinal);
            int end = commitMessage.LastIndexOf('|', StringComparison.Ordinal);

            if (start > -1 && ((end - start) > 1))
            {
                var markdown = commitMessage.Substring(start, end - start + 1);
                ParseRenovateMarkdown(markdown, updates);
            }
        }

        return [.. updates];

        static bool TryGetDependabotYaml(string commitMessage, [NotNullWhen(true)] out string? yaml)
        {
            // Find the non-empty lines of the commit message, where a line can be
            // terminated by any of the characters that string.ReplaceLineEndings() recognizes.
            var lines = new List<System.Range>();
            var remaining = commitMessage.AsSpan();
            int position = 0;

            while (!remaining.IsEmpty)
            {
                int index = remaining.IndexOfAny(NewLineCharacters);
                int length = index < 0 ? remaining.Length : index;

                if (length > 0)
                {
                    lines.Add(new(position, position + length));
                }

                if (index < 0)
                {
                    break;
                }

                int consumed = index + 1;

                if (remaining[index] is '\r' && consumed < remaining.Length && remaining[consumed] is '\n')
                {
                    consumed++;
                }

                remaining = remaining[consumed..];
                position += consumed;
            }

            int start = IndexOf(commitMessage, lines, "---");
            int end = IndexOf(commitMessage, lines, "...");

            if (start > -1 && ((end - start) > 1))
            {
                yaml = Join(commitMessage, CollectionsMarshal.AsSpan(lines)[(start + 1)..(end - 1)]);
                return true;
            }

            yaml = null;
            return false;

            static int IndexOf(string text, List<System.Range> lines, string value)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    if (text.AsSpan(lines[i]).SequenceEqual(value))
                    {
                        return i;
                    }
                }

                return -1;
            }

            static string Join(string text, ReadOnlySpan<System.Range> lines)
            {
                if (lines.IsEmpty)
                {
                    return string.Empty;
                }

                int length = lines.Length - 1;

                foreach (var line in lines)
                {
                    length += text.AsSpan(line).Length;
                }

                var builder = new StringBuilder(length);

                for (int i = 0; i < lines.Length; i++)
                {
                    if (i > 0)
                    {
                        builder.Append('\n');
                    }

                    builder.Append(text.AsSpan(lines[i]));
                }

                return builder.ToString();
            }
        }

        static void ParseDependabotYaml(string yaml, HashSet<DependencyUpdate> updates)
        {
            DependabotMetadata? metadata;

            try
            {
                using var reader = new StringReader(yaml);
                metadata = YamlDeserializer.Deserialize<DependabotMetadata>(reader);
            }
            catch (Exception)
            {
                return;
            }

            if (metadata?.Dependencies is { Count: > 0 } dependencies)
            {
                foreach (var dependency in dependencies)
                {
                    if (dependency?.DependencyName is { Length: > 0 } name)
                    {
                        updates.Add((name, dependency.DependencyVersion, dependency.UpdateType, null));
                    }
                }
            }
        }

        static void ParseRenovateMarkdown(string markdown, HashSet<DependencyUpdate> updates)
        {
            var document = Markdown.Parse(markdown, MarkdownPipeline);

            // Find the first table in the document
            if (document.Descendants<Table>().FirstOrDefault() is { } table)
            {
                // | datasource | package                   | from  | to    |
                // | ---------- | ------------------------- | ----- | ----- |
                // | nuget      | xunit.runner.visualstudio | 3.1.0 | 3.1.1 |
                // | nuget      | xunit.v3                  | 2.0.2 | 2.0.3 |
                foreach (var row in table.Descendants<TableRow>().Where((p) => !p.IsHeader))
                {
                    if (row.Descendants<TableCell>().ToArray() is not { Length: 4 } cells)
                    {
                        continue;
                    }

                    if (GetCellValue(cells, 1, markdown) is { Length: > 0 } name)
                    {
                        string from = GetCellValue(cells, 2, markdown).TrimStart('v');
                        string to = GetCellValue(cells, 3, markdown).TrimStart('v');

                        string? updateType = GetUpdateType(from, to);

                        updates.Add((name, to, updateType, from));
                    }
                }
            }
        }

        static string GetCellValue(TableCell[] cells, int index, string markdown)
        {
            var span = cells[index].Span;
            return span.IsEmpty ? string.Empty : markdown.AsSpan(span.Start, span.Length).Trim().ToString();
        }
    }

    private static string? GetUpdateType(string from, string to)
    {
        string? updateType = null;

        if (NuGetVersion.TryParse(from, out var versionFrom) &&
            NuGetVersion.TryParse(to, out var versionTo))
        {
            if (versionFrom.Major < versionTo.Major)
            {
                updateType = "version-update:semver-major";
            }
            else if (versionFrom.Minor < versionTo.Minor)
            {
                updateType = "version-update:semver-minor";
            }
            else
            {
                updateType = "version-update:semver-patch";
            }
        }

        return updateType;
    }

    private static DependencyEcosystem ParseEcosystem(string? reference)
    {
        // Special case for use of martincostello/update-dotnet-sdk with dotnet-outdated to also update NuGet packages.
        // See https://github.com/martincostello/update-dotnet-sdk#advanced-example-workflow.
        if (reference?.StartsWith("update-dotnet-sdk-", StringComparison.Ordinal) == true)
        {
            return DependencyEcosystem.NuGet;
        }

        // Approach based on what Dependabot itself does to parse commits to generate release notes.
        // See https://github.com/dependabot/fetch-metadata/blob/d9606730415777cc0dc46d64c4ce0e16624bd714/src/dependabot/update_metadata.ts#L55.
        // Example ref (branch) names:
        // * dependabot/github_actions/actions/dependency-review-action-2
        // * dependabot/npm_and_yarn/src/Costellobot/typescript-eslint/eslint-plugin-5.31.0
        // * dependabot/nuget/Microsoft.IdentityModel.JsonWebTokens-6.22.0
        string[] parts = reference?.Split('/') ?? [];

        if (parts is null ||
            parts.Length < 3 ||
            !(string.Equals(parts[0], "dependabot", StringComparison.Ordinal) ||
              string.Equals(parts[0], "renovate", StringComparison.Ordinal)))
        {
            return DependencyEcosystem.Unknown;
        }

        var parsed = parts[1] switch
        {
            "bundler" => DependencyEcosystem.Ruby,
            "docker" or "dockerfile" or "docker-compose" => DependencyEcosystem.Docker,
            "github-actions" or "github_actions" => DependencyEcosystem.GitHubActions,
            "github-releases" => DependencyEcosystem.GitHubRelease,
            "git-submodules" or "submodules" => DependencyEcosystem.GitSubmodule,
            "go" or "gomod" or "go_modules" => DependencyEcosystem.GoModules,
            "html" => DependencyEcosystem.Html,
            "maven" => DependencyEcosystem.Maven,
            "npm" or "npm_and_yarn" => DependencyEcosystem.Npm,
            "nuget" => DependencyEcosystem.NuGet,
            "pip" or "pip_requirements" or "pypi" => DependencyEcosystem.PyPI,
            _ => DependencyEcosystem.Unsupported,
        };

        if (parsed is DependencyEcosystem.Unsupported && parts[0] is "renovate" && parts[1] is "regex")
        {
            // Assume that renovate updates from regexes are for GitHub releases
            parsed = DependencyEcosystem.GitHubRelease;
        }

        return parsed;
    }

    private static async Task<string?> TryGetDependencyVersionAsync(
        DependencyEcosystem ecosystem,
        string dependency,
        string commitMessage,
        Func<Task<string?>> getDiff)
    {
        if (TryParseVersionNumber(commitMessage, dependency, out var version))
        {
            return version;
        }

        // See https://github.com/dependabot/dependabot-core/issues/8217.
        // Use the Git diff for the commit and try to parse it to get
        // the version of the dependency that was updated if it could not
        // otherwise be determined.
        if (ecosystem is DependencyEcosystem.NuGet or DependencyEcosystem.Npm or DependencyEcosystem.PyPI &&
            await getDiff() is { Length: > 0 } diff &&
            GitDiffParser.TryParseUpdatedPackages(diff, ecosystem, out var updates))
        {
            var name = ecosystem is DependencyEcosystem.PyPI ? GitDiffParser.NormalizePythonPackageName(dependency) : dependency;

            if (updates.TryGetValue(name, out var update))
            {
                version = update.To;
            }
        }

        return version;
    }

    private async Task<(DependencyEcosystem Ecosystem, IDictionary<string, (bool Trusted, string? Version)> Dependencies)> GetDependencyTrustCoreAsync(
        RepositoryId repository,
        string? reference,
        string sha,
        string commitMessage,
        Func<CancellationToken, Task<string?>> diff,
        CancellationToken cancellationToken)
    {
        var ecosystem = ParseEcosystem(reference);

        if (ecosystem is DependencyEcosystem.Unknown or DependencyEcosystem.Unsupported)
        {
            return (ecosystem, new Dictionary<string, (bool Trusted, string? Version)>(0));
        }

        var dependencies = await GetDependencyTrustAsync(
            repository,
            reference,
            sha,
            commitMessage,
            diff,
            ecosystem,
            stopAfterFirstUntrustedDependency: false,
            cancellationToken);

        return (ecosystem, dependencies);
    }

    private async Task<bool> IsTrustedDependencyUpdateCoreAsync(
        RepositoryId repository,
        string? reference,
        string sha,
        string commitMessage,
        Func<CancellationToken, Task<string?>> diff,
        CancellationToken cancellationToken)
    {
        var ecosystem = ParseEcosystem(reference);

        if (ecosystem is DependencyEcosystem.Unknown or DependencyEcosystem.Unsupported)
        {
            return false;
        }

        var dependencies = await GetDependencyTrustAsync(
            repository,
            reference,
            sha,
            commitMessage,
            diff,
            ecosystem,
            stopAfterFirstUntrustedDependency: true,
            cancellationToken);

        bool isTrusted = dependencies.Count > 0 && dependencies.Values.All((p) => p.Trusted);

        if (isTrusted)
        {
            Log.TrustedDependenciesUpdated(
                logger,
                sha,
                repository,
                dependencies.Count);
        }

        return isTrusted;
    }

    private async Task<Dictionary<string, (bool Trusted, string? Version)>> GetDependencyTrustAsync(
        RepositoryId repository,
        string? reference,
        string sha,
        string commitMessage,
        Func<CancellationToken, Task<string?>> diff,
        DependencyEcosystem ecosystem,
        bool stopAfterFirstUntrustedDependency,
        CancellationToken cancellationToken)
    {
        Task<string?>? diffTask = null;

        Task<string?> GetDiffAsync() => diffTask ??= diff(cancellationToken);

        var dependencies = ParseDependencies(commitMessage);

        // Renovate updates for just the digest do not contain any commit metadata
        if (dependencies.Count < 1 &&
            ecosystem is DependencyEcosystem.Docker &&
            await GetDiffAsync() is { } dockerDiff &&
            GitDiffParser.TryParseUpdatedPackages(dockerDiff, ecosystem, out var updates))
        {
            dependencies = [.. updates.Select((p) => new DependencyUpdate(p.Key, p.Value.To, GetUpdateType(p.Value.From, p.Value.To), p.Value.From))];
        }

        if (dependencies.Count < 1)
        {
            return [];
        }

#pragma warning disable CA1873
        if (logger.IsEnabled(LogLevel.Information))
        {
            Log.CommitUpdatesDependencies(
                logger,
                sha,
                repository,
                [.. dependencies.Select((p) => p.Name)]);
        }
#pragma warning restore CA1873

        // First do a simple lookup by name
        if (!context.WebhookOptions.TrustedEntities.Dependencies.TryGetValue(ecosystem, out var trustedDependencies))
        {
            trustedDependencies = [];
        }

        Dictionary<string, (bool Trusted, string? Version)> dependencyTrust = [with(dependencies.Count)];

        foreach (var dependency in dependencies)
        {
            dependencyTrust[dependency.Name] = (false, dependency.Version);
        }

        var dependenciesToIgnore = await GetIgnoredDependenciesAsync(repository, reference, ecosystem);
        var ignoredDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string dependency, string? version, string? updateType, _) in dependencies)
        {
            static bool IsMatch(string input, string pattern, ILogger logger, bool resultOnError)
            {
                try
                {
                    return pattern is "*" || RegexCache.GetOrAdd(pattern, RegexOptions.None, RegexTimeout).IsMatch(input);
                }
                catch (Exception ex) when (ex is RegexMatchTimeoutException or RegexParseException)
                {
                    Log.FailedToEvaluateRegularExpression(logger, pattern, input, ex);
                    return resultOnError;
                }
            }

            bool ignored = dependenciesToIgnore
                .Any((p) =>
                    (p.UpdateType is null || string.Equals(updateType, p.UpdateType, StringComparison.Ordinal)) &&
                    IsMatch(dependency, p.Name, logger, resultOnError: true));

            if (ignored)
            {
                Log.UpdateToDependencyIsIgnoredByDependabot(logger, reference, repository, dependency);
                ignoredDependencies.Add(dependency);
            }

            if (!ignored &&
                trustedDependencies.Any((p) => IsMatch(dependency, p, logger, resultOnError: false)))
            {
                Log.TrustedDependencyNameUpdated(
                    logger,
                    sha,
                    repository,
                    dependency);

                dependencyTrust[dependency] = (true, version);
            }
            else
            {
                Log.UntrustedDependencyNameUpdated(
                    logger,
                    sha,
                    repository,
                    dependency);
            }
        }

        var registriesForEcosystem = _registries
            .Where((p) => p.Ecosystem == ecosystem)
            .ToList();

        // If a dependency is not trusted by name alone, determine whether it is trusted through its owner or implicitly
        foreach ((string dependency, var trust) in dependencyTrust.Where((p) => !p.Value.Trusted))
        {
            string? version = trust.Version;

            if (ignoredDependencies.Contains(dependency))
            {
                // We only care if all dependencies are trusted, so stop looking on the first ignore
                if (stopAfterFirstUntrustedDependency)
                {
                    break;
                }
            }
            else
            {
                (bool trusted, version) = await IsTrustedByVersionOrOwnerAsync(
                    repository,
                    dependency,
                    version,
                    reference,
                    commitMessage,
                    cancellationToken);

                dependencyTrust[dependency] = (trusted, version);

                if (!trusted && stopAfterFirstUntrustedDependency)
                {
                    // We only care if all dependencies are trusted, so stop looking on the first failure
                    break;
                }
            }
        }

        foreach ((string dependency, var trust) in dependencyTrust.Where((p) => p.Value.Trusted))
        {
            var registry = registriesForEcosystem.FirstOrDefault();

            if (registry is null)
            {
                continue;
            }

            var update = dependencies.FirstOrDefault((p) => string.Equals(p.Name, dependency, StringComparison.OrdinalIgnoreCase));

            if (update == default || update.Version is null || update.Previous is null)
            {
                continue;
            }

            var wasAttested = await registry.GetPackageAttestationAsync(
                repository,
                dependency,
                update.Previous,
                cancellationToken);

            if (wasAttested is true)
            {
                var isAttested = await registry.GetPackageAttestationAsync(
                    repository,
                    dependency,
                    update.Version,
                    cancellationToken);

                if (isAttested is not true)
                {
                    // Revoke trust if any dependencies lost their attestation
                    Log.PackageIsNoLongerAttested(logger, dependency, update.Previous, update.Version, ecosystem);
                    dependencyTrust[dependency] = (false, update.Version);

                    if (stopAfterFirstUntrustedDependency)
                    {
                        // We only care if all dependencies are trusted, so stop looking on the first failure
                        break;
                    }
                }
            }
        }

        // Check the denylist for any trusted dependencies and revoke trust for denied versions
        foreach ((string dependency, var trust) in dependencyTrust.Where((p) => p.Value.Trusted).ToList())
        {
            string? version = trust.Version;

            if (version is null)
            {
                continue;
            }

            try
            {
                if (await trustStore.IsDeniedAsync(ecosystem, dependency, version, cancellationToken))
                {
                    Log.DependencyVersionIsDenied(logger, dependency, version, ecosystem);
                    dependencyTrust[dependency] = (false, version);

                    if (stopAfterFirstUntrustedDependency)
                    {
                        // We only care if all dependencies are trusted, so stop looking on the first denial
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                // Fail closed if the query fails so that we do not allow potentially denied dependencies to be treated as trusted
                Log.FailedToQueryDenyStore(logger, dependency, version, ecosystem, ex);
                dependencyTrust[dependency] = (false, version);
            }
        }

        return dependencyTrust;

        // If only one dependency was found, we can attempt to extract the version
        // from the commit message to see if the package was from a trusted publisher
        // or was trusted implicitly through prior approval of this specific version.
        async Task<(bool IsTrusted, string? Version)> IsTrustedByVersionOrOwnerAsync(
            RepositoryId repository,
            string dependency,
            string? version,
            string? reference,
            string commitMessage,
            CancellationToken cancellationToken)
        {
            if (ecosystem is DependencyEcosystem.Unknown or DependencyEcosystem.Unsupported)
            {
                return (false, version);
            }

            // Ownership can only be checked for ecosystems that have both trusted publishers
            // configured and a package registry. Ecosystems without them (such as HTML, where
            // there is no registry to query) must still be able to be trusted implicitly
            // through the trust store, so do not skip that check if ownership cannot be evaluated.
            bool canCheckOwners =
                context.WebhookOptions.TrustedEntities.Publishers.TryGetValue(ecosystem, out var publishers) &&
                publishers.Count > 0 &&
                registriesForEcosystem.Count > 0;

            string? resolvedVersion = version ?? await TryGetDependencyVersionAsync(ecosystem, dependency, commitMessage, GetDiffAsync);

            if (string.IsNullOrWhiteSpace(resolvedVersion))
            {
                return (false, canCheckOwners ? resolvedVersion : version);
            }

            if (canCheckOwners)
            {
                foreach (var registry in registriesForEcosystem)
                {
                    if (await IsTrustedDependencyOwnerAsync(
                            repository,
                            dependency,
                            resolvedVersion,
                            publishers!,
                            registry,
                            cancellationToken))
                    {
                        return (true, resolvedVersion);
                    }
                }
            }

            bool trusted = await IsTrustedDependencyVersionAsync(repository, ecosystem, dependency, resolvedVersion, cancellationToken);

            // Only report a version that was resolved for an untrusted dependency if ownership was evaluated
            return (trusted, trusted || canCheckOwners ? resolvedVersion : version);
        }

        async Task<bool> IsTrustedDependencyOwnerAsync(
            RepositoryId repository,
            string dependency,
            string version,
            IList<string> publishers,
            IPackageRegistry registry,
            CancellationToken cancellationToken)
        {
            try
            {
                var owners = await registry.GetPackageOwnersAsync(
                    repository,
                    dependency,
                    version,
                    cancellationToken);

                if (owners.Any(publishers.Contains))
                {
                    Log.TrustedDependencyOwnerUpdated(
                        logger,
                        reference,
                        repository,
                        dependency);

                    return true;
                }

                if (await registry.AreOwnersTrustedAsync(owners, cancellationToken))
                {
                    Log.TrustedDependencyOwnerViaRegistryUpdated(
                        logger,
                        reference,
                        repository,
                        dependency,
                        registry.Ecosystem);

                    return true;
                }

                Log.UntrustedDependencyOwnerUpdated(
                    logger,
                    reference,
                    repository,
                    dependency);
            }
            catch (Exception ex)
            {
                Log.FailedToQueryPackageRegistry(logger, dependency, version, ecosystem, ex);
            }

            return false;
        }

        async Task<bool> IsTrustedDependencyVersionAsync(
            RepositoryId repository,
            DependencyEcosystem ecosystem,
            string dependency,
            string version,
            CancellationToken cancellationToken)
        {
            try
            {
                if (await trustStore.IsTrustedAsync(ecosystem, dependency, version, cancellationToken))
                {
                    Log.ImplicitlyTrustedDependencyUpdated(
                        logger,
                        reference,
                        repository,
                        dependency,
                        version,
                        ecosystem);

                    return true;
                }

                Log.DependencyNotImplicitlyTrusted(
                    logger,
                    reference,
                    repository,
                    dependency);
            }
            catch (Exception ex)
            {
                Log.FailedToQueryTrustStore(logger, dependency, version, ecosystem, ex);
            }

            return false;
        }
    }

    private async Task<IReadOnlyList<(string Name, string? UpdateType)>> GetIgnoredDependenciesAsync(
        RepositoryId repository,
        string? reference,
        DependencyEcosystem ecosystem)
    {
        IReadOnlyList<(string Name, string? UpdateType)> dependencies = [];

        try
        {
            var configuration = await context.InstallationClient.Repository.Content.GetRawContentByRef(
                repository.Owner,
                repository.Name,
                ".github/dependabot.yml",
                reference);

            using var stream = new MemoryStream(configuration);
            using var reader = new StreamReader(stream);

            var config = YamlDeserializer.Deserialize<DependabotConfig>(reader);

            if (config?.Version is 2 && config.Updates is not null)
            {
                var comparison = StringComparison.OrdinalIgnoreCase;
                var ecosystemName = ecosystem.ToString();
                var normalized = ecosystemName.Replace("-", string.Empty, comparison);

                dependencies =
                [
                    .. config.Updates
                        .Where((p) => string.Equals(p.PackageEcosystem, normalized, StringComparison.OrdinalIgnoreCase))
                        .SelectMany((p) => p.Ignore)
                        .Select((p) => (p.DependencyName, p.UpdateTypes?.FirstOrDefault())),
                ];
            }
        }
        catch (NotFoundException)
        {
            // No dependabot configuration file
        }
        catch (Exception ex)
        {
            Log.FailedToParseDependabotConfiguration(logger, repository, ex);
        }

        return dependencies;
    }

    internal sealed class DependabotConfig
    {
        [YamlMember(Alias = "version")]
        public long Version { get; set; }

        [YamlMember(Alias = "updates")]
        public IList<Update> Updates { get; set; } = [];
    }

    internal sealed class Update
    {
        [YamlMember(Alias = "package-ecosystem")]
        public string? PackageEcosystem { get; set; }

        [YamlMember(Alias = "ignore")]
        public IList<Ignore> Ignore { get; set; } = [];
    }

    internal sealed class Ignore
    {
        [YamlMember(Alias = "dependency-name")]
        public string DependencyName { get; set; } = string.Empty;

        [YamlMember(Alias = "update-types")]
        public IList<string>? UpdateTypes { get; set; }
    }

    internal sealed class DependabotMetadata
    {
        [YamlMember(Alias = "updated-dependencies")]
        public IList<Dependency> Dependencies { get; set; } = [];
    }

    internal sealed class Dependency
    {
        [YamlMember(Alias = "dependency-name")]
        public string DependencyName { get; set; } = string.Empty;

        [YamlMember(Alias = "dependency-version")]
        public string? DependencyVersion { get; set; }

        [YamlMember(Alias = "dependency-type")]
        public string DependencyType { get; set; } = string.Empty;

        [YamlMember(Alias = "update-type")]
        public string UpdateType { get; set; } = string.Empty;

        [YamlMember(Alias = "dependency-group")]
        public string? DependencyGroup { get; set; }
    }

    [ExcludeFromCodeCoverage]
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 1,
            Level = LogLevel.Information,
            SkipEnabledCheck = true,
            Message = "Commit {Sha} for {Repository} updates the following dependencies: {Dependencies}.")]
        public static partial void CommitUpdatesDependencies(
            ILogger logger,
            string sha,
            RepositoryId repository,
            string[] dependencies);

        [LoggerMessage(
            EventId = 2,
            Level = LogLevel.Debug,
            Message = "Commit {Sha} for {Repository} updates dependency {Dependency} which is not trusted by its name.")]
        public static partial void UntrustedDependencyNameUpdated(
            ILogger logger,
            string sha,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 3,
            Level = LogLevel.Information,
            Message = "Commit {Sha} for {Repository} updates {Count} trusted dependencies.")]
        public static partial void TrustedDependenciesUpdated(
            ILogger logger,
            string sha,
            RepositoryId repository,
            int count);

        [LoggerMessage(
            EventId = 4,
            Level = LogLevel.Error,
            Message = "Failed to query owners for package {PackageId} version {PackageVersion} from the {Ecosystem} ecosystem.")]
        public static partial void FailedToQueryPackageRegistry(
            ILogger logger,
            string packageId,
            string packageVersion,
            DependencyEcosystem ecosystem,
            Exception exception);

        [LoggerMessage(
            EventId = 5,
            Level = LogLevel.Debug,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} which is not trusted by its owner.")]
        public static partial void UntrustedDependencyOwnerUpdated(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 6,
            Level = LogLevel.Information,
            Message = "Commit {Sha} for {Repository} updates dependency {Dependency} which is trusted by its name.")]
        public static partial void TrustedDependencyNameUpdated(
            ILogger logger,
            string sha,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 7,
            Level = LogLevel.Information,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} which is trusted through its owner.")]
        public static partial void TrustedDependencyOwnerUpdated(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 8,
            Level = LogLevel.Information,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} whose owner is trusted by its registry {Registry}.")]
        public static partial void TrustedDependencyOwnerViaRegistryUpdated(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency,
            DependencyEcosystem registry);

        [LoggerMessage(
            EventId = 9,
            Level = LogLevel.Warning,
            Message = "Failed to parse dependabot configuration for repository {Repository}.")]
        public static partial void FailedToParseDependabotConfiguration(
            ILogger logger,
            RepositoryId repository,
            Exception exception);

        [LoggerMessage(
            EventId = 10,
            Level = LogLevel.Information,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} which is ignored by the dependabot configuration.")]
        public static partial void UpdateToDependencyIsIgnoredByDependabot(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 11,
            Level = LogLevel.Information,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} version {Version} for the {Registry} registry which is implicitly trusted.")]
        public static partial void ImplicitlyTrustedDependencyUpdated(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency,
            string version,
            DependencyEcosystem registry);

        [LoggerMessage(
            EventId = 12,
            Level = LogLevel.Debug,
            Message = "Reference {Reference} for {Repository} updates dependency {Dependency} which is not implicitly trusted.")]
        public static partial void DependencyNotImplicitlyTrusted(
            ILogger logger,
            string? reference,
            RepositoryId repository,
            string dependency);

        [LoggerMessage(
            EventId = 13,
            Level = LogLevel.Error,
            Message = "Failed to query trust store for package {PackageId} version {PackageVersion} from the {Ecosystem} ecosystem.")]
        public static partial void FailedToQueryTrustStore(
            ILogger logger,
            string packageId,
            string packageVersion,
            DependencyEcosystem ecosystem,
            Exception exception);

        [LoggerMessage(
            EventId = 14,
            Level = LogLevel.Warning,
            Message = "Package {PackageId} version {PreviousVersion} from the {Ecosystem} ecosystem was attested, but version {UpdatedVersion} is not.")]
        public static partial void PackageIsNoLongerAttested(
            ILogger logger,
            string packageId,
            string previousVersion,
            string updatedVersion,
            DependencyEcosystem ecosystem);

        [LoggerMessage(
            EventId = 15,
            Level = LogLevel.Information,
            Message = "Dependency {Dependency} version {Version} from the {Ecosystem} ecosystem is in the deny list.")]
        public static partial void DependencyVersionIsDenied(
            ILogger logger,
            string dependency,
            string version,
            DependencyEcosystem ecosystem);

        [LoggerMessage(
            EventId = 16,
            Level = LogLevel.Error,
            Message = "Failed to query deny store for package {PackageId} version {PackageVersion} from the {Ecosystem} ecosystem.")]
        public static partial void FailedToQueryDenyStore(
            ILogger logger,
            string packageId,
            string packageVersion,
            DependencyEcosystem ecosystem,
            Exception exception);

        [LoggerMessage(
            EventId = 17,
            Level = LogLevel.Warning,
            Message = "Failed to evaluate regular expression {Pattern} for input {Input}.")]
        public static partial void FailedToEvaluateRegularExpression(
            ILogger logger,
            string pattern,
            string input,
            Exception exception);
    }
}
