using Corfedo.Client;
using Corfedo.Client.Ai;
using Corfedo.Client.Models;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Ai;

/// <summary>The AI operations the commands use, over the SDK's <see cref="AiOperations"/>.</summary>
internal interface IAiClient
{
    /// <summary>Streams the message's run, passing each event as received, and returns the run's state when the stream ends.</summary>
    Task<AiRunResult> StreamAsync(SendAiMessage message, Func<AiRunEvent, CancellationToken, Task> received, CancellationToken ct);
    Task<AiRunResult> SendAsync(SendAiMessage message, CancellationToken ct);
    Task<AiRunCancellation> CancelAsync(Guid runId, CancellationToken ct);
    Task<AiConversationPage> ListConversationsAsync(int limit, string? cursor, CancellationToken ct);
    Task<AiConversation> GetConversationAsync(Guid conversationId, int limit, int? beforeOrdinal, CancellationToken ct);
    Task DeleteConversationAsync(Guid conversationId, CancellationToken ct);
}

/// <summary>Opens the AI operations of a profile's verified connection.</summary>
internal delegate Task<AiSession> AiOpener(CliProfile profile, CorfedoClientOptions options, CancellationToken ct);

internal sealed class AiSession(IAiClient client, IAsyncDisposable? owner = null) : IAsyncDisposable
{
    internal IAiClient Client { get; } = client;
    public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static async Task<AiSession> OpenAsync(CliProfile profile, ProfileStore profiles, CorfedoClientOptions options, CancellationToken ct)
    {
        var held = await ClientFactory.OpenAsync(profile, profiles, options, ct).ConfigureAwait(false);
        return new(new SdkAiClient(held.Client.Ai), held);
    }
}

internal sealed class SdkAiClient(AiOperations ai) : IAiClient
{
    public async Task<AiRunResult> StreamAsync(SendAiMessage message, Func<AiRunEvent, CancellationToken, Task> received, CancellationToken ct)
    {
        var stream = ai.Stream(message);
        await foreach (var item in stream.WithCancellation(ct).ConfigureAwait(false)) await received(item, ct).ConfigureAwait(false);
        return new()
        {
            RunId = stream.RunId ?? throw new CliException("contract_incompatible", 8),
            ConversationId = stream.ConversationId ?? throw new CliException("contract_incompatible", 8),
            MessageId = stream.MessageId, Status = stream.Status ?? AiRunStatus.Running, Outcome = stream.Outcome,
            FailureCategory = stream.FailureCategory, Answer = stream.Answer, Citations = stream.Citations, Usage = stream.Usage,
            RequiredCalls = stream.RequiredCalls, Sequence = stream.Sequence ?? 0
        };
    }

    public Task<AiRunResult> SendAsync(SendAiMessage message, CancellationToken ct) => ai.SendAsync(message, ct);
    public Task<AiRunCancellation> CancelAsync(Guid runId, CancellationToken ct) => ai.CancelAsync(runId, ct);
    public Task<AiConversationPage> ListConversationsAsync(int limit, string? cursor, CancellationToken ct) => ai.ListConversationsAsync(limit, cursor, ct);
    public Task<AiConversation> GetConversationAsync(Guid conversationId, int limit, int? beforeOrdinal, CancellationToken ct) =>
        ai.GetConversationAsync(conversationId, limit, beforeOrdinal, ct);
    public Task DeleteConversationAsync(Guid conversationId, CancellationToken ct) => ai.DeleteConversationAsync(conversationId, ct);
}
