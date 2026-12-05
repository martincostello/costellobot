// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

namespace MartinCostello.Costellobot;

public static class DependencyHelpersTests
{
    [Theory]
    [InlineData(DependencyEcosystem.GitHubActions, "martincostello/github-automation/actions/get-github-token", "4.3.3", "GitHub Actions", "https://github.com/martincostello/github-automation/tree/HEAD/actions/get-github-token", "fa-brands fa-square-github text-dark")]
    [InlineData(DependencyEcosystem.Maven, "io.opentelemetry.javaagent:opentelemetry-javaagent", "2.34.0", "Maven", "https://central.sonatype.com/artifact/io.opentelemetry.javaagent/opentelemetry-javaagent/2.34.0", "fa-brands fa-java text-java")]
    [InlineData(DependencyEcosystem.Maven, "io.opentelemetry.javaagent:opentelemetry-javaagent", "", "Maven", "https://central.sonatype.com/artifact/io.opentelemetry.javaagent/opentelemetry-javaagent", "fa-brands fa-java text-java")]
    [InlineData(DependencyEcosystem.Maven, "^io\\.opentelemetry\\..*$", "", "Maven", "https://central.sonatype.com/search", "fa-brands fa-java text-java")]
    public static void GetPackageMetadata_Returns_Expected_Values(
        DependencyEcosystem ecosystem,
        string id,
        string version,
        string expectedName,
        string expectedUrl,
        string expectedCssClasses)
    {
        // Act
        var (actualName, actualUrl, actualCssClasses) = DependencyHelpers.GetPackageMetadata(ecosystem, id, version);

        // Assert
        Assert.Equal(expectedName, actualName);
        Assert.Equal(expectedUrl, actualUrl);
        Assert.Equal(expectedCssClasses, actualCssClasses);
    }

    [Theory]
    [InlineData(DependencyEcosystem.Docker, "mcr.microsoft.com", "Docker", "https://mcr.microsoft.com/", "fa-brands fa-microsoft text-primary")]
    [InlineData(DependencyEcosystem.Docker, "library", "Docker", "https://hub.docker.com/u/library", "fa-brands fa-docker text-primary")]
    [InlineData(DependencyEcosystem.GitHubActions, "martincostello", "GitHub Actions", "https://github.com/martincostello", "fa-brands fa-square-github text-dark")]
    [InlineData(DependencyEcosystem.GitHubRelease, "martincostello", "GitHub", "https://github.com/martincostello", "fa-brands fa-square-github text-dark")]
    [InlineData(DependencyEcosystem.GitSubmodule, "https://github.com/martincostello", "Git Submodule", "https://github.com/martincostello", "fa-brands fa-square-github text-dark")]
    [InlineData(DependencyEcosystem.GoModules, "github.com/onsi", "Go Modules", "https://github.com/onsi", "fa-brands fa-golang text-info")]
    [InlineData(DependencyEcosystem.GoModules, "github.com/google/go-cmp", "Go Modules", "https://github.com/google/go-cmp", "fa-brands fa-golang text-info")]
    [InlineData(DependencyEcosystem.GoModules, "golang.org/x", "Go Modules", "", "fa-brands fa-golang text-info")]
    [InlineData(DependencyEcosystem.GoModules, "gitlab.com/gitlab-org", "Go Modules", "", "fa-brands fa-golang text-info")]
    [InlineData(DependencyEcosystem.GoModules, "", "Go Modules", "", "fa-brands fa-golang text-info")]
    [InlineData(DependencyEcosystem.Html, "bootstrap/5.3.3", "cdnjs", "https://cdnjs.com/libraries/bootstrap", "fa-brands fa-html5 text-danger")]
    [InlineData(DependencyEcosystem.Maven, "io.opentelemetry", "Maven", "https://central.sonatype.com/namespace/io.opentelemetry", "fa-brands fa-java text-java")]
    [InlineData(DependencyEcosystem.Npm, "types", "npm", "https://www.npmjs.com/~types", "fa-brands fa-npm text-danger")]
    [InlineData(DependencyEcosystem.NuGet, "Microsoft", "NuGet", "https://www.nuget.org/profiles/Microsoft", "fa-solid fa-cube text-dotnet")]
    [InlineData(DependencyEcosystem.PyPI, "pypa", "PyPI", "https://pypi.org/user/pypa/", "fa-brands fa-python text-primary")]
    [InlineData(DependencyEcosystem.Ruby, "rails", "Ruby", "https://rubygems.org/profiles/rails", "fa-solid fa-gem text-danger")]
    [InlineData(DependencyEcosystem.Unknown, "foo", "Unknown", "", "fa-solid fa-cube")]
    public static void GetPublisherMetadata_Returns_Expected_Values(
        DependencyEcosystem ecosystem,
        string id,
        string expectedName,
        string expectedUrl,
        string expectedCssClasses)
    {
        // Act
        var (actualName, actualUrl, actualCssClasses) = DependencyHelpers.GetPublisherMetadata(ecosystem, id);

        // Assert
        Assert.Equal(expectedName, actualName);
        Assert.Equal(expectedUrl, actualUrl);
        Assert.Equal(expectedCssClasses, actualCssClasses);
    }
}
