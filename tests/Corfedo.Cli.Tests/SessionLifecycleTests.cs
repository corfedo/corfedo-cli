using Corfedo.Client.Authentication;
using Corfedo.Client;
using Corfedo.Cli.Authentication;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class SessionLifecycleTests
{
    [Fact]
    public async Task Unknown_refresh_outcome_is_not_replayed()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        var transaction = new Transaction(new() { Binding = TestData.Binding, State = CorfedoSessionState.RefreshPending });
        var error = await Assert.ThrowsAsync<CliException>(() => HumanSession.AcquireAsync(TestData.Binding, transaction, new(), default, key,
            (_, _) => throw new Exception("Refresh must not be replayed.")));
        Assert.Equal("reauthorization_required", error.Code);
        Assert.Equal(CorfedoSessionState.RefreshPending, transaction.Record!.State);
    }

    [Fact]
    public async Task Rotation_is_journalled_and_settled_even_after_caller_cancellation()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        var transaction = new Transaction(Ready());
        using var caller = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HumanSession.AcquireAsync(TestData.Binding, transaction, new(), caller.Token, key,
            (credentials, settlement) =>
            {
                calls++;
                Assert.Equal(CorfedoSessionState.RefreshPending, transaction.Record!.State);
                Assert.Null(transaction.Record.RefreshToken);
                Assert.Equal("old-refresh", credentials.RefreshToken);
                Assert.Same(key, credentials.ProofKey);
                caller.Cancel(); Assert.False(settlement.IsCancellationRequested);
                return Task.FromResult(Replacement());
            },
            (credentials, _) =>
            {
                Assert.Equal(CorfedoSessionState.VerificationPending, transaction.Record!.State);
                Assert.Equal("new-refresh", transaction.Record.RefreshToken);
                Assert.Same(key, credentials.ProofKey);
                return Task.FromResult(credentials);
            }));
        Assert.Equal(1, calls);
        Assert.Equal(CorfedoSessionState.Ready, transaction.Record!.State);
        Assert.Equal("new-refresh", transaction.Record.RefreshToken);
    }

    [Fact]
    public async Task Transient_verification_failure_retains_replacement_and_recovers_without_refresh()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        var transaction = new Transaction(Ready());
        await Assert.ThrowsAsync<CliException>(() => HumanSession.AcquireAsync(TestData.Binding, transaction, new(), default, key,
            (_, _) => Task.FromResult(Replacement()), (_, _) => throw new CliException("service_unavailable", 6)));
        Assert.Equal(CorfedoSessionState.VerificationPending, transaction.Record!.State);
        var verified = await HumanSession.AcquireAsync(TestData.Binding, transaction, new(), default, key,
            (_, _) => throw new Exception("Consumed refresh must not be replayed."), (credentials, _) => Task.FromResult(credentials));
        Assert.Equal("new-access", verified.AccessToken);
        Assert.Same(key, verified.ProofKey);
        Assert.Equal(CorfedoSessionState.Ready, transaction.Record.State);
    }

    [Theory]
    [InlineData(CorfedoFailure.ConnectionMismatch)] [InlineData(CorfedoFailure.AuthenticationRequired)] [InlineData(CorfedoFailure.AccessDenied)]
    public async Task Eager_connection_inspection_quarantines_a_rejected_ready_session(CorfedoFailure failure)
    {
        var store = new Store(Ready() with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        var session = new HumanSession(store, _ => CorfedoProofKey.CreateInMemory());
        var inspections = 0;
        var error = await Assert.ThrowsAsync<CorfedoClientException>(() => session.OpenAsync(TestData.HumanProfile, new(), default,
            (_, _) => { inspections++; throw TestData.ClientFailure(failure, "getConnection"); }));
        Assert.Equal(failure, error.Failure); Assert.Equal(1, inspections);
        Assert.Equal(CorfedoSessionState.ReauthorizationRequired, store.Transaction.Record!.State);
        Assert.Null(store.Transaction.Record.AccessToken); Assert.Null(store.Transaction.Record.RefreshToken);
    }

    [Fact]
    public async Task Missing_proof_key_quarantines_before_refresh_or_inspection()
    {
        var store = new Store(Ready());
        var session = new HumanSession(store, _ => throw new CliException("reauthorization_required", 3));
        var error = await Assert.ThrowsAsync<CliException>(() => session.OpenAsync(TestData.HumanProfile, new(), default,
            (_, _) => throw new Exception("Inspection must not run without a proof key.")));
        Assert.Equal("reauthorization_required", error.Code);
        Assert.Equal(CorfedoSessionState.ReauthorizationRequired, store.Transaction.Record!.State);
        Assert.Null(store.Transaction.Record.AccessToken); Assert.Null(store.Transaction.Record.RefreshToken);
    }

    [Fact]
    public async Task A_store_error_fails_without_quarantining_or_falling_back_to_bearer()
    {
        var store = new Store(Ready());
        var session = new HumanSession(store, _ => throw new CliException("proof_key_unavailable", 9));
        Assert.Equal("proof_key_unavailable", (await Assert.ThrowsAsync<CliException>(() => session.OpenAsync(TestData.HumanProfile, new(), default,
            (_, _) => throw new Exception("Inspection must not run without a proof key.")))).Code);
        Assert.Equal(CorfedoSessionState.Ready, store.Transaction.Record!.State);
        Assert.Equal("old-refresh", store.Transaction.Record.RefreshToken);
    }

    [Fact]
    public async Task Concurrent_renewals_of_one_access_token_refresh_once()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        var store = new LockingStore(Ready() with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(20) });
        var session = new HumanSession(store);
        var current = new CorfedoCredentials { Binding = TestData.Binding, AccessToken = "old-access", RefreshToken = "old-refresh",
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(20), ProofKey = key };
        var refreshes = 0;
        async Task<CorfedoCredentials> Refresh(CorfedoCredentials credentials, CancellationToken _)
        {
            Interlocked.Increment(ref refreshes);
            await Task.Delay(50);
            return Replacement();
        }
        var renewed = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => session.RenewAsync(TestData.Binding, current, new(), default, Refresh,
            (credentials, _) => Task.FromResult(credentials)).AsTask()));
        Assert.Equal(1, refreshes);
        Assert.All(renewed, credentials => { Assert.Equal("new-access", credentials.AccessToken); Assert.Same(key, credentials.ProofKey); });
        Assert.Equal(CorfedoSessionState.Ready, store.Record!.State);
    }

    [Fact]
    public async Task A_quarantined_or_rejected_renewal_requires_sign_in_without_another_refresh()
    {
        using var key = CorfedoProofKey.CreateInMemory();
        var current = new CorfedoCredentials { Binding = TestData.Binding, AccessToken = "old-access", ExpiresAt = DateTimeOffset.UtcNow, ProofKey = key };
        var quarantined = new LockingStore(new() { Binding = TestData.Binding, State = CorfedoSessionState.ReauthorizationRequired });
        Assert.Equal("reauthorization_required", (await Assert.ThrowsAsync<CliException>(() => new HumanSession(quarantined).RenewAsync(TestData.Binding,
            current, new(), default, (_, _) => throw new Exception("A quarantined session must not refresh.")).AsTask())).Code);

        var rejected = new LockingStore(Ready());
        await Assert.ThrowsAsync<CorfedoClientException>(() => new HumanSession(rejected).RenewAsync(TestData.Binding, current, new(), default,
            (_, _) => Task.FromResult(Replacement()),
            (_, _) => throw TestData.ClientFailure(CorfedoFailure.AuthenticationRequired, "getConnection")).AsTask());
        Assert.Equal(CorfedoSessionState.ReauthorizationRequired, rejected.Record!.State);
        Assert.Null(rejected.Record.RefreshToken);
    }

    // Serializes transactions as the Keychain store's connection lock does.
    private sealed class LockingStore(CorfedoSessionRecord initial) : ICorfedoSessionStore
    {
        private readonly SemaphoreSlim gate = new(1);
        internal CorfedoSessionRecord? Record = initial;
        public async ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            return new Held(this);
        }

        private sealed class Held(LockingStore store) : ICorfedoSessionTransaction
        {
            public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(store.Record);
            public ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default) { store.Record = record; return ValueTask.CompletedTask; }
            public ValueTask DeleteAsync(CancellationToken cancellationToken = default) { store.Record = null; return ValueTask.CompletedTask; }
            public ValueTask DisposeAsync() { store.gate.Release(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Store(CorfedoSessionRecord initial) : ICorfedoSessionStore
    {
        internal Transaction Transaction = new(initial);
        public ValueTask<ICorfedoSessionTransaction> AcquireAsync(ConnectionBinding binding, CancellationToken ct = default) => ValueTask.FromResult<ICorfedoSessionTransaction>(Transaction);
    }

    private static CorfedoSessionRecord Ready() => new()
    { Binding = TestData.Binding, State = CorfedoSessionState.Ready, AccessToken = "old-access", RefreshToken = "old-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
    private static CorfedoCredentials Replacement() => new()
    { Binding = TestData.Binding, AccessToken = "new-access", RefreshToken = "new-refresh", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
    private sealed class Transaction(CorfedoSessionRecord initial) : ICorfedoSessionTransaction
    {
        internal CorfedoSessionRecord? Record = initial;
        public ValueTask<CorfedoSessionRecord?> ReadAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Record);
        public ValueTask WriteAsync(CorfedoSessionRecord record, CancellationToken cancellationToken = default) { Record = record; return ValueTask.CompletedTask; }
        public ValueTask DeleteAsync(CancellationToken cancellationToken = default) { Record = null; return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
