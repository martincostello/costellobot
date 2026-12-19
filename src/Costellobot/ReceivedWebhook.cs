// Copyright (c) Martin Costello, 2022. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Text.Json;

namespace MartinCostello.Costellobot;

/// <summary>
/// Represents a webhook that was received which is retained so that it can be replayed to clients that connect later.
/// </summary>
/// <param name="Headers">The HTTP headers of the webhook that are of interest to clients.</param>
/// <param name="Body">The UTF-8 encoded JSON body of the webhook.</param>
/// <remarks>
/// Only what is needed to replay the webhook is retained, in its most compact form, rather than the
/// <see cref="GitHubEvent"/> itself, as that would otherwise keep the body as a UTF-16 string and
/// the deserialized payload alive for as long as the webhook is part of the history.
/// </remarks>
public sealed record ReceivedWebhook(IDictionary<string, string> Headers, ReadOnlyMemory<byte> Body)
{
    /// <summary>
    /// Creates a new <see cref="ReceivedWebhook"/> from the specified <see cref="GitHubEvent"/>.
    /// </summary>
    /// <param name="message">The event to create the webhook from.</param>
    /// <returns>
    /// The <see cref="ReceivedWebhook"/> for the specified event.
    /// </returns>
    public static ReceivedWebhook Create(GitHubEvent message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(message.RawHeaders, Encoding.UTF8.GetBytes(message.Body));
    }

    /// <summary>
    /// Parses the body of the webhook as JSON.
    /// </summary>
    /// <returns>
    /// A <see cref="JsonElement"/> representing the payload of the webhook.
    /// </returns>
    public JsonElement ParsePayload() => JsonElement.Parse(Body.Span);
}
