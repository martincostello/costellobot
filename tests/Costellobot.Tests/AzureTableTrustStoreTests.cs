// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Linq.Expressions;
using Azure;
using Azure.Data.Tables;
using MartinCostello.Costellobot.Models;
using NSubstitute;
using TrustEntity = MartinCostello.Costellobot.AzureTableTrustStore.TrustEntity;

namespace MartinCostello.Costellobot;

public class AzureTableTrustStoreTests
{
    [Theory]
    [InlineData(DependencyEcosystem.Docker, "devcontainers/dotnet", "latest", "DOCKER", "DEVCONTAINERS~DOTNET@LATEST")]
    [InlineData(DependencyEcosystem.GitHubActions, "martincostello/rebaser", "2.0.1", "GITHUBACTIONS", "MARTINCOSTELLO~REBASER@2.0.1")]
    [InlineData(DependencyEcosystem.NuGet, "Humanizer.Core", "2.14.2", "NUGET", "HUMANIZER.CORE@2.14.2")]
    public async Task DenyAsync_Denies_Entity(
        DependencyEcosystem ecosystem,
        string id,
        string version,
        string expectedPartitionKey,
        string expectedRowKey)
    {
        // Arrange
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("DenyStore")
              .Returns(table);

        var target = new AzureTableTrustStore(client);

        // Act
        await target.DenyAsync(
            ecosystem,
            id,
            version,
            TestContext.Current.CancellationToken);

        // Assert
        await table.Received().UpsertEntityAsync(
            Arg.Is<TrustEntity>((p) =>
                p != null &&
                p.PartitionKey == expectedPartitionKey &&
                p.RowKey == expectedRowKey &&
                p.DependencyEcosystem == ecosystem.ToString() &&
                p.DependencyId == id &&
                p.DependencyVersion == version),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DistrustAllAsync_Distrusts_All_Entities()
    {
        // Arrange
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        var page = Substitute.For<Page<TrustEntity>>();
        page.Values.Returns([new(), new()]);

        var pages = Substitute.For<AsyncPageable<TrustEntity>>();
        pages.AsPages().Returns(Pages([page]));

        table.QueryAsync<TrustEntity>(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
             .ReturnsForAnyArgs(pages);

        var target = new AzureTableTrustStore(client);

        // Act and Assert
        await Should.NotThrowAsync(() => target.DistrustAllAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(DependencyEcosystem.Docker, "devcontainers/dotnet", "latest", "DOCKER", "DEVCONTAINERS~DOTNET@LATEST")]
    [InlineData(DependencyEcosystem.GitHubActions, "martincostello/rebaser", "2.0.1", "GITHUBACTIONS", "MARTINCOSTELLO~REBASER@2.0.1")]
    [InlineData(DependencyEcosystem.GoModules, "github.com/google/go-cmp", "v0.7.0", "GOMODULES", "GITHUB.COM~GOOGLE~GO-CMP@V0.7.0")]
    [InlineData(DependencyEcosystem.Maven, "io.opentelemetry:opentelemetry-bom", "1.52.0", "MAVEN", "IO.OPENTELEMETRY:OPENTELEMETRY-BOM@1.52.0")]
    [InlineData(DependencyEcosystem.Npm, "@octokit/request", "9.2.2", "NPM", "@OCTOKIT~REQUEST@9.2.2")]
    [InlineData(DependencyEcosystem.NuGet, "Polly.Core", "8.5.2", "NUGET", "POLLY.CORE@8.5.2")]
    [InlineData(DependencyEcosystem.PyPI, "boto3", "1.42.51", "PYPI", "BOTO3@1.42.51")]
    [InlineData(DependencyEcosystem.Ruby, "rack", "3.1.16", "RUBY", "RACK@3.1.16")]
    public async Task DistrustAsync_Distrusts_Entity(
        DependencyEcosystem ecosystem,
        string id,
        string version,
        string expectedPartitionKey,
        string expectedRowKey)
    {
        // Arrange
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        var target = new AzureTableTrustStore(client);

        // Act
        await target.DistrustAsync(
            ecosystem,
            id,
            version,
            TestContext.Current.CancellationToken);

        // Assert
        await table.Received().DeleteEntityAsync(
            expectedPartitionKey,
            expectedRowKey,
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task GetDeniedAsync_Returns_Correct_Values()
    {
        // Arrange
        var ecosystem = DependencyEcosystem.NuGet;
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("DenyStore")
              .Returns(table);

        TrustEntity[] entities =
        [
            new()
            {
                DependencyEcosystem = "NuGet",
                DependencyId = "Humanizer.Core",
                DependencyVersion = "2.14.2",
                Timestamp = new(2025, 02, 23, 12, 34, 55, TimeSpan.Zero),
            },
        ];

        var page = Substitute.For<Page<TrustEntity>>();
        page.Values.Returns(entities);

        var pages = Substitute.For<AsyncPageable<TrustEntity>>();
        pages.AsPages().Returns(Pages([page]));

        table.QueryAsync<TrustEntity>(Arg.Any<Expression<Func<TrustEntity, bool>>>(), Arg.Any<int>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
             .ReturnsForAnyArgs(pages);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.GetDeniedAsync(ecosystem, TestContext.Current.CancellationToken);

        // Assert
        AssertQueriedByPartitionKey(table, "NUGET");

        actual.ShouldNotBeNull();
        actual.ShouldNotBeEmpty();
        actual.ShouldContain(new DeniedDependency("Humanizer.Core", "2.14.2") { DeniedAt = new(2025, 02, 23, 12, 34, 55, TimeSpan.Zero) });
    }

    [Fact]
    public async Task GetTrustAsync_Returns_Correct_Values()
    {
        // Arrange
        var ecosystem = DependencyEcosystem.NuGet;
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        TrustEntity[] entities =
        [
            new()
            {
                DependencyEcosystem = "NuGet",
                DependencyId = "Polly",
                DependencyVersion = "8.5.2",
                Timestamp = new(2025, 02, 23, 12, 34, 55, TimeSpan.Zero),
            },
            new()
            {
                DependencyEcosystem = "NuGet",
                DependencyId = "Polly.Core",
                DependencyVersion = "8.5.2",
                Timestamp = new(2025, 02, 23, 12, 34, 56, TimeSpan.Zero),
            },
        ];

        var page = Substitute.For<Page<TrustEntity>>();
        page.Values.Returns(entities);

        var pages = Substitute.For<AsyncPageable<TrustEntity>>();
        pages.AsPages().Returns(Pages([page]));

        table.QueryAsync<TrustEntity>(Arg.Any<Expression<Func<TrustEntity, bool>>>(), Arg.Any<int>(), Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
             .ReturnsForAnyArgs(pages);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.GetTrustAsync(ecosystem, TestContext.Current.CancellationToken);

        // Assert
        AssertQueriedByPartitionKey(table, "NUGET");

        actual.ShouldNotBeNull();
        actual.ShouldNotBeEmpty();
        actual.ShouldContain(new TrustedDependency("Polly", "8.5.2") { TrustedAt = new(2025, 02, 23, 12, 34, 55, TimeSpan.Zero) });
        actual.ShouldContain(new TrustedDependency("Polly.Core", "8.5.2") { TrustedAt = new(2025, 02, 23, 12, 34, 56, TimeSpan.Zero) });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task IsDeniedAsync_Returns_Correct_Value(bool hasValue, bool expected)
    {
        // Arrange
        var ecosystem = DependencyEcosystem.NuGet;
        var id = "Humanizer.Core";
        var version = "2.14.2";

        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("DenyStore")
              .Returns(table);

        var response = Substitute.For<NullableResponse<TrustEntity>>();
        response.HasValue.Returns(hasValue);

        table.GetEntityIfExistsAsync<TrustEntity>(
            "NUGET",
            "HUMANIZER.CORE@2.14.2",
            cancellationToken: TestContext.Current.CancellationToken).Returns(response);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.IsDeniedAsync(ecosystem, id, version, TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldBe(expected);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task IsTrustedAsync_Returns_Correct_Value(bool hasValue, bool expected)
    {
        // Arrange
        var ecosystem = DependencyEcosystem.NuGet;
        var id = "Polly.Core";
        var version = "8.5.2";

        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        var response = Substitute.For<NullableResponse<TrustEntity>>();
        response.HasValue.Returns(hasValue);

        table.GetEntityIfExistsAsync<TrustEntity>(
            "NUGET",
            "POLLY.CORE@8.5.2",
            cancellationToken: TestContext.Current.CancellationToken).Returns(response);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.IsTrustedAsync(ecosystem, id, version, TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldBe(expected);
    }

    [Theory]
    [InlineData("io.opentelemetry:opentelemetry-bom", "1.52.0", "io.opentelemetry:opentelemetry-bom", "1.52.0", true)]
    [InlineData("org.webjars.npm:jQuery", "3.7.1", "org.webjars.npm:jQuery", "3.7.1", true)]
    [InlineData("org.webjars.npm:jQuery", "3.7.1", "org.webjars.npm:jquery", "3.7.1", false)]
    [InlineData("org.webjars.npm:jquery", "3.7.1", "org.webjars.npm:jQuery", "3.7.1", false)]
    [InlineData("com.github.Microsoft:Foo", "1.0.0", "com.github.microsoft:Foo", "1.0.0", false)]
    [InlineData("com.example:library", "1.0.0-RC1", "com.example:library", "1.0.0-rc1", false)]
    public async Task IsTrustedAsync_Is_Case_Sensitive_For_Maven(
        string storedId,
        string storedVersion,
        string id,
        string version,
        bool expected)
    {
        // Arrange
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        var entity = new TrustEntity()
        {
            DependencyEcosystem = nameof(DependencyEcosystem.Maven),
            DependencyId = storedId,
            DependencyVersion = storedVersion,
        };

        var response = Substitute.For<NullableResponse<TrustEntity>>();
        response.HasValue.Returns(true);
        response.Value.Returns(entity);

        // The keys are case-insensitive, so the differently-cased coordinates resolve to the same entity
        table.GetEntityIfExistsAsync<TrustEntity>(
            "MAVEN",
            $"{id.ToUpperInvariant()}@{version.ToUpperInvariant()}",
            cancellationToken: TestContext.Current.CancellationToken).Returns(response);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.IsTrustedAsync(DependencyEcosystem.Maven, id, version, TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task IsDeniedAsync_Is_Case_Insensitive_For_Maven()
    {
        // Arrange
        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("DenyStore")
              .Returns(table);

        var entity = new TrustEntity()
        {
            DependencyEcosystem = nameof(DependencyEcosystem.Maven),
            DependencyId = "org.webjars.npm:jQuery",
            DependencyVersion = "3.7.1",
        };

        var response = Substitute.For<NullableResponse<TrustEntity>>();
        response.HasValue.Returns(true);
        response.Value.Returns(entity);

        table.GetEntityIfExistsAsync<TrustEntity>(
            "MAVEN",
            "ORG.WEBJARS.NPM:JQUERY@3.7.1",
            cancellationToken: TestContext.Current.CancellationToken).Returns(response);

        var target = new AzureTableTrustStore(client);

        // Act
        var actual = await target.IsDeniedAsync(DependencyEcosystem.Maven, "org.webjars.npm:jquery", "3.7.1", TestContext.Current.CancellationToken);

        // Assert
        actual.ShouldBeTrue();
    }

    [Fact]
    public async Task TrustAsync_Does_Not_Throw()
    {
        // Arrange
        var ecosystem = DependencyEcosystem.NuGet;
        var id = "Polly.Core";
        var version = "8.5.2";

        var table = Substitute.For<TableClient>();
        var client = Substitute.For<TableServiceClient>();

        client.GetTableClient("TrustStore")
              .Returns(table);

        var target = new AzureTableTrustStore(client);

        // Act and Assert
        await Should.NotThrowAsync(() => target.TrustAsync(ecosystem, id, version, TestContext.Current.CancellationToken));
    }

    private static void AssertQueriedByPartitionKey(TableClient table, string expected)
    {
        table.Received(1).QueryAsync(
            Arg.Is<Expression<Func<TrustEntity, bool>>>((p) => TableClient.CreateQueryFilter(p) == $"PartitionKey eq '{expected}'"),
            Arg.Any<int?>(),
            Arg.Any<IEnumerable<string>>(),
            Arg.Any<CancellationToken>());
    }

    private static async IAsyncEnumerable<Page<TrustEntity>> Pages(IEnumerable<Page<TrustEntity>> pages)
    {
        foreach (var page in pages)
        {
            yield return page;
        }

        await Task.CompletedTask;
    }
}
