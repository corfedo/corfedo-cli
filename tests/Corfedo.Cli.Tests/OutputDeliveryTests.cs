using System.Text;
using System.Text.Json;
using Corfedo.Client.Models;
using Corfedo.Client.Serialization;
using Corfedo.Cli.Output;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class OutputDeliveryTests
{
    [Fact]
    public async Task Cancellation_after_record_delivery_starts_finishes_the_record_and_keeps_its_cursor()
    {
        using var caller = new CancellationTokenSource();
        using var target = new RecordStream(caller, fail: false);
        async IAsyncEnumerable<CodeSearchPage> Pages()
        {
            await Task.Yield();
            yield return new() { Status = CodeSearchStatus.Complete, Continuation = "delivered" };
            caller.Token.ThrowIfCancellationRequested();
        }
        Assert.Equal(130, await PageOutput.WriteAsync("search", Pages(), CorfedoWire.Serialize, ResultPolicy.Search,
            "initial", new(target), false, caller.Token, userCancellation: caller.Token));
        var lines = Encoding.UTF8.GetString(target.ToArray()).TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length);
        using var page = JsonDocument.Parse(lines[0]);
        using var summary = JsonDocument.Parse(lines[1]);
        Assert.Equal("page", page.RootElement.GetProperty("recordType").GetString());
        Assert.Equal("delivered", summary.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());
        Assert.Equal(1, summary.RootElement.GetProperty("data").GetProperty("pagesDelivered").GetInt32());
    }

    [Fact]
    public async Task A_partial_or_blocked_sink_never_receives_a_summary_after_the_incomplete_record()
    {
        async IAsyncEnumerable<CodeSearchPage> Pages()
        {
            await Task.Yield(); yield return new() { Status = CodeSearchStatus.Complete, Continuation = "not-delivered" };
        }
        foreach (var failure in new[] { false, true })
        {
            using var caller = new CancellationTokenSource();
            using var target = new RecordStream(caller, fail: true, omitOnlyNewline: failure);
            var output = new CliOutput(target);
            Assert.Equal(9, await PageOutput.WriteAsync("search", Pages(), CorfedoWire.Serialize, ResultPolicy.Search, "initial", output, false, default));
            Assert.True(output.SinkIncomplete);
            Assert.Equal(0, output.BytesDelivered);
            Assert.DoesNotContain("summary", Encoding.UTF8.GetString(target.ToArray()));
        }
        var stalled = new StalledStream();
        var bounded = new CliOutput(stalled);
        Assert.Equal(9, await PageOutput.WriteAsync("search", Pages(), CorfedoWire.Serialize, ResultPolicy.Search, "initial", bounded, false, default));
        Assert.True(bounded.SinkIncomplete);
    }

    private sealed class RecordStream(CancellationTokenSource caller, bool fail, bool omitOnlyNewline = false) : MemoryStream
    {
        private bool first = true;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => new(WriteAsync(buffer.ToArray(), 0, buffer.Length, ct));
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (!first) { await base.WriteAsync(buffer, offset, count, ct); return; }
            first = false;
            var prefix = omitOnlyNewline ? count - 1 : count / 2;
            await base.WriteAsync(buffer, offset, prefix, ct);
            caller.Cancel();
            if (fail) throw new IOException("Synthetic interrupted delivery.");
            // Cancellation of the invocation must not cancel the independent record delivery.
            ct.ThrowIfCancellationRequested();
            await base.WriteAsync(buffer, offset + prefix, count - prefix, ct);
        }
    }

    private sealed class StalledStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => new(Task.Delay(Timeout.InfiniteTimeSpan));
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }
}
