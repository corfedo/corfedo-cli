using System.Globalization;
using System.Text.Json;
using Corfedo.Client.Models;

namespace Corfedo.Cli.Ai;

/// <summary>How a run's outcome is reported: the result outcome, the exit code and the error code of a run without an answer.</summary>
internal sealed record RunPolicy(string Outcome, int Exit, string? Error);

internal static class AiPresentation
{
    // Completed is 0; a limited answer, a limit reached before answering, or an outcome this version does not know is 7 as other partial
    // results are; a failed run is 11.
    internal static RunPolicy Policy(Open<AiRunOutcome> outcome) => outcome.Known switch
    {
        AiRunOutcome.Completed => new("complete", 0, null),
        AiRunOutcome.CompletedBudgetLimited or AiRunOutcome.CompletedTruncated or AiRunOutcome.CompletedDeadlineLimited
            or AiRunOutcome.LimitReached or AiRunOutcome.CostCapReached => new("partial", 7, null),
        AiRunOutcome.Cancelled => new("cancelled", 130, "cancelled"),
        null => new("partial", 7, null),
        _ => new("failed", 11, "run_failed")
    };

    internal static string? Note(Open<AiRunOutcome> outcome, string? failureCategory) => outcome.Known switch
    {
        AiRunOutcome.CompletedBudgetLimited => "The answer is limited by the run's budget.",
        AiRunOutcome.CompletedTruncated => "The answer was cut short.",
        AiRunOutcome.CompletedDeadlineLimited => "The answer is limited by the run's time limit.",
        AiRunOutcome.LimitReached => "The run reached a limit before it answered.",
        AiRunOutcome.CostCapReached => "The run reached its cost limit before it answered.",
        AiRunOutcome.Completed or AiRunOutcome.Cancelled => null,
        _ => $"Outcome: {Output.TextPresentation.Safe(outcome.Label)}" + (failureCategory is null ? "" : $" ({Output.TextPresentation.Safe(failureCategory)})")
    };

    /// <summary>The ask result: the run, its outcome, the answer as sent and as rendered, the rendered citations and the usage.</summary>
    internal static void WriteResult(Utf8JsonWriter json, AiRunResult result, RenderedAnswer rendered)
    {
        json.WriteStartObject();
        json.WriteString("runId", result.RunId);
        json.WriteString("conversationId", result.ConversationId);
        if (result.MessageId is { } message) json.WriteString("messageId", message);
        json.WriteString("status", result.Status.Label);
        json.WriteString("outcome", result.Outcome?.Label);
        json.WriteString("failureCategory", result.FailureCategory);
        json.WritePropertyName("answer");
        if (result.Answer is { } answer) answer.WriteTo(json); else json.WriteNullValue();
        json.WriteString("text", rendered.Text);
        AnswerRendering.WriteCitations(json, rendered.Citations);
        json.WritePropertyName("usage");
        if (result.Usage is { } usage) JsonSerializer.Serialize(json, usage, AiJson.Default.AiUsage); else json.WriteNullValue();
        json.WriteString("sequence", result.Sequence.ToString(CultureInfo.InvariantCulture));
        json.WriteEndObject();
    }
}
