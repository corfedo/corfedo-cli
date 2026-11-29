using Corfedo.Client.Authentication;
namespace Corfedo.Cli.Authentication;

internal enum CorfedoSessionState { Ready, RefreshPending, VerificationPending, ReauthorizationRequired }

/// <summary>A protected credential record. Store implementations must never log its contents.</summary>
internal sealed record CorfedoSessionRecord
{
    public required ConnectionBinding Binding { get; init; }
    public required CorfedoSessionState State { get; init; }
    public string? AccessToken { get; init; }
    public string? RefreshToken { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public override string ToString() => $"Corfedo session: {State}; credentials redacted";
}

/// <summary>Explicit protected storage. Acquiring a transaction must exclude other processes for the same connection.</summary>
internal interface ICorfedoSessionStore
{
    ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken cancellationToken = default);
}

/// <summary>Reads current state under the lock. Writes must atomically replace the whole record and acknowledge durable storage.</summary>
internal interface ICorfedoSessionTransaction : IAsyncDisposable
{
    ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default);
    ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default);
    ValueTask DeleteAsync(CancellationToken cancellationToken = default);
}
