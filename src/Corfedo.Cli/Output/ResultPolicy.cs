using Corfedo.Client;
using Corfedo.Client.Models;

namespace Corfedo.Cli.Output;

internal sealed record ResultPolicy(string Outcome, int ExitCode, string? Continuation = null, bool Pageable = false)
{
    internal void WritePagination(System.Text.Json.Utf8JsonWriter json)
    {
        json.WriteStartObject();
        json.WriteString("continuation", Continuation);
        json.WriteBoolean("exhausted", Continuation is null && Outcome == "complete");
        json.WriteBoolean("stoppedByClientLimit", false);
        json.WriteEndObject();
    }

    internal static ResultPolicy Search(CodeSearchPage page) => SearchStatus(page.Status,
        page.ScopeReduced || page.OutputTruncated || page.Coverage.Partial != 0 || page.Coverage.Unavailable != 0,
        page.Continuation) with { Pageable = true };
    internal static ResultPolicy Symbols(CodeSymbolLookupPage page) => SearchStatus(page.Status, page.ScopeReduced || page.OutputTruncated);
    internal static ResultPolicy Completions(CodeCompletions page) => SearchStatus(page.Status, page.ScopeReduced || page.OutputTruncated);
    internal static ResultPolicy File(CodeFileResult page) => ReadStatus(page.Status, page.Truncated);
    internal static ResultPolicy Chunks(CodeChunkResult page) => ReadStatus(page.Status, page.Truncated || page.Execution?.PartialReasons.Count > 0);
    internal static ResultPolicy Tree(CodeTreePage page) => ReadStatus(page.Status) with { Continuation = page.Continuation, Pageable = true };
    internal static ResultPolicy FileSymbols(CodeSymbolPage page) => ReadStatus(page.Status) with { Continuation = page.Continuation, Pageable = true };

    // A dependency list is complete when its repository is scanned and usable but partial when the scan is; pending, failed, disabled
    // and not indexed coverage leaves nothing current to list. A finding is current only while its repository's security is scanned.
    internal static ResultPolicy Dependencies(Open<DependencyCoverageState> state, string? continuation = null) => state.Known switch
    {
        DependencyCoverageState.Scanned => new("complete", 0, continuation, true),
        DependencyCoverageState.Partial => new("partial", 7, continuation, true),
        null => Unknown() with { Continuation = continuation, Pageable = true },
        _ => new("unavailable", 6, continuation, true)
    };
    internal static ResultPolicy SecurityCoverage(Open<RepositorySecurityState> state) => state.Known switch
    {
        RepositorySecurityState.Scanned => new("complete", 0),
        null => Unknown(),
        _ => new("unavailable", 6)
    };
    internal static ResultPolicy Cursor(string? next) => new("complete", 0, next, true);

    // A status this version does not know still comes with the result, which is shown; it is not known to be complete, so it is partial.
    private static ResultPolicy Unknown() => new("partial", 7);

    private static ResultPolicy SearchStatus(Open<CodeSearchStatus> status, bool degraded, string? continuation = null) => status.Known switch
    {
        CodeSearchStatus.Complete => new(degraded ? "partial" : "complete", degraded ? 7 : 0, continuation),
        CodeSearchStatus.Partial => new("partial", 7, continuation),
        CodeSearchStatus.Unavailable => new("unavailable", 6, continuation),
        _ => Unknown() with { Continuation = continuation }
    };

    private static ResultPolicy ReadStatus(Open<CodeReadStatus> status, bool degraded = false) => status.Known switch
    {
        CodeReadStatus.Found => new(degraded ? "partial" : "complete", degraded ? 7 : 0),
        CodeReadStatus.NotFound => new("not_found", 5),
        // The requested revision or the build a continuation started on is no longer served; the result names the current revision.
        CodeReadStatus.Stale => new("stale", 5),
        CodeReadStatus.Unavailable => new("unavailable", 6),
        _ => Unknown()
    };

    internal static (string Code, int Exit) Failure(CorfedoClientException error) => (error.Failure, error.ServerCode) switch
    {
        (_, "repository_not_found") => ("repository_not_found", 5),
        (_, "ambiguous_repository") => ("ambiguous_repository", 2),
        (CorfedoFailure.AccessDenied, "missing_scope") => ("missing_scope", 4),
        (CorfedoFailure.Conflict, "conversation_busy" or "client_message_conflict" or "other_source" or "profile_unavailable")
            => (error.ServerCode, 2),
        (_, "conflict") or (CorfedoFailure.Conflict, _) => ("conflict", 2),
        (CorfedoFailure.SpendingLimitReached, _) => ("spending_limit_reached", 6),
        (CorfedoFailure.StreamFailed, "permission_denied") => ("permission_denied", 4),
        (CorfedoFailure.StreamFailed, _) => ("stream_failed", 6),
        _ => Failure(error.Failure)
    };

    private static (string Code, int Exit) Failure(CorfedoFailure failure) => failure switch
    {
        CorfedoFailure.AuthenticationRequired => ("authentication_required", 3),
        CorfedoFailure.ReauthorizationRequired => ("reauthorization_required", 3),
        CorfedoFailure.ConnectionMismatch => ("connection_mismatch", 3),
        CorfedoFailure.AccessDenied => ("permission_denied", 4),
        CorfedoFailure.InvalidRequest or CorfedoFailure.RequestTooLarge => ("invalid_request", 2),
        CorfedoFailure.ReferenceUnavailable => ("reference_unavailable", 5),
        CorfedoFailure.ContinuationInvalid or CorfedoFailure.ContinuationExpired => ("continuation_invalid", 5),
        CorfedoFailure.RateLimited or CorfedoFailure.ServiceUnavailable or CorfedoFailure.DeadlineExceeded or CorfedoFailure.TransportFailure => ("service_unavailable", 6),
        CorfedoFailure.CredentialStoreUnavailable or CorfedoFailure.CredentialPersistenceUncertain => ("credential_store_unavailable", 9),
        CorfedoFailure.RevocationUnconfirmed => ("remote_revocation_unconfirmed", 10),
        CorfedoFailure.PaginationLimitReached => ("client_limit", 7),
        _ => ("contract_incompatible", 8)
    };
}
