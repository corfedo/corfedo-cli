using System.Net;
using System.Text;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Cli.Ai;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class AskCommandTests : IDisposable
{
    private const string Answer = "Shards are chosen in [the selector](cite:c1:10-20) and [cite:c2]. See [docs](cite:c9) and [cite:c3].";
    private const string Rendered = "Shards are chosen in the selector (corfedo/corfedo-search/src/select.rs:10-20) and corfedo/corfedo-search/src/shard/. "
        + "See docs and corfedo/corfedo-search.";
    private static readonly Guid Run = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Conversation = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private readonly string directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-ask-" + Guid.NewGuid().ToString("N"));
    private readonly ProfileStore profiles;
    private readonly FakeAi ai = new();

    public AskCommandTests()
    {
        profiles = new(directory);
        profiles.MutateAsync((config, _) =>
        {
            config.Profiles.Add(new() { Name = "ci", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey, KeyFile = "/consumer-key" });
            config.DefaultProfile = "ci";
            return Task.CompletedTask;
        }, default).GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public void Citations_render_as_locations_and_unknown_keys_keep_their_label()
    {
        var rendered = AnswerRendering.Render(JsonSerializer.SerializeToElement(Answer), Citations());
        Assert.Equal(Rendered, rendered.Text);
        Assert.Equal([("c1", 10, 20), ("c2", null, null), ("c3", null, null)],
            rendered.Citations.Select(x => (x.Key, x.Start, x.End)).Select(x => (x.Key, (int?)x.Start, (int?)x.End)));
        Assert.Equal("[cite:c4] x", AnswerRendering.Render(JsonSerializer.SerializeToElement("[cite:c4] [x](cite:c1:9-3)"), Citations()).Text);
        Assert.Null(AnswerRendering.Render(null, null).Text);
    }

    [Fact]
    public void Finding_and_advisory_citations_render_by_their_identifiers()
    {
        var repository = new AiCitedRepository { Id = 7, Name = "github.com/corfedo/corfedo-search" };
        Assert.Equal("corfedo/corfedo-search finding F-1", AnswerRendering.Location(new() { Kind = AiCitationKind.Finding, Repository = repository, Finding = "F-1" }, null, null));
        Assert.Equal("advisory GHSA-1234", AnswerRendering.Location(new() { Kind = AiCitationKind.Advisory, Advisory = "GHSA-1234" }, null, null));
    }

    [Fact]
    public async Task Streamed_answer_to_a_pipe_is_only_the_rendered_answer_and_continue_uses_the_conversation()
    {
        ai.Events = [Started(), new AiTextDeltaEvent { Sequence = 1, Step = 0, Text = "Looking" }, Tool(), Completed(AiRunOutcome.Completed)];
        var (exit, stdout, stderr) = await RunAsync(["ask", "Where are shards chosen?", "--repo", "corfedo-search", "--repo", "corfedo/web-*"]);
        Assert.Equal(0, exit);
        Assert.Equal(Rendered + "\n", stdout);
        Assert.Equal("", stderr);
        var sent = Assert.Single(ai.Sent);
        Assert.Null(sent.ConversationId);
        Assert.Equal(AiSourceMode.Only, sent.Sources!.Mode);
        Assert.Equal("corfedo-search", Assert.IsType<RepositoryNameSelector>(sent.Sources.Repositories![0]).Name);
        Assert.Equal("corfedo/web-*", Assert.IsType<RepositoryGlobSelector>(sent.Sources.Repositories[1]).Pattern);
        Assert.Null(sent.ClientTools);
        Assert.Equal(Conversation, (await profiles.ResolveAsync("ci", default)).LastConversationId);

        Assert.Equal(0, (await RunAsync(["ask", "And why?", "--continue"])).Exit);
        Assert.Equal(Conversation, ai.Sent[1].ConversationId);
        Assert.NotEqual(ai.Sent[0].ClientMessageId, ai.Sent[1].ClientMessageId);
        Assert.Equal(2, (await RunAsync(["ask", "x", "--continue", "--conversation", Conversation.ToString()])).Exit);
    }

    [Fact]
    public async Task On_a_terminal_progress_is_replaced_by_the_answer_and_tool_activity_goes_to_stderr()
    {
        ai.Events = [Started(), new AiTextDeltaEvent { Sequence = 1, Step = 0, Text = "Looking\u001b[31m" }, Tool(),
            new AiToolCompletedEvent { Sequence = 3, CallId = Run, Subagent = false, ResultCount = 3 },
            new AiTextDiscardedEvent { Sequence = 4, Step = 0 }, new AiTextDeltaEvent { Sequence = 5, Step = 0, Text = "Again" }, Completed(AiRunOutcome.Completed)];
        var (exit, stdout, stderr) = await RunAsync(["ask", "Where?"], new CliTerminal(true, true));
        Assert.Equal(0, exit);
        Assert.StartsWith("Looking\\u001b[31m", stdout);
        Assert.Contains("\r\u001b[3A\u001b[JAgain\r\u001b[J" + Rendered + "\n", stdout);
        Assert.Contains("Tool: search_code\n", stderr);
        Assert.Contains("Tool: search_code returned 3 results\n", stderr);
    }

    [Fact]
    public async Task Json_lines_carry_each_event_and_end_with_the_rendered_result()
    {
        ai.Events = [Started(), new AiTextDeltaEvent { Sequence = 1, Step = 0, Text = "Looking" }, Completed(AiRunOutcome.Completed)];
        var (exit, stdout, _) = await RunAsync(["ask", "Where?", "--json"]);
        Assert.Equal(0, exit);
        var records = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => JsonDocument.Parse(x).RootElement).ToArray();
        Assert.Equal(["event", "event", "event", "result"], records.Select(x => x.GetProperty("recordType").GetString()));
        Assert.Equal(["run.started", "text.delta", "run.completed"], records[..3].Select(x => x.GetProperty("data").GetProperty("type").GetString()));
        Assert.Equal("1", records[1].GetProperty("data").GetProperty("sequence").GetString());
        var result = records[3].GetProperty("data");
        Assert.Equal("completed", result.GetProperty("outcome").GetString());
        Assert.Equal(Answer, result.GetProperty("answer").GetString());
        Assert.Equal(Rendered, result.GetProperty("text").GetString());
        var citation = result.GetProperty("citations")[0];
        Assert.Equal("corfedo/corfedo-search/src/select.rs:10-20", citation.GetProperty("location").GetString());
        Assert.Equal("github.com/corfedo/corfedo-search", citation.GetProperty("repository").GetString());
        Assert.Equal(TestData.Revision, citation.GetProperty("revision").GetString());
        Assert.Equal(10, citation.GetProperty("lines").GetProperty("start").GetInt32());
        Assert.Equal("0.0123", result.GetProperty("usage").GetProperty("cost").GetProperty("amount").GetRawText());
        Assert.Equal(2, (await RunAsync(["ask", "Where?", "--json", "--format", "json"])).Exit);
    }

    [Fact]
    public async Task Without_streaming_a_wait_that_ends_early_sends_the_same_message_again()
    {
        var waits = 0;
        ai.Send = message => ++waits == 1 ? Result(AiRunStatus.Running, null) : Result(AiRunStatus.Ended, AiRunOutcome.Completed);
        var (exit, stdout, _) = await RunAsync(["ask", "Where?", "--no-stream", "--format", "json"]);
        Assert.Equal(0, exit);
        Assert.Equal(2, ai.Sent.Count);
        Assert.Equal(ai.Sent[0], ai.Sent[1]);
        using var envelope = JsonDocument.Parse(stdout);
        Assert.Equal("complete", envelope.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(Rendered, envelope.RootElement.GetProperty("data").GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(AiRunOutcome.CompletedBudgetLimited, 7, "partial")] [InlineData(AiRunOutcome.CostCapReached, 7, "partial")]
    [InlineData(AiRunOutcome.Failed, 11, "failed")] [InlineData(AiRunOutcome.ContextExhausted, 11, "failed")]
    [InlineData(AiRunOutcome.Cancelled, 130, "cancelled")]
    public async Task Outcomes_distinguish_completed_limited_and_failed_runs(AiRunOutcome outcome, int code, string reported)
    {
        var answered = outcome == AiRunOutcome.CompletedBudgetLimited;
        ai.Events = [Started(), Completed(outcome, answered)];
        var (exit, stdout, stderr) = await RunAsync(["ask", "Where?"]);
        Assert.Equal(code, exit);
        Assert.Equal(answered ? Rendered + "\n" : "", stdout);
        if (code != 130) Assert.NotEqual("", stderr);
        var json = await RunAsync(["ask", "Where?", "--format", "json"]);
        using var envelope = JsonDocument.Parse(json.Stdout);
        Assert.Equal(reported, envelope.RootElement.GetProperty("outcome").GetString());
        if (code == 7) Assert.Equal(0, (await RunAsync(["ask", "Where?", "--allow-partial"])).Exit);
    }

    [Fact]
    public async Task Request_failures_report_candidates_scopes_conflicts_and_limits()
    {
        ai.Failure = TestData.ClientFailure(CorfedoFailure.InvalidRequest, "sendAiMessage", HttpStatusCode.BadRequest, "ambiguous_repository",
            ["github.com/corfedo/web", "gitlab.example/corfedo/web"]);
        var ambiguous = await RunAsync(["ask", "Where?", "--repo", "web"]);
        Assert.Equal(2, ambiguous.Exit);
        Assert.Contains("Candidates: github.com/corfedo/web, gitlab.example/corfedo/web", ambiguous.Stderr);

        ai.Failure = TestData.ClientFailure(CorfedoFailure.AccessDenied, "sendAiMessage", HttpStatusCode.Forbidden, "missing_scope", scope: "corfedo:ai:invoke");
        var scope = await RunAsync(["ask", "Where?"]);
        Assert.Equal(4, scope.Exit);
        Assert.Contains("corfedo auth login --profile NAME --replace and keep the permission checked", scope.Stderr);
        Assert.Contains("Missing scope: corfedo:ai:invoke", scope.Stderr);
        using (var envelope = JsonDocument.Parse((await RunAsync(["ask", "Where?", "--format", "json"])).Stdout))
        {
            Assert.Equal("missing_scope", envelope.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("corfedo:ai:invoke", envelope.RootElement.GetProperty("error").GetProperty("scope").GetString());
        }

        ai.Failure = TestData.ClientFailure(CorfedoFailure.Conflict, "sendAiMessage", HttpStatusCode.Conflict, "conversation_busy");
        Assert.Equal(2, (await RunAsync(["ask", "Where?"])).Exit);
        Assert.Equal(("conversation_busy", 2), ResultPolicy.Failure((CorfedoClientException)ai.Failure));
        Assert.Equal(("conflict", 2), ResultPolicy.Failure(TestData.ClientFailure(CorfedoFailure.Conflict, "sendAiMessage", serverCode: "unknown_code")));
        Assert.Equal(("stream_failed", 6), ResultPolicy.Failure(TestData.ClientFailure(CorfedoFailure.StreamFailed, "streamAiRunEvents", serverCode: "internal")));

        ai.Failure = TestData.ClientFailure(CorfedoFailure.SpendingLimitReached, "sendAiMessage", HttpStatusCode.Conflict, "limit_exceeded",
            spendingLimit: new ApiSpendingLimit { Scope = ApiSpendingLimitScope.Tenant, ResetsAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero) });
        var limit = await RunAsync(["ask", "Where?"]);
        Assert.Equal(6, limit.Exit);
        Assert.Contains("The workspace limit resets at 2026-11-01 00:00:00Z.", limit.Stderr);
    }

    [Fact]
    public async Task A_failed_session_renewal_ends_the_command_with_sign_in_guidance()
    {
        ai.Failure = TestData.ClientFailure(CorfedoFailure.ReauthorizationRequired, "renewSession");
        var (exit, _, stderr) = await RunAsync(["ask", "Where?"]);
        Assert.Equal(3, exit);
        Assert.Contains("corfedo auth login --profile NAME --replace", stderr);
    }

    [Fact]
    public async Task Interrupting_a_stream_cancels_the_run_and_exits_130()
    {
        using var interrupt = new CancellationTokenSource();
        ai.Events = [Started()];
        ai.Hold = true;
        ai.Received = _ => interrupt.Cancel();
        var (exit, _, stderr) = await RunAsync(["ask", "Where?"], cancellation: interrupt.Token);
        Assert.Equal(130, exit);
        Assert.Equal([Run], ai.Cancelled);
        Assert.Contains("cancelled", stderr);
    }

    [Fact]
    public async Task Interrupting_a_wait_finds_the_run_by_sending_the_message_again_and_cancels_it()
    {
        using var interrupt = new CancellationTokenSource();
        ai.Send = _ => { interrupt.Cancel(); throw new OperationCanceledException(interrupt.Token); };
        ai.Events = [Started()];
        ai.Hold = true;
        var (exit, _, _) = await RunAsync(["ask", "Where?", "--no-stream"], cancellation: interrupt.Token);
        Assert.Equal(130, exit);
        Assert.Equal(2, ai.Sent.Count);
        Assert.Equal(ai.Sent[0].ClientMessageId, ai.Sent[1].ClientMessageId);
        Assert.Equal([Run], ai.Cancelled);
    }

    [Fact]
    public async Task Conversations_are_listed_shown_with_rendered_answers_and_deleted_with_confirmation()
    {
        ai.Page = new() { Conversations = [new() { ConversationId = Conversation, Title = "Shards", CreatedAt = DateTimeOffset.UnixEpoch,
            LastActivityAt = DateTimeOffset.UnixEpoch, Running = false }], NextCursor = "next" };
        var list = await RunAsync(["conversations", "list", "--limit", "5"]);
        Assert.Equal(0, list.Exit);
        Assert.Equal($"{Conversation}\t1970-01-01 00:00:00Z\tShards\nMore: --cursor next\n", list.Stdout);
        using (var page = JsonDocument.Parse((await RunAsync(["conversations", "list", "--format", "json"])).Stdout))
            Assert.Equal("next", page.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());

        ai.Conversation = new() { ConversationId = Conversation, Title = "Shards", CreatedAt = DateTimeOffset.UnixEpoch, LastActivityAt = DateTimeOffset.UnixEpoch,
            Running = false, EarlierBeforeOrdinal = 3, Messages = [new() { MessageId = Guid.NewGuid(), ClientMessageId = Guid.NewGuid(), Ordinal = 3,
                Text = "Where are shards chosen?", CreatedAt = DateTimeOffset.UnixEpoch, ProfileId = Guid.NewGuid(), Runs = [new() { RunId = Run,
                    CreatedAt = DateTimeOffset.UnixEpoch, Status = AiRunStatus.Ended, Outcome = AiRunOutcome.Completed, Answer = JsonSerializer.SerializeToElement(Answer),
                    Citations = Citations(), Sequence = 9 }] }] };
        var show = await RunAsync(["conversations", "show", Conversation.ToString(), "--before-ordinal", "4"]);
        Assert.Equal(0, show.Exit);
        Assert.Equal((20, 4), ai.ShowArguments);
        Assert.Contains("Earlier messages: --before-ordinal 3", show.Stdout);
        Assert.Contains("> Where are shards chosen?", show.Stdout);
        Assert.Contains($"Run {Run}: completed\n{Rendered}\n", show.Stdout);
        using (var shown = JsonDocument.Parse((await RunAsync(["conversations", "show", Conversation.ToString(), "--format", "json"])).Stdout))
        {
            var run = shown.RootElement.GetProperty("data").GetProperty("messages")[0].GetProperty("runs")[0];
            Assert.Equal(Answer, run.GetProperty("answer").GetString());
            Assert.Equal(Rendered, run.GetProperty("text").GetString());
            Assert.Equal("c1", run.GetProperty("renderedCitations")[0].GetProperty("key").GetString());
        }

        await profiles.MutateAsync((config, _) => { config.Profiles[0] = config.Profiles[0] with { LastConversationId = Conversation }; return Task.CompletedTask; }, default);
        Assert.Equal(2, (await RunAsync(["conversations", "delete", Conversation.ToString()])).Exit);
        Assert.Empty(ai.Deleted);
        Assert.Equal(0, (await RunAsync(["conversations", "delete", Conversation.ToString(), "--yes"])).Exit);
        Assert.Equal([Conversation], ai.Deleted);
        Assert.Null((await profiles.ResolveAsync("ci", default)).LastConversationId);
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string[] args, CliTerminal? terminal = null, CancellationToken cancellation = default)
    {
        using var stdout = new MemoryStream();
        using var stderr = new StringWriter();
        var exit = await CliApplication.RunAsync(args, stdout, TextWriter.Null, stderr, cancellation, profiles, terminal: terminal,
            ai: (_, _, _) => Task.FromResult(new AiSession(ai)));
        return (exit, Encoding.UTF8.GetString(stdout.ToArray()), stderr.ToString());
    }

    private static Dictionary<string, AiCitation> Citations()
    {
        var repository = new AiCitedRepository { Id = 7, Name = "github.com/corfedo/corfedo-search" };
        return new()
        {
            ["c1"] = new() { Kind = AiCitationKind.File, Repository = repository, Revision = TestData.Revision, Path = "src/select.rs" },
            ["c2"] = new() { Kind = AiCitationKind.Directory, Repository = repository, Revision = TestData.Revision, Path = "src/shard" },
            ["c3"] = new() { Kind = AiCitationKind.Repository, Repository = repository, Revision = TestData.Revision }
        };
    }

    private static AiRunStartedEvent Started() => new() { RunId = Run, ConversationId = Conversation, MessageId = Guid.NewGuid(), ProfileId = Guid.NewGuid() };
    private static AiToolStartedEvent Tool() => new() { Sequence = 2, CallId = Run, Name = "search_code", Arguments = "{}", Subagent = false };
    private static AiUsage Usage() => new() { InputTokens = 10, OutputTokens = 5, CachedInputTokens = 0, ModelCalls = 1,
        Cost = new() { Amount = 0.0123m, Currency = "USD", Reported = 0.0123m, Estimated = 0 } };
    private static AiRunCompletedEvent Completed(AiRunOutcome outcome, bool answered = true) => new()
    {
        Sequence = 9, Outcome = outcome, Answer = answered ? JsonSerializer.SerializeToElement(Answer) : null,
        Citations = answered ? Citations() : new Dictionary<string, AiCitation>(), Usage = Usage()
    };
    private static AiRunResult Result(AiRunStatus status, AiRunOutcome? outcome) => new()
    {
        RunId = Run, ConversationId = Conversation, Status = status, Outcome = outcome, RequiredCalls = [], Sequence = 9,
        Answer = outcome is null ? null : JsonSerializer.SerializeToElement(Answer), Citations = outcome is null ? null : Citations(),
        Usage = outcome is null ? null : Usage()
    };

    private sealed class FakeAi : IAiClient
    {
        internal List<AiRunEvent> Events = [];
        internal bool Hold;
        internal Exception? Failure;
        internal Action<AiRunEvent>? Received;
        internal Func<SendAiMessage, AiRunResult>? Send;
        internal AiConversationPage? Page;
        internal AiConversation? Conversation;
        internal (int, int?) ShowArguments;
        internal readonly List<SendAiMessage> Sent = [];
        internal readonly List<Guid> Cancelled = [];
        internal readonly List<Guid> Deleted = [];

        public async Task<AiRunResult> StreamAsync(SendAiMessage message, Func<AiRunEvent, CancellationToken, Task> received, CancellationToken ct)
        {
            Sent.Add(message);
            if (Failure is not null) throw Failure;
            AiRunCompletedEvent? completed = null;
            foreach (var item in Events)
            {
                await received(item, ct);
                Received?.Invoke(item);
                completed = item as AiRunCompletedEvent ?? completed;
            }
            if (Hold) await Task.Delay(Timeout.Infinite, ct);
            return new()
            {
                RunId = Run, ConversationId = AskCommandTests.Conversation, Status = AiRunStatus.Ended, Outcome = completed!.Outcome,
                Answer = completed.Answer, Citations = completed.Citations, Usage = completed.Usage, RequiredCalls = [], Sequence = completed.Sequence
            };
        }

        public Task<AiRunResult> SendAsync(SendAiMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.FromResult(Send!(message));
        }

        public Task<AiRunCancellation> CancelAsync(Guid runId, CancellationToken ct)
        {
            Cancelled.Add(runId);
            return Task.FromResult(new AiRunCancellation { Outcome = AiCancelOutcome.Requested });
        }

        public Task<AiConversationPage> ListConversationsAsync(int limit, string? cursor, CancellationToken ct) => Task.FromResult(Page!);

        public Task<AiConversation> GetConversationAsync(Guid conversationId, int limit, int? beforeOrdinal, CancellationToken ct)
        {
            ShowArguments = (limit, beforeOrdinal);
            return Task.FromResult(Conversation!);
        }

        public Task DeleteConversationAsync(Guid conversationId, CancellationToken ct)
        {
            Deleted.Add(conversationId);
            return Task.CompletedTask;
        }
    }
}
