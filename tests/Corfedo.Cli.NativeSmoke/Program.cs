using System.Text.Json;
using Corfedo.Client.Models;
using Corfedo.Client.Serialization;
using System.Text.Json.Serialization;
using Corfedo.Cli;
using Corfedo.Cli.Ai;
using Corfedo.Cli.Commands;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;
using Corfedo.Cli.Tests;

if (args.Length == 2 && args[0] == "--output-streams")
{
    await OutputStreams.CheckAsync(args[1]);
    return;
}

if (args.Length == 3 && args[0] == "--update-install")
{
    await CliUpdater.InstallAsync(args[2], args[1], default);
    Console.WriteLine("Native installer update passed.");
    return;
}

if (await NativeStoreScenarios.RunAsync(args)) return;
if (args.Length == 1 && args[0] == "--native-proof-keys") { await NativeDpopScenarios.RunAsync(); return; }

var path = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-native-" + Guid.NewGuid().ToString("N"));
var profiles = new ProfileStore(path);
try
{
    foreach (var command in new[] { new[] { "version" }, new[] { "capabilities" }, new[] { "schema", "--command", "read" } })
    {
        using var output = new MemoryStream();
        if (await CliApplication.RunAsync([.. command, "--format", "json"], output, TextWriter.Null, TextWriter.Null, profiles: profiles) != 0)
            throw new Exception("Native offline command failed.");
        using var json = JsonDocument.Parse(output.ToArray());
        if (json.RootElement.GetProperty("outcome").GetString() != "complete") throw new Exception("Native envelope failed.");
    }
    await profiles.MutateAsync((config, _) =>
    {
        config.Profiles.Add(new() { Name = "native", Kind = "api-key", ApiBaseUri = TestData.Binding.ApiBaseUri, ApiKey = TestData.ApiKey, KeyFile = "/not-opened" });
        return Task.CompletedTask;
    }, default);
    using var response = new MemoryStream();
    if (await CliApplication.RunAsync(["profile", "use", "native"], response, TextWriter.Null, TextWriter.Null, profiles: profiles) != 0
        || (await profiles.ResolveAsync(null, default)).ApiKey != TestData.ApiKey) throw new Exception("Native local profile roundtrip failed.");
    response.SetLength(0);
    if (await CliApplication.RunAsync(["schema"], response, TextWriter.Null, TextWriter.Null, profiles: profiles) != 2)
        throw new Exception("Native usage error failed.");
    if (response.Length != 0) throw new Exception("Usage must not emit a JSON envelope.");
    response.SetLength(0);
    if (await CliApplication.RunAsync(["auth", "login", "--non-interactive", "--profile", "blocked",
        "--api", TestData.Binding.ApiBaseUri.ToString(),
        "--client-id", TestData.Binding.ClientId, "--expected-tenant", TestData.Binding.TenantId.ToString("D")],
        response, TextWriter.Null, TextWriter.Null, profiles: profiles) != 3)
        throw new Exception("Native typed arguments/noninteractive login guard failed.");
    var file = ReadCommands.ReadFile(TestData.Repository, "src/read.cs", TestData.Revision, "3:", null);
    var addressed = CorfedoWire.ParseReadCodeFile(CorfedoWire.Serialize(file));
    if (addressed.Repository != TestData.Repository || addressed.Path != "src/read.cs" || addressed.Revision != TestData.Revision
        || addressed.Lines is not { Start: 3, End: null })
        throw new Exception("Native linked SDK address serialization failed.");
    if (ResultPolicy.Search(new() { Status = CodeSearchStatus.Partial }).ExitCode != 7)
        throw new Exception("Native partial-result exit failed.");
    var cited = new Dictionary<string, AiCitation> { ["c1"] = new() { Kind = AiCitationKind.File, Revision = TestData.Revision, Path = "src/read.cs",
        Repository = new() { Id = 7, Name = TestData.Repository } } };
    var completed = new AiRunCompletedEvent { Sequence = 3, Outcome = AiRunOutcome.Completed, Answer = JsonSerializer.SerializeToElement("[read](cite:c1:2-4)",
        AiNativeJson.Default.String), Citations = cited, Usage = new() { InputTokens = 1, OutputTokens = 1, CachedInputTokens = 0, ModelCalls = 1,
            Cost = new() { Amount = 0.01m, Currency = "USD", Reported = 0.01m, Estimated = 0 } } };
    using (var events = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes<AiRunEvent>(completed, AiJson.Default.AiRunEvent)))
        if (events.RootElement.GetProperty("type").GetString() != "run.completed" || events.RootElement.GetProperty("outcome").GetString() != "completed"
            || events.RootElement.GetProperty("sequence").GetString() != "3")
            throw new Exception("Native AI event serialization failed.");
    if (AnswerRendering.Render(completed.Answer, cited).Text != "read (corfedo/corfedo-cli/src/read.cs:2-4)")
        throw new Exception("Native citation rendering failed.");
    Console.WriteLine("CLI native smoke passed: parsing, package/contract metadata, schema, local profiles, safe errors, addressed SDK requests and AI output.");
}
finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }

[JsonSerializable(typeof(string))]
internal partial class AiNativeJson : JsonSerializerContext;
