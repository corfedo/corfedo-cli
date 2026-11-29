using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Client.Pagination;
using Corfedo.Cli.Dependencies;
using Corfedo.Cli.Profiles;
using Xunit;

namespace Corfedo.Cli.Tests;

public sealed class DependencyCommandTests : IDisposable
{
    private readonly string directory = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "corfedo-cli-dependencies-" + Guid.NewGuid().ToString("N"));
    private readonly ProfileStore profiles;
    private readonly FakeDependencies dependencies = new();

    public DependencyCommandTests()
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
    public async Task Dependencies_print_the_server_text_and_exit_by_coverage()
    {
        dependencies.Coverage = DependencyCoverageState.Partial;
        var (exit, stdout, _) = await RunAsync(["dependencies", "acme/api", "--ecosystem", "pypi", "--package", "certifi", "--directness", "transitive", "--limit", "5"]);
        Assert.Equal((7, $"## github.com/acme/api revision 0123456789ab\ndependencies: partial\n{FakeDependencies.CheckoutText}\n"), (exit, stdout));
        var request = Assert.IsType<ListDependencies>(Assert.Single(dependencies.Requests));
        Assert.Equal(("acme/api", DependencyEcosystem.Pypi, "certifi", DependencyDirectness.Transitive, 5),
            (request.Repository, request.Ecosystem, request.Package, request.Directness, request.Limit));
        Assert.Equal(0, (await RunAsync(["dependencies", "acme/api", "--allow-partial"])).Exit);
        Assert.Equal(50, Assert.IsType<ListDependencies>(dependencies.Requests[^1]).Limit);
        dependencies.Coverage = DependencyCoverageState.NotIndexed;
        Assert.Equal(6, (await RunAsync(["dependencies", "acme/api"])).Exit);
        dependencies.Coverage = DependencyCoverageState.Scanned;
        Assert.Equal(0, (await RunAsync(["dependencies", "acme/api"])).Exit);
    }

    [Fact]
    public async Task Json_carries_the_api_model_with_its_cursor_and_all_pages_need_jsonl()
    {
        dependencies.Coverage = DependencyCoverageState.Scanned;
        var (exit, stdout, _) = await RunAsync(["dependencies", "acme/api", "--format", "json"]);
        Assert.Equal(0, exit);
        using (var envelope = JsonDocument.Parse(stdout))
        {
            Assert.Equal("dependencies", envelope.RootElement.GetProperty("command").GetString());
            Assert.Equal("scanned", envelope.RootElement.GetProperty("data").GetProperty("state").GetString());
            Assert.Equal("c1", envelope.RootElement.GetProperty("pagination").GetProperty("continuation").GetString());
            var files = envelope.RootElement.GetProperty("data").GetProperty("dependencies")[0].GetProperty("files");
            Assert.Equal([".github/workflows/ci.yml 12:build 30:lint", ".github/workflows/release.yml 18:publish"], files.EnumerateArray().Select(file =>
                string.Join(' ', [file.GetProperty("path").GetString(), .. file.GetProperty("uses").EnumerateArray()
                    .Select(use => $"{use.GetProperty("location").GetString()}:{string.Join(',', use.GetProperty("contexts").EnumerateArray().Select(x => x.GetString()))}")])));
        }
        Assert.Equal(2, (await RunAsync(["security", "findings", "--all"])).Exit);
        var (allExit, lines, _) = await RunAsync(["security", "findings", "--all", "--format", "jsonl", "--state", "open", "--severity", "not-calculated"]);
        Assert.Equal(0, allExit);
        Assert.Equal(2, lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        var request = Assert.IsType<ListSecurityFindings>(dependencies.Requests[^1]);
        Assert.Equal([SecurityFindingState.Open], request.States);
        Assert.Equal([SecuritySeverity.NotCalculated], request.Severities);
    }

    [Fact]
    public async Task Packages_are_ecosystem_slash_name_and_usage_and_package_findings_are_written_by_the_cli()
    {
        var (exit, stdout, _) = await RunAsync(["packages", "usage", "github-actions/actions/checkout"]);
        Assert.Equal(0, exit);
        var usage = Assert.IsType<GetPackageUsage>(dependencies.Requests[^1]);
        Assert.Equal((DependencyEcosystem.GithubActions, "actions/checkout"), (usage.Ecosystem, usage.Name));
        Assert.Equal("github-actions/actions/checkout used by 2 repositories\nanalysed: 3 of 3 repositories\nv4\taction\t2 repositories\t2 direct\t0 transitive\n", stdout);
        var findings = await RunAsync(["security", "package", "npm/@scope/pkg"]);
        Assert.Equal("1.0.0\tinstalled\t1 open\t0 uncertain\t0 dismissed\t0 resolved\tin 1 repository\n  GHSA-1\tcritical\t1 open\tfixed 1.0.1\n    Prototype pollution\n",
            findings.Stdout);
        Assert.Equal("@scope/pkg", Assert.IsType<ListPackageFindings>(dependencies.Requests[^1]).Name);
        // One version's uses name its origin and version; the text is the server's.
        var uses = await RunAsync(["packages", "uses", "github-actions/actions/checkout", "--origin", "action", "--version", "v4", "--limit", "5"]);
        Assert.Equal((0, "rows: 0\n"), (uses.Exit, uses.Stdout));
        Assert.Equal((DependencyEcosystem.GithubActions, "actions/checkout", PackageOrigin.Action, "v4", 5),
            Assert.IsType<ListPackageUses>(dependencies.Requests[^1]) is var listed ? (listed.Ecosystem, listed.Name, listed.Origin, listed.Version, listed.Limit) : default);
        // A package's versions need a version prefix, empty for all of them.
        Assert.Equal(0, (await RunAsync(["packages", "complete", "--ecosystem", "nuget", "--name", "Npgsql"])).Exit);
        Assert.Equal(("Npgsql", ""), Assert.IsType<CompletePackages>(dependencies.Requests[^1]) is var versions ? (versions.Name, versions.VersionPrefix) : default);
        Assert.Equal(0, (await RunAsync(["packages", "complete", "--ecosystem", "nuget"])).Exit);
        Assert.Null(Assert.IsType<CompletePackages>(dependencies.Requests[^1]).VersionPrefix);
        var opened = dependencies.Opened;
        foreach (var invalid in new[] { new[] { "packages", "usage", "react" }, ["packages", "usage", "cobol/x"], ["security", "findings", "--state", "fixed"],
            ["security", "findings", "--severity", "5"] })
        {
            var result = await RunAsync(invalid);
            Assert.Equal(2, result.Exit);
            Assert.NotEmpty(result.Stderr);
        }
        Assert.Equal(opened, dependencies.Opened);
    }

    [Fact]
    public async Task Package_usage_prints_its_coverage_in_the_server_wording_and_json_carries_it()
    {
        dependencies.DeclaredOnly = 2;
        dependencies.UsageCoverage = new()
        {
            Analysed = 480,
            NotAnalysed = [new() { State = DependencyCoverageState.Failed, Repositories = 4 }, new() { State = DependencyCoverageState.NotIndexed, Repositories = 5 },
                new() { State = DependencyCoverageState.Pending, Repositories = 0 }],
            Gaps = [new() { Ecosystem = DependencyEcosystem.Npm, Kind = DependencyCoverageGap.FilesNotParsed, Files = 7, Repositories = 3 },
                new() { Ecosystem = DependencyEcosystem.Npm, Kind = DependencyCoverageGap.ManifestsWithoutLockfile, Files = 59, Repositories = 21 },
                new() { Ecosystem = DependencyEcosystem.Nuget, Kind = DependencyCoverageGap.OwnershipNotEstablished, Files = 1, Repositories = 1 }],
            TransitiveNotRecorded = [DependencyEcosystem.Maven]
        };
        var (exit, stdout, _) = await RunAsync(["packages", "usage", "npm/react"]);
        Assert.Equal(0, exit);
        Assert.Equal("""
            npm/react used by 2 repositories
            analysed: 480 of 489 repositories
            not analysed: 4 failed, 5 not indexed
            may hide uses: npm 7 files not parsed in 3 repositories, 59 manifests without lockfile in 21 repositories; nuget 1 manifests no lockfile names in 1 repository
            transitive uses not recorded: maven has no lockfile
            v4	action	2 repositories	2 direct	0 transitive
            2 repositories declare the package without an installed version

            """, stdout);
        foreach (var args in new[] { new[] { "packages", "usage", "npm/react", "--format", "json" }, ["packages", "complete", "re", "--format", "json"] })
        {
            using var envelope = JsonDocument.Parse((await RunAsync(args)).Stdout);
            var data = envelope.RootElement.GetProperty("data");
            var coverage = data.GetProperty("coverage");
            Assert.Equal((480, "failed:4 notIndexed:5 pending:0", "npm:filesNotParsed:7:3 npm:manifestsWithoutLockfile:59:21 nuget:ownershipNotEstablished:1:1", "maven"),
                (coverage.GetProperty("analysed").GetInt32(),
                    string.Join(' ', coverage.GetProperty("notAnalysed").EnumerateArray().Select(x => $"{x.GetProperty("state").GetString()}:{x.GetProperty("repositories").GetInt32()}")),
                    string.Join(' ', coverage.GetProperty("gaps").EnumerateArray().Select(x => $"{x.GetProperty("ecosystem").GetString()}:{x.GetProperty("kind").GetString()}:"
                        + $"{x.GetProperty("files").GetInt32()}:{x.GetProperty("repositories").GetInt32()}")),
                    string.Join(' ', coverage.GetProperty("transitiveNotRecorded").EnumerateArray().Select(x => x.GetString()))));
            if (args[1] == "usage") Assert.Equal(2, data.GetProperty("declaredOnlyRepositories").GetInt32());
        }
    }

    [Fact]
    public async Task A_dependency_page_in_json_carries_its_failure_code_and_gaps()
    {
        dependencies.Coverage = DependencyCoverageState.Failed;
        dependencies.Error = "clone_failed";
        dependencies.Gaps = [new() { Ecosystem = DependencyEcosystem.Npm, Kind = DependencyCoverageGap.FilesNotParsed, Files = 7, Repositories = 1 }];
        var (exit, stdout, _) = await RunAsync(["dependencies", "acme/api", "--format", "json"]);
        Assert.Equal(6, exit);
        using var envelope = JsonDocument.Parse(stdout);
        var data = envelope.RootElement.GetProperty("data");
        Assert.Equal(("failed", "clone_failed"), (data.GetProperty("state").GetString(), data.GetProperty("error").GetString()));
        var gap = Assert.Single(data.GetProperty("gaps").EnumerateArray());
        Assert.Equal(("npm", "filesNotParsed", 7, 1), (gap.GetProperty("ecosystem").GetString(), gap.GetProperty("kind").GetString(),
            gap.GetProperty("files").GetInt32(), gap.GetProperty("repositories").GetInt32()));
    }

    [Fact]
    public async Task A_cited_finding_and_advisory_open_by_their_ids_and_failures_keep_their_exit_codes()
    {
        dependencies.FindingCoverage = RepositorySecurityState.Scanned;
        var finding = await RunAsync(["security", "finding", "acme/api", "193"]);
        Assert.Equal((0, "GHSA-6q48-6c7w-9gw2 critical open github.com/acme/api finding 193\n"), (finding.Exit, finding.Stdout));
        Assert.Equal(("acme/api", "193"), Assert.IsType<GetSecurityFinding>(dependencies.Requests[^1]) is var request ? (request.Repository, request.FindingId) : default);
        dependencies.FindingCoverage = RepositorySecurityState.Failed;
        Assert.Equal(6, (await RunAsync(["security", "finding", "acme/api", "193"])).Exit);
        var advisory = await RunAsync(["security", "advisory", "GHSA-6q48-6c7w-9gw2"]);
        Assert.Equal((0, "GHSA-6q48-6c7w-9gw2 critical vulnerability\n"), (advisory.Exit, advisory.Stdout));
        using (var envelope = JsonDocument.Parse((await RunAsync(["security", "advisory", "GHSA-6q48-6c7w-9gw2", "--format", "json"])).Stdout))
            Assert.Equal("GHSA-6q48-6c7w-9gw2", envelope.RootElement.GetProperty("data").GetProperty("heading").GetProperty("advisoryId").GetString());

        dependencies.FindingCoverage = RepositorySecurityState.Scanned;
        var file = Path.Combine(directory, "request.json");
        await File.WriteAllTextAsync(file, """{"repository":"acme/api","findingId":"7"}""");
        Assert.Equal(2, (await RunAsync(["security", "finding", "acme/api", "193", "--request", file])).Exit);
        Assert.Equal(0, (await RunAsync(["security", "finding", "--request", file])).Exit);
        Assert.Equal("7", Assert.IsType<GetSecurityFinding>(dependencies.Requests[^1]).FindingId);

        dependencies.Failure = TestData.ClientFailure(CorfedoFailure.AccessDenied, "listSecurityFindings", HttpStatusCode.Forbidden, "missing_scope",
            scope: "corfedo:repositories:security:read");
        var denied = await RunAsync(["security", "findings"]);
        Assert.Equal(4, denied.Exit);
        Assert.Contains("keep the permission checked", denied.Stderr);
        Assert.Contains("Missing scope: corfedo:repositories:security:read", denied.Stderr);
        dependencies.Failure = TestData.ClientFailure(CorfedoFailure.ReferenceUnavailable, "getAdvisory", HttpStatusCode.NotFound, "not_found");
        Assert.Equal(5, (await RunAsync(["security", "advisory", "GHSA-0000"])).Exit);
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string[] args)
    {
        using var stdout = new MemoryStream();
        using var stderr = new StringWriter();
        var exit = await CliApplication.RunAsync(args, stdout, TextWriter.Null, stderr, default, profiles,
            dependencies: (_, _, _) => { dependencies.Opened++; return Task.FromResult(new DependencySession(dependencies)); });
        return (exit, Encoding.UTF8.GetString(stdout.ToArray()), stderr.ToString());
    }

    private sealed class FakeDependencies : IDependencyClient
    {
        internal int Opened;
        internal Exception? Failure;
        internal DependencyCoverageState Coverage;
        internal RepositorySecurityState FindingCoverage;
        internal string? Error;
        internal IReadOnlyList<DependencyGapCount> Gaps = [];
        internal int DeclaredOnly;
        internal DependencyCoverage UsageCoverage = new() { Analysed = 3, NotAnalysed = [], Gaps = [], TransitiveNotRecorded = [] };
        internal readonly List<object> Requests = [];

        private Task<T> Answer<T>(object request, T value)
        {
            Requests.Add(request);
            return Failure is { } failure ? Task.FromException<T>(failure) : Task.FromResult(value);
        }

        internal const string CheckoutText = """
            github-actions/actions/checkout action v4 direct 3 uses in 2 files
              .github/workflows/ci.yml at 12, 30 in jobs build, lint
              .github/workflows/release.yml at 18 in job publish
            """;
        private static readonly Dependency Checkout = Corfedo.Client.Serialization.CorfedoWire.ParseDependencyPage(Encoding.UTF8.GetBytes("""
            {"repository":"github.com/acme/api","state":"scanned","gaps":[],"dependencies":[{"ecosystem":"githubActions","name":"actions/checkout",
            "canonicalName":"actions/checkout","origin":"action","version":"v4","directness":"direct","files":[
            {"path":".github/workflows/ci.yml","kind":"manifest","uses":[{"location":"12","contexts":["build"]},{"location":"30","contexts":["lint"]}]},
            {"path":".github/workflows/release.yml","kind":"manifest","uses":[{"location":"18","contexts":["publish"]}]}]}]}
            """)).Dependencies[0];

        private const string Heading = """{"advisoryId":"GHSA-6q48-6c7w-9gw2","severity":"critical","classification":"vulnerability"}""";
        private static SecurityFinding Finding() => Corfedo.Client.Serialization.CorfedoWire.ParseSecurityFindingPage(Encoding.UTF8.GetBytes($$"""
            {"findings":[{"findingId":"193","repository":"github.com/acme/api","advisory":{{Heading}},"ecosystem":"pypi","package":"certifi","origin":"installed",
            "version":"2026.10.18","manifestPath":"uv.lock","severity":"critical","fixedVersions":[],"state":"open","firstDetectedAt":"2026-10-20T10:00:00Z"}],
            "total":1,"totalCapped":false}
            """)).Findings[0];

        public Task<DependencyPage> ListDependenciesAsync(ListDependencies request, CancellationToken ct) =>
            Answer(request, new DependencyPage
            {
                Repository = "github.com/acme/api", State = Coverage, Error = Error, Gaps = Gaps, Dependencies = [Checkout], NextCursor = "c1"
            });
        public Task<DependencyText> ListDependenciesTextAsync(ListDependencies request, CancellationToken ct) =>
            Answer(request, new DependencyText($"## github.com/acme/api revision 0123456789ab\ndependencies: {Coverage.ToString().ToLowerInvariant()}\n{CheckoutText}", Coverage));
        public IAsyncEnumerable<DependencyPage> DependencyPagesAsync(ListDependencies request, PageTraversalOptions options) => throw new NotSupportedException();
        public Task<PackageCompletions> CompletePackagesAsync(CompletePackages request, CancellationToken ct) => Answer(request, new PackageCompletions { Packages = [], HasMore = false, Coverage = UsageCoverage });
        public Task<string> CompletePackagesTextAsync(CompletePackages request, CancellationToken ct) => Answer(request, "packages\n");
        public Task<PackageUsage> GetPackageUsageAsync(GetPackageUsage request, CancellationToken ct) => Answer(request, new PackageUsage
        {
            CanonicalName = request.Name, UsingRepositories = 2, DeclaredOnlyRepositories = DeclaredOnly, Coverage = UsageCoverage, AdvisoriesSupported = true,
            Revision = "r1",
            Versions = [new() { Origin = PackageOrigin.Action, Version = "v4", Repositories = 2, Direct = 2, Transitive = 0, Unknown = 0, Instances = 2 }]
        });
        public Task<PackageUsePage> ListPackageUsesAsync(ListPackageUses request, CancellationToken ct) =>
            Answer(request, new PackageUsePage { Uses = [], Total = 0, Revision = "r1" });
        public Task<string> ListPackageUsesTextAsync(ListPackageUses request, CancellationToken ct) => Answer(request, "rows: 0\n");
        public IAsyncEnumerable<PackageUsePage> PackageUsePagesAsync(ListPackageUses request, PageTraversalOptions options) =>
            throw new NotSupportedException();
        public Task<SecurityFindingPage> ListFindingsAsync(ListSecurityFindings request, CancellationToken ct) => Answer(request, new SecurityFindingPage { Findings = [Finding()], Total = 1, TotalCapped = false });
        public Task<string> ListFindingsTextAsync(ListSecurityFindings request, CancellationToken ct) => Answer(request, "findings\n");
        public async IAsyncEnumerable<SecurityFindingPage> FindingPagesAsync(ListSecurityFindings request, PageTraversalOptions options)
        {
            Requests.Add(request);
            yield return await Task.FromResult(new SecurityFindingPage { Findings = [Finding()], Total = 1, TotalCapped = false });
        }
        public Task<SecurityFindingDetail> GetFindingAsync(GetSecurityFinding request, CancellationToken ct) => throw new NotSupportedException();
        public Task<SecurityFindingText> GetFindingTextAsync(GetSecurityFinding request, CancellationToken ct) =>
            Answer(request, new SecurityFindingText("GHSA-6q48-6c7w-9gw2 critical open github.com/acme/api finding 193\n", FindingCoverage));
        public Task<PackageFindings> ListPackageFindingsAsync(ListPackageFindings request, CancellationToken ct) => Answer(request,
            Corfedo.Client.Serialization.CorfedoWire.ParsePackageFindings(Encoding.UTF8.GetBytes("""
                {"versions":[{"origin":"installed","version":"1.0.0","open":1,"uncertain":0,"dismissed":0,"resolved":0,"repositories":1,
                "advisories":[{"advisory":{"advisoryId":"GHSA-1","title":"Prototype pollution","severity":"critical","classification":"vulnerability"},"fixedVersions":["1.0.1"],"open":1}]}]}
                """)));
        public Task<AdvisoryPage> ListAdvisoriesAsync(ListAdvisories request, CancellationToken ct) => Answer(request, new AdvisoryPage { Advisories = [], Total = 0, TotalCapped = false });
        public Task<string> ListAdvisoriesTextAsync(ListAdvisories request, CancellationToken ct) => Answer(request, "advisories\n");
        public IAsyncEnumerable<AdvisoryPage> AdvisoryPagesAsync(ListAdvisories request, PageTraversalOptions options) => throw new NotSupportedException();
        public Task<Advisory> GetAdvisoryAsync(string advisoryId, CancellationToken ct) => Answer(advisoryId,
            Corfedo.Client.Serialization.CorfedoWire.ParseAdvisory(Encoding.UTF8.GetBytes($$"""
                {"heading":{{Heading}},"aliases":[],"records":[],"affectedPackages":[],"affectedInWorkspace":[],"affectedTruncated":false,"weaknesses":[]}
                """)));
        public Task<string> GetAdvisoryTextAsync(string advisoryId, CancellationToken ct) => Answer(advisoryId, "GHSA-6q48-6c7w-9gw2 critical vulnerability\n");
    }
}
