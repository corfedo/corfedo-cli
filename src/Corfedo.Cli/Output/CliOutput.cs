using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Models;

namespace Corfedo.Cli.Output;

internal sealed class CliOutput(Stream output, int maximumBytes = 8 * 1024 * 1024, TextWriter? errorOutput = null)
{
    internal bool Text { get; set; }
    internal bool SinkIncomplete { get; private set; }
    internal bool DeliveryStarted { get; private set; }
    internal long BytesDelivered { get; private set; }
    internal void SetMaximumBytes(int value) => maximumBytes = value;

    /// <summary>Writes provisional terminal text at once. It is not a result, so it neither starts delivery nor counts toward the output
    /// budget.</summary>
    internal async Task WriteProgressAsync(string text, CancellationToken ct)
    {
        if (SinkIncomplete) throw new CliException("output_delivery_failed", 9);
        ct.ThrowIfCancellationRequested();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await output.WriteAsync(bytes, delivery.Token).AsTask().WaitAsync(delivery.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            SinkIncomplete = true;
            throw new CliException("output_delivery_failed", 9);
        }
    }
    internal async Task<int> WriteAsync(string command, Action<Utf8JsonWriter>? data,
        CancellationToken ct, string? errorCode = null, int exitCode = 0, string? outcome = null,
        Action<Utf8JsonWriter>? pagination = null, CorfedoClientException? sdkError = null,
        string? recordType = null, int reserveBytes = 0, bool stopBeforeLimit = false, Action<TextWriter>? text = null, IReadOnlyList<string>? warnings = null)
    {
        if (SinkIncomplete) throw new CliException("output_delivery_failed", 9);
        ct.ThrowIfCancellationRequested();
        if (Text && errorCode is not null && errorOutput is not null)
        {
            await errorOutput.WriteLineAsync(TextPresentation.Error(errorCode)).ConfigureAwait(false);
            if (sdkError?.Candidates is { Count: > 0 } names)
                await errorOutput.WriteLineAsync("Candidates: " + TextPresentation.Safe(string.Join(", ", names))).ConfigureAwait(false);
            if (sdkError?.Scope is { } scope) await errorOutput.WriteLineAsync("Missing scope: " + TextPresentation.Safe(scope)).ConfigureAwait(false);
            if (sdkError?.SpendingLimit is { } limit)
                await errorOutput.WriteLineAsync($"The {(limit.Scope == ApiSpendingLimitScope.Tenant ? "workspace" : "personal")} limit resets at {limit.ResetsAt:u}.").ConfigureAwait(false);
            return exitCode;
        }
        using var buffer = new MemoryStream();
        if (Text)
        {
            using var writer = new StreamWriter(buffer, new System.Text.UTF8Encoding(false), leaveOpen: true);
            if (errorCode is not null) writer.WriteLine(TextPresentation.Error(errorCode));
            else (text ?? throw new InvalidOperationException("Missing command text presentation."))(writer);
            if (warnings is not null) foreach (var warning in warnings) writer.WriteLine("Warning: " + warning.Replace('_', ' '));
            writer.Flush();
        }
        else using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("schemaVersion", "1");
            json.WriteString("command", command);
            if (recordType is not null) json.WriteString("recordType", recordType);
            json.WriteString("outcome", outcome ?? (errorCode is null ? "complete" : "error"));
            json.WritePropertyName("data");
            if (data is null) json.WriteNullValue(); else data(json);
            json.WritePropertyName("pagination");
            if (pagination is null) json.WriteNullValue(); else pagination(json);
            json.WritePropertyName("error");
            if (errorCode is null) json.WriteNullValue();
            else
            {
                json.WriteStartObject();
                json.WriteString("code", errorCode);
                if (sdkError is not null)
                {
                    json.WriteString("serverCode", sdkError.ServerCode);
                    if (sdkError.CorrelationId is { } correlation) json.WriteString("correlationId", correlation);
                    if (sdkError.RetryAfter is { } retry) json.WriteNumber("retryAfterSeconds", retry.TotalSeconds);
                    json.WriteString("operation", sdkError.OperationId);
                    if (sdkError.Candidates is { } candidates)
                    {
                        json.WriteStartArray("candidates");
                        foreach (var candidate in candidates) json.WriteStringValue(candidate);
                        json.WriteEndArray();
                    }
                    if (sdkError.Scope is { } scope) json.WriteString("scope", scope);
                    if (sdkError.SpendingLimit is { } limit)
                    {
                        json.WriteStartObject("spendingLimit");
                        json.WriteString("scope", limit.Scope == ApiSpendingLimitScope.Tenant ? "tenant" : "actor");
                        json.WriteString("resetsAt", limit.ResetsAt);
                        json.WriteEndObject();
                    }
                }
                json.WriteEndObject();
            }
            json.WriteStartArray("warnings");
            if (warnings is not null) foreach (var warning in warnings) json.WriteStringValue(warning);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        if (!Text) buffer.WriteByte((byte)'\n');
        if (BytesDelivered + buffer.Length + reserveBytes > maximumBytes)
        {
            if (stopBeforeLimit) return -1;
            // Nothing is delivered until the whole result fits the output budget.
            DeliveryStarted = true;
            var failureOutput = new CliOutput(output, errorOutput: errorOutput) { Text = Text };
            var failure = await failureOutput.WriteAsync(command, null, ct, "output_limit_exceeded", 2, recordType: recordType).ConfigureAwait(false);
            BytesDelivered += failureOutput.BytesDelivered;
            return failure;
        }
        ct.ThrowIfCancellationRequested();
        buffer.Position = 0;
        DeliveryStarted = true;
        // A started record settles independently of invocation cancellation, with a bounded deadline.
        using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await output.WriteAsync(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)), delivery.Token).AsTask().WaitAsync(delivery.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            SinkIncomplete = true;
            throw new CliException("output_delivery_failed", 9);
        }
        BytesDelivered += buffer.Length;
        return exitCode;
    }
}
