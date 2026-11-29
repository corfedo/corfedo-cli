using Corfedo.Client.Models;
using Corfedo.Cli.Output;

namespace Corfedo.Cli.Ai;

/// <summary>
/// Shows a run's provisional step text on a terminal standard output and its tool activity on a terminal standard error. Discarded text is
/// redrawn. <see cref="ClearAsync"/> erases the progress, tool lines included when both streams share the terminal, so the answer replaces
/// it; progress taller than the terminal stays and the answer follows it.
/// </summary>
internal sealed class TerminalProgress(CliOutput output, TextWriter stderr, CliTerminal terminal)
{
    private readonly SortedDictionary<int, string> steps = [];
    private readonly Dictionary<Guid, string> tools = [];
    private int? lastStep;
    private int rows, column;

    internal async Task ApplyAsync(AiRunEvent item, CancellationToken ct)
    {
        switch (item)
        {
            case AiTextDeltaEvent delta:
                steps[delta.Step] = steps.GetValueOrDefault(delta.Step) + delta.Text;
                if (!terminal.Output) break;
                if (lastStep is { } previous && previous != delta.Step) await WriteAsync("\n\n", ct).ConfigureAwait(false);
                lastStep = delta.Step;
                await WriteAsync(TextPresentation.Safe(delta.Text), ct).ConfigureAwait(false);
                break;
            case AiTextDiscardedEvent discarded:
                foreach (var step in steps.Keys.Where(x => x >= discarded.Step).ToArray()) steps.Remove(step);
                await RedrawAsync(ct).ConfigureAwait(false);
                break;
            case AiRunSnapshotEvent snapshot:
                steps.Clear();
                foreach (var step in snapshot.Steps) steps[step.Step] = step.Text;
                await RedrawAsync(ct).ConfigureAwait(false);
                break;
            case AiToolStartedEvent started:
                tools[started.CallId] = started.Name;
                await ToolAsync($"Tool: {TextPresentation.Safe(started.Name)}").ConfigureAwait(false);
                break;
            case AiToolCompletedEvent completed:
                var name = TextPresentation.Safe(tools.GetValueOrDefault(completed.CallId, "tool"));
                await ToolAsync(completed.ErrorCode is { } code ? $"Tool: {name} failed ({TextPresentation.Safe(code)})"
                    : completed.ResultCount is { } count ? $"Tool: {name} returned {count} results" : $"Tool: {name} done").ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Erases the progress shown so far; false when it is taller than the terminal and stays.</summary>
    internal async Task<bool> ClearAsync(CancellationToken ct)
    {
        if (!terminal.Output || (rows == 0 && column == 0)) return true;
        var erasable = rows < terminal.Height - 1;
        var sequence = erasable ? "\r" + (rows > 0 ? $"\u001b[{rows}A" : "") + "\u001b[J" : column > 0 ? "\n\n" : "\n";
        (rows, column, lastStep) = (0, 0, null);
        await output.WriteProgressAsync(sequence, ct).ConfigureAwait(false);
        return erasable;
    }

    private async Task RedrawAsync(CancellationToken ct)
    {
        if (!terminal.Output) return;
        await ClearAsync(ct).ConfigureAwait(false);
        lastStep = steps.Count == 0 ? null : steps.Keys.Last();
        await WriteAsync(TextPresentation.Safe(string.Join("\n\n", steps.Values)), ct).ConfigureAwait(false);
    }

    private async Task ToolAsync(string line)
    {
        if (!terminal.Error) return;
        // Tool lines count as progress only when they share the terminal with the step text.
        var text = (terminal.Output && column > 0 ? "\n" : "") + line + "\n";
        if (terminal.Output) Track(text);
        await stderr.WriteAsync(text).ConfigureAwait(false);
        await stderr.FlushAsync().ConfigureAwait(false);
    }

    private async Task WriteAsync(string text, CancellationToken ct)
    {
        if (text.Length == 0) return;
        Track(text);
        await output.WriteProgressAsync(text, ct).ConfigureAwait(false);
    }

    private void Track(string text)
    {
        foreach (var character in text)
        {
            if (character == '\n') { rows++; column = 0; continue; }
            if (++column < terminal.Width) continue;
            rows++;
            column = 0;
        }
    }
}
