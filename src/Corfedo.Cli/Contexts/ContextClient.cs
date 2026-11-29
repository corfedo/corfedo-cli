using System.Text.Json.Serialization;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Client.Operations;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Contexts;

/// <summary>The saved-context operations the commands use, over the SDK's <see cref="ContextOperations"/>.</summary>
internal interface IContextClient
{
    Task<SavedContextList> ListAsync(CancellationToken ct);
    Task<SavedContextDetail> GetAsync(Guid contextId, CancellationToken ct);
    Task<SavedContext> CreateAsync(CreateSavedContext request, CancellationToken ct);
    Task<SavedContext> ChangeAsync(Guid contextId, ChangeSavedContext request, CancellationToken ct);
    Task DeleteAsync(Guid contextId, ulong revision, CancellationToken ct);
}

/// <summary>Opens the saved-context operations of a profile's verified connection.</summary>
internal delegate Task<ContextSession> ContextOpener(CliProfile profile, CorfedoClientOptions options, CancellationToken ct);

internal sealed class ContextSession(IContextClient client, IAsyncDisposable? owner = null) : IAsyncDisposable
{
    internal IContextClient Client { get; } = client;
    public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static async Task<ContextSession> OpenAsync(CliProfile profile, ProfileStore profiles, CorfedoClientOptions options, CancellationToken ct)
    {
        var held = await ClientFactory.OpenAsync(profile, profiles, options, ct).ConfigureAwait(false);
        return new(new SdkContextClient(held.Client.Contexts), held);
    }
}

internal sealed class SdkContextClient(ContextOperations contexts) : IContextClient
{
    public Task<SavedContextList> ListAsync(CancellationToken ct) => contexts.ListAsync(ct);
    public Task<SavedContextDetail> GetAsync(Guid contextId, CancellationToken ct) => contexts.GetAsync(contextId, ct);
    public Task<SavedContext> CreateAsync(CreateSavedContext request, CancellationToken ct) => contexts.CreateAsync(request, ct);
    public Task<SavedContext> ChangeAsync(Guid contextId, ChangeSavedContext request, CancellationToken ct) => contexts.ChangeAsync(contextId, request, ct);
    public Task DeleteAsync(Guid contextId, ulong revision, CancellationToken ct) => contexts.DeleteAsync(contextId, revision, ct);
}

// Writes the SDK's saved-context models in the public API's wire spelling.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SavedContext))]
[JsonSerializable(typeof(SavedContextList))]
[JsonSerializable(typeof(SavedContextDetail))]
internal partial class ContextJson : JsonSerializerContext;
