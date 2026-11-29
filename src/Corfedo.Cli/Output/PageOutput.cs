using Corfedo.Client;

namespace Corfedo.Cli.Output;

internal static class PageOutput
{
    internal static async Task<int> WriteAsync<T>(string command, IAsyncEnumerable<T> pages, Func<T, byte[]> serialize,
        Func<T, ResultPolicy> classify, string? initialContinuation, CliOutput output, bool allowPartial, CancellationToken ct,
        CancellationToken? userCancellation = null, CancellationToken? deadlineCancellation = null)
    {
        const int summaryReserve = 2048;
        var delivered = 0;
        var continuation = initialContinuation;
        var outcome = "complete";
        var exit = 0;
        var stopped = false;
        var exhausted = false;
        string? reason = null;
        string? errorCode = null;
        CorfedoClientException? sdkError = null;
        try
        {
            await foreach (var page in pages.WithCancellation(ct).ConfigureAwait(false))
            {
                var policy = classify(page);
                var result = await output.WriteAsync(command, json => json.WriteRawValue(serialize(page)), ct,
                    outcome: policy.Outcome, pagination: policy.WritePagination, recordType: "page",
                    reserveBytes: summaryReserve + Math.Max(EncodedLength(continuation), EncodedLength(policy.Continuation)), stopBeforeLimit: true).ConfigureAwait(false);
                if (result == -1) { stopped = true; outcome = "partial"; exit = 7; reason = "outputLimit"; break; }
                delivered++;
                continuation = policy.Continuation;
                if (policy.ExitCode != 0)
                {
                    // A complete later page cannot erase degraded earlier coverage.
                    if (exit == 0 || policy.ExitCode != 7) { outcome = policy.Outcome; exit = policy.ExitCode; }
                }
                exhausted = continuation is null && policy.Outcome == "complete" && exit == 0;
            }
        }
        catch (CorfedoClientException error)
        {
            if (error.Failure == CorfedoFailure.PaginationLimitReached)
            { stopped = true; outcome = "partial"; exit = 7; reason = "pageLimit"; }
            else { var failure = ResultPolicy.Failure(error); outcome = "error"; exit = failure.Exit; errorCode = failure.Code; sdkError = error; }
            exhausted = false;
        }
        catch (OperationCanceledException)
        {
            var timedOut = deadlineCancellation?.IsCancellationRequested == true && userCancellation?.IsCancellationRequested != true;
            outcome = "error"; exit = timedOut ? 6 : 130;
            errorCode = timedOut ? "deadline_exceeded" : "cancelled"; exhausted = false;
        }
        catch (CliException error)
        { outcome = "error"; exit = error.ExitCode; errorCode = error.Code; exhausted = false; }
        if (output.SinkIncomplete) return exit;
        return await output.WriteAsync(command, json =>
        {
            json.WriteStartObject(); json.WriteNumber("pagesDelivered", delivered); json.WriteString("stopReason", reason);
            json.WriteEndObject();
        }, CancellationToken.None, errorCode, allowPartial && exit == 7 ? 0 : exit, outcome, json =>
        {
            json.WriteStartObject(); json.WriteString("continuation", continuation);
            json.WriteBoolean("exhausted", exhausted); json.WriteBoolean("stoppedByClientLimit", stopped); json.WriteEndObject();
        }, sdkError, recordType: "summary").ConfigureAwait(false);
    }

    private static int EncodedLength(string? value) => value is null ? 0 : System.Text.Json.JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length;
}
