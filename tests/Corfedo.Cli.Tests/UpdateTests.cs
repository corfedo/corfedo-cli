using System.Net;
using System.Text.Json;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class UpdateTests
{
    [Fact]
    public void Release_comparison_orders_rcs_numerically_and_ignores_build_metadata()
    {
        Assert.True(CliVersion.Compare("0.1.0-rc.10", "0.1.0-rc.2") > 0);
        Assert.True(CliVersion.Compare("0.1.0", "0.1.0-rc.10") > 0);
        Assert.True(CliVersion.Compare("0.2.0", "0.1.99") > 0);
        Assert.Equal(0, CliVersion.Compare("0.1.0+abc", "0.1.0+def"));
        Assert.Throws<CliException>(() => CliVersion.FromTag("v0.1.0-rc.01"));
    }

    [Fact]
    public async Task Check_reports_newer_release_without_installing_and_update_never_downgrades()
    {
        using var output = new MemoryStream();
        using var http = new HttpClient(new ReleaseHandler("v9.0.0"));
        var installed = 0;
        Task Install(string version, CancellationToken _) { Assert.Equal("9.0.0", version); installed++; return Task.CompletedTask; }
        Assert.Equal(0, await CliUpdater.RunAsync(new(output), true, default, http, Install));
        Assert.Equal(0, installed);
        using (var result = JsonDocument.Parse(output.ToArray()))
        {
            Assert.True(result.RootElement.GetProperty("data").GetProperty("updateAvailable").GetBoolean());
            Assert.False(result.RootElement.GetProperty("data").GetProperty("updated").GetBoolean());
        }
        output.SetLength(0);
        Assert.Equal(0, await CliUpdater.RunAsync(new(output), false, default, http, Install));
        Assert.Equal(1, installed);
        Assert.True(CliVersion.Compare("0.0.0", CliVersion.Current) < 0);
        using var older = new HttpClient(new ReleaseHandler("v0.0.0"));
        output.SetLength(0);
        Assert.Equal(0, await CliUpdater.RunAsync(new(output), false, default, older, Install));
        Assert.Equal(1, installed);
    }

    [Fact]
    public async Task Release_redirect_cannot_select_another_repository_or_invalid_tag()
    {
        foreach (var location in new[] { "https://attacker.example/v9.0.0", "https://github.com/other/repo/releases/tag/v9.0.0",
            "https://github.com/corfedo/corfedo-cli/releases/tag/not-a-version" })
        {
            using var http = new HttpClient(new ReleaseHandler(location));
            using var output = new MemoryStream();
            await Assert.ThrowsAsync<CliException>(() => CliUpdater.RunAsync(new(output), false, default, http,
                (_, _) => throw new Exception("Invalid release must never be installed.")));
            Assert.Equal(0, output.Length);
        }
    }

    private sealed class ReleaseHandler(string tag) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal("https://github.com/corfedo/corfedo-cli/releases/latest", request.RequestUri!.AbsoluteUri);
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(tag.StartsWith("https://", StringComparison.Ordinal) ? tag
                : "https://github.com/corfedo/corfedo-cli/releases/tag/" + tag);
            return Task.FromResult(response);
        }
    }
}
