// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Text.Json;
using Microsoft.Extensions.Primitives;
using Octokit.Webhooks;
using static MartinCostello.Costellobot.Builders.GitHubFixtures;

namespace MartinCostello.Costellobot;

public static class GitHubEventTests
{
    [Fact]
    public static void ReceivedWebhook_Can_Be_Created_From_Event()
    {
        // Arrange
        string body =
            """
            {
              "zen": "Responsive is better than fast. ✨",
              "hook_id": 109948940
            }
            """;

        var headers = CreateHeaders();
        var rawHeaders = new Dictionary<string, string>() { ["X-GitHub-Event"] = "ping" };

        var message = new GitHubEvent(headers, CreatePingEvent(), rawHeaders, body);

        // Act
        var actual = ReceivedWebhook.Create(message);

        // Assert
        actual.Headers.ShouldBeSameAs(rawHeaders);
        Encoding.UTF8.GetString(actual.Body.Span).ShouldBe(body);

        // Act
        var payload = actual.ParsePayload();

        // Assert
        payload.ValueKind.ShouldBe(JsonValueKind.Object);
        payload.GetProperty("zen").GetString().ShouldBe("Responsive is better than fast. ✨");
        payload.GetProperty("hook_id").GetInt32().ShouldBe(109948940);

        message.Body.ShouldBe(body);
        message.Headers.ShouldBeSameAs(headers);
        message.RawHeaders.ShouldBeSameAs(rawHeaders);
        message.ToString().ShouldBe("ping");
    }

    [Fact]
    public static void ReceivedWebhook_Create_Throws_If_Message_Is_Null()
    {
        // Act and Assert
        Should.Throw<ArgumentNullException>(() => ReceivedWebhook.Create(null!)).ParamName.ShouldBe("message");
    }

    [Fact]
    public static void GitHubWebhookQueue_Retains_History_Without_Any_Consumers()
    {
        // Arrange
        var target = new GitHubWebhookQueue();

        var webhooks = Enumerable.Range(0, 25)
            .Select((p) => new ReceivedWebhook(new Dictionary<string, string>(), Encoding.UTF8.GetBytes($$"""{"id":{{p}}}""")))
            .ToArray();

        // Act
        foreach (var webhook in webhooks)
        {
            target.Enqueue(webhook).ShouldBeTrue();
        }

        // Assert
        var history = target.History();

        history.Count.ShouldBe(20);
        history.ShouldBe(webhooks.Skip(5));
        history.Select((p) => p.ParsePayload().GetProperty("id").GetInt32()).ShouldBe(Enumerable.Range(5, 20));
    }

    [Fact]
    public static async Task GitHubWebhookQueue_Does_Not_Queue_Webhooks_For_Consumers()
    {
        // Arrange
        var target = new GitHubWebhookQueue();
        var webhook = new ReceivedWebhook(new Dictionary<string, string>(), "{}"u8.ToArray());

        // Act
        target.Enqueue(webhook).ShouldBeTrue();

        // Assert
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var actual = await target.DequeueAsync(cts.Token);

        actual.ShouldBeNull();
        target.History().ShouldBe([webhook]);
    }

    private static WebhookHeaders CreateHeaders()
    {
        var headers = new Dictionary<string, StringValues>()
        {
            ["X-GitHub-Delivery"] = Guid.NewGuid().ToString(),
            ["X-GitHub-Event"] = "ping",
        };

        return WebhookHeaders.Parse(headers);
    }
}
