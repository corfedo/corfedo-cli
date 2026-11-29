using System.Diagnostics;
using System.Net;
using Corfedo.Cli.Output;

namespace Corfedo.Cli;

internal static class CliUpdater
{
    private const string Repository = "https://github.com/corfedo/corfedo-cli";

    internal static async Task<int> RunAsync(CliOutput output, bool check, CancellationToken ct,
        HttpClient? http = null, Func<string, CancellationToken, Task>? install = null)
    {
        using var ownedHttp = http is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) : null;
        var latest = await LatestAsync(http ?? ownedHttp!, ct).ConfigureAwait(false);
        var available = CliVersion.Compare(latest, CliVersion.Current) > 0;
        var updated = available && !check;
        if (updated) await (install ?? InstallAsync)(latest, ct).ConfigureAwait(false);
        return await output.WriteAsync("update", json =>
        {
            json.WriteStartObject();
            json.WriteString("currentVersion", CliVersion.Current);
            json.WriteString("latestVersion", latest);
            json.WriteBoolean("updateAvailable", available);
            json.WriteBoolean("updated", updated);
            json.WriteEndObject();
        }, ct, text: writer => writer.WriteLine(updated ? $"Updated Corfedo to {latest}."
            : available ? $"Update available: {CliVersion.Current} → {latest}. Run corfedo update to install."
            : $"Corfedo {CliVersion.Current} is up to date.")).ConfigureAwait(false);
    }

    private static async Task<string> LatestAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, Repository + "/releases/latest");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new CliException("release_unavailable", 6);
            var location = response.Headers.Location;
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || location is null)
                throw new CliException("release_lookup_failed", 6);
            var target = new Uri(request.RequestUri!, location);
            var prefix = Repository + "/releases/tag/";
            if (!target.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal) || target.Query.Length != 0 || target.Fragment.Length != 0)
                throw new CliException("invalid_release_location", 8);
            return CliVersion.FromTag(target.AbsoluteUri[prefix.Length..]);
        }
        catch (HttpRequestException) { throw new CliException("release_lookup_failed", 6); }
    }

    private static Task InstallAsync(string version, CancellationToken ct)
        => InstallAsync(version, Environment.ProcessPath ?? throw new CliException("installation_not_managed", 9), ct);

    internal static async Task InstallAsync(string version, string executable, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) throw new CliException("update_platform_unsupported", 2);
        executable = new FileInfo(executable).ResolveLinkTarget(true)?.FullName ?? executable;
        var bundle = Path.GetDirectoryName(executable)!;
        var marker = Path.Combine(bundle, ".corfedo-install");
        if (!File.Exists(marker) || new FileInfo(marker).Length > 8192) throw new CliException("installation_not_managed", 9);
        var paths = await File.ReadAllLinesAsync(marker, ct).ConfigureAwait(false);
        if (paths.Length != 2 || paths.Any(path => !Path.IsPathFullyQualified(path))
            || Path.GetFullPath(paths[0]) != Directory.GetParent(bundle)?.FullName
            || new FileInfo(Path.Combine(paths[1], "corfedo")).ResolveLinkTarget(true)?.FullName != executable)
            throw new CliException("installation_not_managed", 9);
        var script = Path.Combine(Path.GetTempPath(), "corfedo-update-" + Guid.NewGuid().ToString("N") + ".sh");
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var resource = typeof(CliUpdater).Assembly.GetManifestResourceStream("Corfedo.Cli.install.sh")!)
            await using (var file = new FileStream(script, fileOptions))
                await resource.CopyToAsync(file, ct).ConfigureAwait(false);
            var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(script);
            start.Environment["CORFEDO_VERSION"] = "v" + version;
            start.Environment["CORFEDO_INSTALL_DIR"] = paths[0];
            start.Environment["CORFEDO_BIN_DIR"] = paths[1];
            using var process = Process.Start(start) ?? throw new CliException("update_failed", 9);
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new CliException("update_failed", 9);
        }
        finally { File.Delete(script); }
    }
}
