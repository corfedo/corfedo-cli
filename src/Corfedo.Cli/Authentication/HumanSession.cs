using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Client.Models;
using Corfedo.Cli.Profiles;
using Corfedo.Cli.Composition;

namespace Corfedo.Cli.Authentication;

internal sealed class HumanSession(ICorfedoSessionStore store,
    Func<DpopKeyReference, CorfedoProofKey>? openProofKey = null, Action<DpopKeyReference>? deleteProofKey = null)
{
    /// <summary>The session store and proof keys named by <paramref name="key"/>'s kind.</summary>
    internal static HumanSession For(ProfileStore profiles, DpopKeyReference key)
        => new(CredentialStores.Sessions(profiles, key), reference => CredentialStores.OpenProofKey(profiles, reference),
            reference => CredentialStores.DeleteProofKey(profiles, reference));

    internal async Task SaveAsync(CorfedoCredentials credentials, CancellationToken ct)
    {
        await using var transaction = await store.AcquireAsync(credentials.Binding, ct).ConfigureAwait(false);
        if (await transaction.ReadAsync(ct).ConfigureAwait(false) is not null) throw new CliException("connection_mismatch", 3);
        await transaction.WriteAsync(Record(credentials, CorfedoSessionState.Ready), ct).ConfigureAwait(false);
    }

    internal async Task<CommandClient> OpenAsync(CliProfile profile, CorfedoClientOptions options, CancellationToken ct,
        Func<CorfedoClient, CancellationToken, Task<ConnectionInfo>>? inspect = null)
    {
        var binding = profile.Binding!;
        var credentials = await AcquireAsync(profile, options, ct).ConfigureAwait(false);
        var transferred = false;
        try
        {
            var client = new CorfedoClient(credentials, (current, token) => RenewAsync(binding, current, options, token), options);
            try
            {
                await (inspect is null ? client.Connection.GetAsync(ct) : inspect(client, ct)).ConfigureAwait(false);
                transferred = true;
                return new(client, credentials.ProofKey);
            }
            catch { client.Dispose(); throw; }
        }
        catch (CorfedoClientException error) when (error.Failure is CorfedoFailure.ConnectionMismatch or CorfedoFailure.AuthenticationRequired or CorfedoFailure.AccessDenied)
        {
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var transaction = await store.AcquireAsync(binding, settlement.Token).ConfigureAwait(false);
            var current = await transaction.ReadAsync(settlement.Token).ConfigureAwait(false);
            // A rejected snapshot must not quarantine a replacement saved by another process.
            if (current is { State: CorfedoSessionState.Ready } && current.Binding == binding
                && current.AccessToken == credentials.AccessToken)
                await QuarantineAsync(transaction, binding, settlement.Token).ConfigureAwait(false);
            throw;
        }
        finally { if (!transferred) credentials.ProofKey?.Dispose(); }
    }

    internal async Task<CorfedoCredentials> AcquireAsync(CliProfile profile, CorfedoClientOptions options, CancellationToken ct)
    {
        var binding = profile.Binding!;
        await using var transaction = await store.AcquireAsync(binding, ct).ConfigureAwait(false);
        CorfedoProofKey key;
        try { key = (openProofKey ?? Unavailable)(profile.DpopKey!); }
        catch (CliException error) when (error.Code == "reauthorization_required")
        {
            await QuarantineAsync(transaction, binding, ct).ConfigureAwait(false);
            throw;
        }
        try { return await AcquireAsync(binding, transaction, options, ct, key).ConfigureAwait(false); }
        catch { key.Dispose(); throw; }
    }

    /// <summary>
    /// Renews a running client's credentials. Under the session lock, a record that another process already replaced is returned as stored;
    /// otherwise the given access token is refreshed through <see cref="AcquireAsync(ConnectionBinding, ICorfedoSessionTransaction,
    /// CorfedoClientOptions, CancellationToken, CorfedoProofKey, Func{CorfedoCredentials, CancellationToken, Task{CorfedoCredentials}}?,
    /// Func{CorfedoCredentials, CancellationToken, Task{CorfedoCredentials}}?, string?)"/>, with its pending marker, verification and quarantine.
    /// </summary>
    internal async ValueTask<CorfedoCredentials> RenewAsync(ConnectionBinding binding, CorfedoCredentials current, CorfedoClientOptions options,
        CancellationToken ct, Func<CorfedoCredentials, CancellationToken, Task<CorfedoCredentials>>? refresh = null,
        Func<CorfedoCredentials, CancellationToken, Task<CorfedoCredentials>>? verify = null)
    {
        await using var transaction = await store.AcquireAsync(binding, ct).ConfigureAwait(false);
        return await AcquireAsync(binding, transaction, options, ct, current.ProofKey ?? throw new CliException("reauthorization_required", 3),
            refresh, verify, current.AccessToken).ConfigureAwait(false);
    }

    /// <summary>Returns the stored credentials while they stay valid beyond a request timeout, refreshing them first otherwise or when they
    /// are the <paramref name="replacing"/> access token a client needs replaced.</summary>
    internal static async Task<CorfedoCredentials> AcquireAsync(ConnectionBinding binding, ICorfedoSessionTransaction transaction,
        CorfedoClientOptions options, CancellationToken ct, CorfedoProofKey proofKey,
        Func<CorfedoCredentials, CancellationToken, Task<CorfedoCredentials>>? refresh = null,
        Func<CorfedoCredentials, CancellationToken, Task<CorfedoCredentials>>? verify = null, string? replacing = null)
    {
        var record = await transaction.ReadAsync(ct).ConfigureAwait(false) ?? throw new CliException("authentication_required", 3);
        if (record.Binding != binding) { await QuarantineAsync(transaction, binding, ct).ConfigureAwait(false); throw new CliException("connection_mismatch", 3); }
        if (record.State is CorfedoSessionState.RefreshPending or CorfedoSessionState.ReauthorizationRequired)
            throw new CliException("reauthorization_required", 3);
        if (record.State == CorfedoSessionState.Ready && record.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, options.RequestTimeout.TotalSeconds))
            && !string.IsNullOrEmpty(record.AccessToken) && record.AccessToken != replacing) return Credentials(record, proofKey);
        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (record.State == CorfedoSessionState.Ready)
        {
            if (string.IsNullOrEmpty(record.RefreshToken))
            { await QuarantineAsync(transaction, binding, ct).ConfigureAwait(false); throw new CliException("reauthorization_required", 3); }
            ct.ThrowIfCancellationRequested();
            await transaction.WriteAsync(new() { Binding = binding, State = CorfedoSessionState.RefreshPending }, ct).ConfigureAwait(false);
            var replacement = await (refresh is null
                ? CorfedoAuthentication.RefreshAsync(Credentials(record, proofKey), options, settlement.Token)
                : refresh(Credentials(record, proofKey), settlement.Token)).ConfigureAwait(false);
            if (replacement.Binding != binding) throw new CliException("connection_mismatch", 3);
            record = Record(replacement, CorfedoSessionState.VerificationPending);
            await transaction.WriteAsync(record, settlement.Token).ConfigureAwait(false);
        }
        if (record.State != CorfedoSessionState.VerificationPending || string.IsNullOrEmpty(record.AccessToken)
            || string.IsNullOrEmpty(record.RefreshToken) || record.ExpiresAt <= DateTimeOffset.UtcNow)
        { await QuarantineAsync(transaction, binding, settlement.Token).ConfigureAwait(false); throw new CliException("reauthorization_required", 3); }
        CorfedoCredentials verified;
        try
        {
            verified = await (verify is null ? CorfedoAuthentication.VerifyAsync(Credentials(record, proofKey), options, settlement.Token)
                : verify(Credentials(record, proofKey), settlement.Token)).ConfigureAwait(false);
            if (verified.Binding != binding) throw new CliException("connection_mismatch", 3);
        }
        catch (Exception error) when (error is CliException { Code: "connection_mismatch" }
            or CorfedoClientException { Failure: CorfedoFailure.ConnectionMismatch or CorfedoFailure.AuthenticationRequired or CorfedoFailure.AccessDenied })
        { await QuarantineAsync(transaction, binding, settlement.Token).ConfigureAwait(false); throw; }
        await transaction.WriteAsync(Record(verified, CorfedoSessionState.Ready), settlement.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return verified with { ProofKey = proofKey };
    }

    internal async Task<CorfedoSessionRecord?> StatusAsync(ConnectionBinding binding, CancellationToken ct)
    {
        await using var transaction = await store.AcquireAsync(binding, ct).ConfigureAwait(false);
        var record = await transaction.ReadAsync(ct).ConfigureAwait(false);
        if (record is not null && record.Binding != binding) throw new CliException("connection_mismatch", 3);
        return record;
    }

    internal async Task ForgetAsync(CliProfile profile, CancellationToken ct)
    {
        await using var transaction = await store.AcquireAsync(profile.Binding!, ct).ConfigureAwait(false);
        await transaction.DeleteAsync(ct).ConfigureAwait(false);
        (deleteProofKey ?? (reference => Unavailable(reference)))(profile.DpopKey!);
    }

    private static CorfedoProofKey Unavailable(DpopKeyReference _) => throw new CliException("credential_store_unavailable", 9);
    private static ValueTask QuarantineAsync(ICorfedoSessionTransaction transaction, ConnectionBinding binding, CancellationToken ct)
        => transaction.WriteAsync(new() { Binding = binding, State = CorfedoSessionState.ReauthorizationRequired }, ct);
    private static CorfedoCredentials Credentials(CorfedoSessionRecord record, CorfedoProofKey? proofKey) => new()
    { ProofKey = proofKey, Binding = record.Binding, AccessToken = record.AccessToken ?? "", RefreshToken = record.RefreshToken, ExpiresAt = record.ExpiresAt };
    private static CorfedoSessionRecord Record(CorfedoCredentials credentials, CorfedoSessionState state) => new()
    { Binding = credentials.Binding, State = state, AccessToken = credentials.AccessToken, RefreshToken = credentials.RefreshToken, ExpiresAt = credentials.ExpiresAt };
}
