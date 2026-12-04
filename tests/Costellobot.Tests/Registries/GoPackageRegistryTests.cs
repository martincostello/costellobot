// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using JustEat.HttpClientInterception;
using MartinCostello.Costellobot.Infrastructure;

namespace MartinCostello.Costellobot.Registries;

public class GoPackageRegistryTests
{
    [Theory]
    [InlineData("github.com/google/go-cmp", "0.7.0", new[] { "github.com/google" })]
    [InlineData("github.com/BurntSushi/toml", "1.5.0", new[] { "github.com/BurntSushi" })]
    [InlineData("go4.org", "0.0.0-20261028031214-ed6929a230fe", new[] { "github.com/go4org" })]
    [InlineData("go.opentelemetry.io/otel", "1.37.0", new[] { "github.com/open-telemetry" })]
    [InlineData("go.opentelemetry.io/otel/sdk/metric", "1.37.0", new[] { "github.com/open-telemetry" })]
    [InlineData("go.yaml.in/yaml/v3", "3.0.4", new[] { "github.com/yaml" })]
    [InlineData("github.com/some-owner/no-origin", "1.0.0", new[] { "github.com/some-owner" })]
    [InlineData("golang.org/x/sys", "0.35.0", new string[0])]
    [InlineData("example.com/owner-only", "1.0.0", new string[0])]
    [InlineData("example.com/insecure", "1.0.0", new string[0])]
    [InlineData("example.com/lookalike", "1.0.0", new string[0])]
    [InlineData("example.com/no-origin", "1.0.0", new string[0])]
    [InlineData("example.com/mismatch", "1.0.0", new string[0])]
    [InlineData("github.com/some-owner/removed", "1.0.0", new string[0])]
    [InlineData("github.com/some-owner/not-found", "1.0.0", new string[0])]
    public async Task Can_Get_Package_Owners(string id, string version, string[] expected)
    {
        // Arrange
        var repository = new RepositoryId("some-org", "some-repo");

        var options = await new HttpClientInterceptorOptions()
            .ThrowsOnMissingRegistration()
            .RegisterBundleFromResourceStreamAsync("go-packages", cancellationToken: TestContext.Current.CancellationToken);

        using var client = options.CreateHttpClient();
        client.BaseAddress = new Uri("https://proxy.golang.org");

        using var cache = new ApplicationCache();

        var target = new GoPackageRegistry(client, cache);

        // Act
        var actual = await target.GetPackageOwnersAsync(
            repository,
            id,
            version,
            TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldNotBeNull();
        actual.ShouldBe(expected);
    }

    [Theory]
    [InlineData("foo", "1.0.0")]
    [InlineData("", "1.0.0")]
    [InlineData("go4", "1.0.0")]
    [InlineData("github.com//foo", "1.0.0")]
    [InlineData("github.com/../foo", "1.0.0")]
    [InlineData("github.com/./foo", "1.0.0")]
    [InlineData("github.com/foo/", "1.0.0")]
    [InlineData("github.com/foo?bar=baz", "1.0.0")]
    [InlineData("github.com/foo#bar", "1.0.0")]
    [InlineData("github.com/foo\\bar", "1.0.0")]
    [InlineData("github.com/foo bar", "1.0.0")]
    [InlineData("github.com/google/go-cmp", "")]
    [InlineData("github.com/google/go-cmp", "../1.0.0")]
    [InlineData("github.com/google/go-cmp", "1.0.0/../2.0.0")]
    [InlineData("github.com/google/go-cmp", "1.0.0?foo=bar")]
    public async Task Does_Not_Query_Registry_For_Invalid_Values(string id, string version)
    {
        // Arrange
        var repository = new RepositoryId("some-org", "some-repo");

        var options = new HttpClientInterceptorOptions().ThrowsOnMissingRegistration();

        using var client = options.CreateHttpClient();
        client.BaseAddress = new Uri("https://proxy.golang.org");

        using var cache = new ApplicationCache();

        var target = new GoPackageRegistry(client, cache);

        // Act
        var actual = await target.GetPackageOwnersAsync(
            repository,
            id,
            version,
            TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldNotBeNull();
        actual.ShouldBeEmpty();
    }
}
