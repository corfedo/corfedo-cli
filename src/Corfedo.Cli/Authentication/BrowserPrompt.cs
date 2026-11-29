using Corfedo.Client.Authentication;
using Corfedo.Cli.Output;

namespace Corfedo.Cli.Authentication;

/// <summary>Shows the sign-in link in the terminal. When no browser opened on this machine, it reads the address the browser was sent to
/// after sign-in and completes sign-in with it.</summary>
internal sealed class BrowserPrompt(TextWriter terminal, Stream input)
{
    /// <summary>Linux without a graphical session has no browser to open. Starting one there fails without telling the CLI.</summary>
    internal static bool CanOpenBrowser => !OperatingSystem.IsLinux()
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>Returns at once. Reading a pasted address continues until sign-in ends and <paramref name="ct"/> is canceled.</summary>
    internal void Started(BrowserSignIn signIn, CancellationToken ct)
    {
        var link = TextPresentation.Safe(signIn.AuthorizationUri.AbsoluteUri);
        if (signIn.BrowserOpened)
            terminal.Write($"Opening your browser to sign in to Corfedo.\nIf it does not open, open this link in a browser:\n\n  {link}\n\n"
                + "Waiting for you to finish signing in...\n");
        else
        {
            terminal.Write($"Open this link in a browser to sign in to Corfedo:\n\n  {link}\n\n"
                + "After you sign in, the browser goes to a localhost page that may not load.\n"
                + "Copy that page's address from the address bar and paste it here.\nAddress: ");
            _ = ReadCallbackAsync(signIn, ct);
        }
        terminal.Flush();
    }

    private async Task ReadCallbackAsync(BrowserSignIn signIn, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(input, leaveOpen: true);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                var text = line.Trim();
                if (text.Length == 0) continue;
                try
                {
                    if (!Uri.TryCreate(text, UriKind.Absolute, out var address)) throw new ArgumentException("Not an address.");
                    await signIn.CompleteAsync(address, ct).ConfigureAwait(false);
                    return;
                }
                catch (ArgumentException)
                {
                    terminal.Write("That address does not finish this sign-in. Paste the full address from the browser's address bar.\nAddress: ");
                    terminal.Flush();
                }
            }
        }
        // Sign-in finished or stopped, or the input closed. The sign-in itself reports its outcome.
        catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException) { }
    }
}
