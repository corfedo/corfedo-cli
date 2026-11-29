using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text;
using Corfedo.Client.Models;
using Corfedo.Client.Pagination;
using Corfedo.Client.Serialization;
using Corfedo.Cli.Commands;
using Corfedo.Cli.Input;
using Corfedo.Cli.Output;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Dependencies;

/// <summary>
/// <c>corfedo dependencies</c>, <c>corfedo packages complete|usage|uses</c> and
/// <c>corfedo security findings|finding|package|advisories|advisory</c>: the dependency and security reads. Text output is the record
/// text the read tools return, sent by the server; package usage and a package's findings, which have no text form, are written here.
/// JSON output carries the API models. A repository's dependency list and a finding exit by their coverage state.
/// </summary>
internal static class DependencyCommands
{
    internal static void Register(RootCommand root, CliOutput output, ProfileStore profiles, Option<string?> selectedProfile, Option<int> timeout,
        Option<bool> allowPartial, Option<string> format, Stream stdin, CancellationToken userCancellation, CancellationToken deadlineCancellation,
        DependencyOpener open)
    {
        var repository = Repository();
        var query = new Option<string?>("--query") { Description = "Text to match in package names." };
        var ecosystem = Ecosystem();
        var package = new Option<string?>("--package") { Description = "Exact package name; needs --ecosystem." };
        var version = new Option<string?>("--version") { Description = "Exact version or requirement text; needs --package." };
        var directness = new Option<string?>("--directness") { Description = "direct, transitive or unknown." };
        var vulnerable = new Option<bool>("--vulnerable") { Description = "Only packages with unresolved findings. Needs security access." };
        var limit = Limit(100); var cursor = Cursor();
        Add(root, "dependencies", "dependencies", "List a repository's packages.",
            [repository, query, ecosystem, package, version, directness, vulnerable, limit, cursor],
            parsed => parsed.GetValue(repository) is { } name ? Valid(Limited(new ListDependencies
            {
                Repository = name, Query = parsed.GetValue(query), Ecosystem = Optional(parsed.GetValue(ecosystem)), Package = parsed.GetValue(package),
                Version = parsed.GetValue(version), Directness = Optional<DependencyDirectness>(parsed.GetValue(directness)),
                Vulnerable = parsed.GetValue(vulnerable), Cursor = parsed.GetValue(cursor)
            }, parsed.GetValue(limit)), CorfedoWire.Serialize) : null,
            CorfedoWire.ParseListDependencies, (client, request, ct) => client.ListDependenciesAsync(request, ct), CorfedoWire.Serialize,
            page => ResultPolicy.Dependencies(page.State, page.NextCursor),
            readText: async (client, request, ct) =>
            {
                var text = await client.ListDependenciesTextAsync(request, ct).ConfigureAwait(false);
                return (text.Text, ResultPolicy.Dependencies(text.State));
            },
            pages: (client, request, bounds) => client.DependencyPagesAsync(request, bounds), initial: request => request.Cursor);

        var packages = Group(root, "packages", "Find packages and where they are used.");
        var prefix = new Argument<string?>("prefix") { Arity = ArgumentArity.ZeroOrOne, Description = "Start of a package name." };
        var completeEcosystem = Ecosystem();
        var completeName = new Option<string?>("--name") { Description = "A package name, to list its versions; needs --ecosystem." };
        var versionPrefix = new Option<string?>("--version-prefix") { Description = "Start of the versions to list, with --name." };
        var completeLimit = Limit(20);
        Add(packages, "complete", "packages complete", "Complete package names, or an ecosystem's most used packages.",
            [prefix, completeEcosystem, completeName, versionPrefix, completeLimit],
            // A name lists that package's versions, every version without --version-prefix.
            parsed => parsed.GetValue(prefix) is not null || parsed.GetValue(completeEcosystem) is not null ? Valid(Limited(new CompletePackages
            {
                Prefix = parsed.GetValue(prefix), Ecosystem = Optional(parsed.GetValue(completeEcosystem)), Name = parsed.GetValue(completeName),
                VersionPrefix = parsed.GetValue(versionPrefix) ?? (parsed.GetValue(completeName) is null ? null : "")
            }, parsed.GetValue(completeLimit)), CorfedoWire.Serialize) : null,
            CorfedoWire.ParseCompletePackages, (client, request, ct) => client.CompletePackagesAsync(request, ct), CorfedoWire.Serialize,
            _ => new("complete", 0), readText: Text<CompletePackages>((client, request, ct) => client.CompletePackagesTextAsync(request, ct)));

        var usagePackage = Package();
        Add(packages, "usage", "packages usage", "Show how many repositories use a package, per version.", [usagePackage],
            parsed => parsed.GetValue(usagePackage) is { } value && ParsePackage(value) is var (system, name)
                ? Valid(new GetPackageUsage { Ecosystem = system, Name = name }, CorfedoWire.Serialize) : null,
            CorfedoWire.ParseGetPackageUsage, (client, request, ct) => client.GetPackageUsageAsync(request, ct), CorfedoWire.Serialize,
            _ => new("complete", 0), write: Usage);

        var usesPackage = Package();
        var origin = new Option<string?>("--origin") { Description = "installed, declared or action; with --version, one version's uses." };
        var usesVersion = new Option<string?>("--version") { Description = "The version, requirement or tag, with --origin." };
        var usesLimit = Limit(100); var usesCursor = Cursor();
        var revision = new Option<string?>("--revision") { Description = "The usage revision a previous page reported." };
        Add(packages, "uses", "packages uses", "List the repositories that use a package, and where.",
            [usesPackage, origin, usesVersion, revision, usesLimit, usesCursor],
            parsed => parsed.GetValue(usesPackage) is { } value && ParsePackage(value) is var (system, name) ? Valid(Limited(new ListPackageUses
            {
                Ecosystem = system, Name = name, Origin = Optional<PackageOrigin>(parsed.GetValue(origin)), Version = parsed.GetValue(usesVersion),
                Revision = parsed.GetValue(revision), Cursor = parsed.GetValue(usesCursor)
            }, parsed.GetValue(usesLimit)), CorfedoWire.Serialize) : null,
            CorfedoWire.ParseListPackageUses, (client, request, ct) => client.ListPackageUsesAsync(request, ct), CorfedoWire.Serialize,
            page => ResultPolicy.Cursor(page.NextCursor),
            readText: Text<ListPackageUses>((client, request, ct) => client.ListPackageUsesTextAsync(request, ct)),
            pages: (client, request, bounds) => client.PackageUsePagesAsync(request, bounds), initial: request => request.Cursor);

        var security = Group(root, "security", "List security findings and advisories, and open one.");
        var findingRepository = new Option<string?>("--repo") { Description = "Only this repository's findings." };
        var states = new Option<string[]>("--state") { Description = "open, uncertain, dismissed or resolved; repeatable. Default all." };
        var severities = Severities();
        var classifications = new Option<string[]>("--classification") { Description = "vulnerability, malware or withdrawn; repeatable." };
        var findingEcosystem = Ecosystem();
        var findingPackage = new Option<string?>("--package") { Description = "Exact package name." };
        var advisory = new Option<string?>("--advisory") { Description = "An advisory ID or alias." };
        var findingQuery = new Option<string?>("--query") { Description = "Text to match in advisory IDs, titles and package names." };
        var findingVersion = new Option<string?>("--version") { Description = "Exact matched version, with --package." };
        var sort = new Option<string?>("--sort") { Description = "severity (default), newest or repository." };
        var findingLimit = Limit(100); var findingCursor = Cursor();
        Add(security, "findings", "security findings", "List security findings in your repositories.",
            [findingRepository, states, severities, classifications, findingEcosystem, findingPackage, advisory, findingQuery, findingVersion, sort,
                findingLimit, findingCursor],
            parsed => Valid(Limited(new ListSecurityFindings
            {
                Repository = parsed.GetValue(findingRepository), States = Values<SecurityFindingState>(parsed.GetValue(states)),
                Severities = Values<SecuritySeverity>(parsed.GetValue(severities)),
                Classifications = Values<SecurityClassification>(parsed.GetValue(classifications)),
                Ecosystem = Optional(parsed.GetValue(findingEcosystem)), Package = parsed.GetValue(findingPackage), Advisory = parsed.GetValue(advisory),
                Query = parsed.GetValue(findingQuery), Version = parsed.GetValue(findingVersion),
                Sort = Optional<SecurityFindingSort>(parsed.GetValue(sort)) ?? SecurityFindingSort.Severity, Cursor = parsed.GetValue(findingCursor)
            }, parsed.GetValue(findingLimit)), CorfedoWire.Serialize),
            CorfedoWire.ParseListSecurityFindings, (client, request, ct) => client.ListFindingsAsync(request, ct), CorfedoWire.Serialize,
            page => ResultPolicy.Cursor(page.NextCursor),
            readText: Text<ListSecurityFindings>((client, request, ct) => client.ListFindingsTextAsync(request, ct)),
            pages: (client, request, bounds) => client.FindingPagesAsync(request, bounds), initial: request => request.Cursor);

        var findingIn = Repository();
        var findingId = new Argument<string?>("finding-id") { Arity = ArgumentArity.ZeroOrOne, Description = "The finding's number in its repository." };
        Add(security, "finding", "security finding", "Show a finding with its evidence.", [findingIn, findingId],
            parsed => parsed.GetValue(findingIn) is { } name && parsed.GetValue(findingId) is { } id
                ? Valid(new GetSecurityFinding { Repository = name, FindingId = id }, CorfedoWire.Serialize) : null,
            CorfedoWire.ParseGetSecurityFinding, (client, request, ct) => client.GetFindingAsync(request, ct), CorfedoWire.Serialize,
            detail => ResultPolicy.SecurityCoverage(detail.CoverageState),
            readText: async (client, request, ct) =>
            {
                var text = await client.GetFindingTextAsync(request, ct).ConfigureAwait(false);
                return (text.Text, ResultPolicy.SecurityCoverage(text.CoverageState));
            });

        var findingsPackage = Package();
        Add(security, "package", "security package", "Show a package's findings per version.", [findingsPackage],
            parsed => parsed.GetValue(findingsPackage) is { } value && ParsePackage(value) is var (system, name)
                ? Valid(new ListPackageFindings { Ecosystem = system, Name = name }, CorfedoWire.Serialize) : null,
            CorfedoWire.ParseListPackageFindings, (client, request, ct) => client.ListPackageFindingsAsync(request, ct), CorfedoWire.Serialize,
            _ => new("complete", 0), write: PackageFindings);

        var advisoryQuery = new Option<string?>("--query") { Description = "An advisory ID, alias prefix or title words." };
        var advisorySeverities = Severities();
        var affected = new Option<bool>("--affected") { Description = "Only advisories with findings in your repositories." };
        var advisoryEcosystem = Ecosystem();
        var advisoryPackage = new Option<string?>("--package") { Description = "Exact package name; needs --ecosystem." };
        var advisoryLimit = Limit(100); var advisoryCursor = Cursor();
        Add(security, "advisories", "security advisories", "Search security advisories.",
            [advisoryQuery, advisorySeverities, affected, advisoryEcosystem, advisoryPackage, advisoryLimit, advisoryCursor],
            parsed => Valid(Limited(new ListAdvisories
            {
                Query = parsed.GetValue(advisoryQuery), Severities = Values<SecuritySeverity>(parsed.GetValue(advisorySeverities)),
                AffectedOnly = parsed.GetValue(affected), Ecosystem = Optional(parsed.GetValue(advisoryEcosystem)), Package = parsed.GetValue(advisoryPackage),
                Cursor = parsed.GetValue(advisoryCursor)
            }, parsed.GetValue(advisoryLimit)), CorfedoWire.Serialize),
            CorfedoWire.ParseListAdvisories, (client, request, ct) => client.ListAdvisoriesAsync(request, ct), CorfedoWire.Serialize,
            page => ResultPolicy.Cursor(page.NextCursor),
            readText: Text<ListAdvisories>((client, request, ct) => client.ListAdvisoriesTextAsync(request, ct)),
            pages: (client, request, bounds) => client.AdvisoryPagesAsync(request, bounds), initial: request => request.Cursor);

        var show = new Command("advisory", "Show an advisory.");
        var advisoryId = new Argument<string>("advisory-id") { Description = "Advisory ID or alias, for example GHSA-6q48-6c7w-9gw2 or CVE-2026-1234." };
        show.Arguments.Add(advisoryId);
        show.SetAction(async (parsed, ct) =>
        {
            var id = parsed.GetRequiredValue(advisoryId);
            await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
            if (parsed.GetValue(format) == "text")
                return await WriteTextAsync("security advisory", await session.Client.GetAdvisoryTextAsync(id, ct).ConfigureAwait(false),
                    new("complete", 0), false, ct).ConfigureAwait(false);
            var result = await session.Client.GetAdvisoryAsync(id, ct).ConfigureAwait(false);
            return await ReadCommands.PresentAsync("security advisory", result, CorfedoWire.Serialize, new("complete", 0), output, false, ct).ConfigureAwait(false);
        });
        security.Subcommands.Add(show);

        // Each command builds its request from its arguments or reads the whole request with --request. Text output is the server's
        // text form, or the command's own writer for a read without one.
        void Add<TRequest, TResult>(Command parent, string name, string fullName, string description, Symbol[] inputs,
            Func<ParseResult, TRequest?> build, Func<ReadOnlyMemory<byte>, TRequest> parse,
            Func<IDependencyClient, TRequest, CancellationToken, Task<TResult>> read, Func<TResult, byte[]> serialize, Func<TResult, ResultPolicy> classify,
            Func<IDependencyClient, TRequest, CancellationToken, Task<(string Text, ResultPolicy Policy)>>? readText = null,
            Action<TextWriter, TRequest, TResult>? write = null,
            Func<IDependencyClient, TRequest, PageTraversalOptions, IAsyncEnumerable<TResult>>? pages = null, Func<TRequest, string?>? initial = null)
            where TRequest : class
        {
            var command = new Command(name, description);
            var request = new Option<string?>("--request") { Description = "UTF-8 request file with the complete API request, or '-' for standard input." };
            var all = new Option<bool>("--all") { Description = "Read every page. Needs --format jsonl." };
            var maximumPages = new Option<int>("--max-pages") { DefaultValueFactory = _ => 20 };
            foreach (var input in inputs)
                if (input is Argument argument) command.Arguments.Add(argument); else command.Options.Add((Option)input);
            command.Options.Add(request);
            if (pages is not null) { command.Options.Add(all); command.Options.Add(maximumPages); }
            command.SetAction(async (parsed, ct) =>
            {
                var file = parsed.GetValue(request);
                var given = inputs.Any(input => parsed.GetResult(input) is { } result
                    && (result is ArgumentResult argument ? argument.Tokens.Count > 0 : result is OptionResult { Implicit: false }));
                // A request file carries the whole request; arguments apply only without it.
                if (file is not null && given) throw new CliException("request_excludes_arguments", 2);
                var traversing = pages is not null && parsed.GetValue(all);
                if (pages is not null) ReadCommands.ValidatePagination(traversing, parsed.GetValue(maximumPages), parsed.GetValue(format)!);
                var model = file is not null ? parse(await RequestInput.ReadAsync(file, stdin, ct).ConfigureAwait(false))
                    : build(parsed) ?? throw new CliException("request_or_arguments_required", 2);
                var partial = parsed.GetValue(allowPartial);
                await using var session = await OpenAsync(parsed, ct).ConfigureAwait(false);
                if (traversing)
                    return await PageOutput.WriteAsync(fullName, pages!(session.Client, model,
                        new() { MaximumPages = parsed.GetValue(maximumPages), Timeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }),
                        serialize, classify, initial!(model), output, partial, ct, userCancellation, deadlineCancellation).ConfigureAwait(false);
                if (parsed.GetValue(format) == "text" && readText is not null)
                {
                    var (text, policy) = await readText(session.Client, model, ct).ConfigureAwait(false);
                    return await WriteTextAsync(fullName, text, policy, partial, ct).ConfigureAwait(false);
                }
                var result = await read(session.Client, model, ct).ConfigureAwait(false);
                if (parsed.GetValue(format) == "text")
                {
                    var policy = classify(result);
                    return await output.WriteAsync(fullName, null, ct, exitCode: Exit(policy, partial), outcome: policy.Outcome,
                        text: writer => write!(writer, model, result)).ConfigureAwait(false);
                }
                return await ReadCommands.PresentAsync(fullName, result, serialize, classify(result), output, partial, ct).ConfigureAwait(false);
            });
            parent.Subcommands.Add(command);
        }

        Task<int> WriteTextAsync(string command, string text, ResultPolicy policy, bool partial, CancellationToken ct) =>
            output.WriteAsync(command, null, ct, exitCode: Exit(policy, partial), outcome: policy.Outcome, text: writer =>
            {
                writer.Write(TextPresentation.Safe(text));
                if (!text.EndsWith('\n')) writer.WriteLine();
            });

        async Task<DependencySession> OpenAsync(ParseResult parsed, CancellationToken ct)
        {
            var profile = await profiles.ResolveAsync(parsed.GetValue(selectedProfile), ct).ConfigureAwait(false);
            return await open(profile, new() { RequestTimeout = TimeSpan.FromSeconds(parsed.GetValue(timeout)) }, ct).ConfigureAwait(false);
        }
    }

    private static int Exit(ResultPolicy policy, bool partial) => partial && policy.ExitCode == 7 ? 0 : policy.ExitCode;

    private static Func<IDependencyClient, T, CancellationToken, Task<(string, ResultPolicy)>> Text<T>(
        Func<IDependencyClient, T, CancellationToken, Task<string>> read) =>
        async (client, request, ct) => (await read(client, request, ct).ConfigureAwait(false), new ResultPolicy("complete", 0));

    private static Command Group(RootCommand root, string name, string description)
    {
        var command = new Command(name, description);
        root.Subcommands.Add(command);
        return command;
    }

    private static Argument<string?> Repository() => new("repo")
    { Arity = ArgumentArity.ZeroOrOne, Description = "Repository name: canonical (github.com/owner/name) or a unique current name (owner/name)." };
    private static Argument<string?> Package() => new("package")
    { Arity = ArgumentArity.ZeroOrOne, Description = "ECOSYSTEM/NAME, for example npm/react, pypi/certifi or github-actions/actions/checkout." };
    private static Option<string?> Ecosystem() => new("--ecosystem")
    { Description = "npm, cargo, pypi, maven, nuget, go, rubygems, packagist, pub, hex, hackage, swift, vcpkg, conan, docker, gradle, terraform, github-actions or pulumi." };
    private static Option<string[]> Severities() => new("--severity")
    { Description = "critical, high, medium, low, none, not-calculated or unknown; repeatable." };
    private static Option<int?> Limit(int maximum) => new("--limit") { Description = $"Results per page, 1–{maximum}." };
    private static Option<string?> Cursor() => new("--cursor") { Description = "Continue from the cursor a previous page returned." };

    // Serialization applies the SDK's request validation before any profile or network use.
    private static T Valid<T>(T request, Func<T, byte[]> serialize) { serialize(request); return request; }

    private static T Limited<T>(T request, int? limit) where T : class
    {
        if (limit is not { } value) return request;
        switch (request)
        {
            case ListDependencies x: x.Limit = value; break;
            case CompletePackages x: x.Limit = value; break;
            case ListPackageUses x: x.Limit = value; break;
            case ListSecurityFindings x: x.Limit = value; break;
            case ListAdvisories x: x.Limit = value; break;
        }
        return request;
    }

    /// <summary>A package as ECOSYSTEM/NAME. The name may contain slashes, as Go modules and scoped npm packages do.</summary>
    internal static (DependencyEcosystem Ecosystem, string Name) ParsePackage(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1) throw new CliException("invalid_package", 2);
        return (ParseEcosystem(value[..slash]), value[(slash + 1)..]);
    }

    private static DependencyEcosystem? Optional(string? ecosystem) => ecosystem is null ? null : ParseEcosystem(ecosystem);

    // Ecosystems are written as the server's package text writes them: the lowercase label, and github-actions.
    internal static DependencyEcosystem ParseEcosystem(string value) => value.Equals("github-actions", StringComparison.OrdinalIgnoreCase)
        ? DependencyEcosystem.GithubActions : Parse<DependencyEcosystem>(value, "invalid_ecosystem");

    internal static string Token(DependencyEcosystem ecosystem) =>
        ecosystem == DependencyEcosystem.GithubActions ? "github-actions" : ecosystem.ToString().ToLowerInvariant();
    private static string Token(Open<DependencyEcosystem> ecosystem) =>
        ecosystem.Known is { } known ? Token(known) : TextPresentation.Safe(ecosystem.Label);

    private static T? Optional<T>(string? value) where T : struct, Enum => value is null ? null : Parse<T>(value, "invalid_option_value");
    private static T[] Values<T>(string[]? values) where T : struct, Enum => (values ?? []).Select(x => Parse<T>(x, "invalid_option_value")).ToArray();

    // Labels as the help lists them; dashes separate words, as in not-calculated.
    private static T Parse<T>(string value, string error) where T : struct, Enum
    {
        var label = value.Replace("-", "");
        return label.Length > 0 && label.All(char.IsAsciiLetter) && Enum.TryParse<T>(label, ignoreCase: true, out var parsed)
            ? parsed : throw new CliException(error, 2);
    }

    // The label in words, known or not: notIndexed is not indexed.
    private static string Words<T>(Open<T> value) where T : struct, Enum
    {
        var text = new StringBuilder();
        foreach (var character in value.Label)
        {
            if (char.IsUpper(character) && text.Length > 0) text.Append(' ');
            text.Append(char.ToLowerInvariant(character));
        }
        return TextPresentation.Safe(text.ToString());
    }

    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count.ToString(CultureInfo.InvariantCulture)} {many}";

    // The use count and the analysis coverage are separate lines, so the count is not read as coverage.
    private static void Usage(TextWriter writer, GetPackageUsage request, PackageUsage usage)
    {
        writer.WriteLine($"{Token(request.Ecosystem)}/{TextPresentation.Safe(usage.CanonicalName)} used by "
            + Count(usage.UsingRepositories, "repository", "repositories"));
        Coverage(writer, usage.Coverage);
        foreach (var version in usage.Versions)
            writer.WriteLine($"{TextPresentation.Safe(version.Version)}\t{Words(version.Origin)}\t{Count(version.Repositories, "repository", "repositories")}\t"
                + $"{version.Direct} direct\t{version.Transitive} transitive" + (version.Unknown > 0 ? $"\t{version.Unknown} unknown" : ""));
        if (usage.DeclaredOnlyRepositories > 0)
            writer.WriteLine(Count(usage.DeclaredOnlyRepositories, "repository declares", "repositories declare") + " the package without an installed version");
        if (!usage.AdvisoriesSupported) writer.WriteLine("Security advisories are not available for this ecosystem.");
    }

    /// <summary>
    /// The analysed repositories, the ones not analysed by state, the files that may hide a use and the ecosystems whose transitive uses
    /// are never recorded, in the server's text wording: <c>analysed: 480 of 489 repositories</c>, <c>not analysed: 4 failed, 5 not indexed</c>,
    /// <c>may hide uses: npm 7 files not parsed in 3 repositories, 59 manifests without lockfile in 21 repositories</c>,
    /// <c>transitive uses not recorded: maven has no lockfile</c>.
    /// </summary>
    private static void Coverage(TextWriter writer, DependencyCoverage coverage)
    {
        writer.WriteLine($"analysed: {coverage.Analysed.ToString(CultureInfo.InvariantCulture)} of "
            + Count(coverage.Analysed + coverage.NotAnalysed.Sum(x => x.Repositories), "repository", "repositories"));
        if (coverage.NotAnalysed.Where(x => x.Repositories > 0).ToArray() is { Length: > 0 } notAnalysed)
            writer.WriteLine("not analysed: " + string.Join(", ", notAnalysed.Select(x => $"{x.Repositories.ToString(CultureInfo.InvariantCulture)} {Words(x.State)}")));
        if (coverage.Gaps.Count > 0)
            writer.WriteLine("may hide uses: " + string.Join("; ", coverage.Gaps.GroupBy(x => x.Ecosystem).Select(g => Token(g.Key) + " " + string.Join(", ",
                g.Select(x => $"{x.Files.ToString(CultureInfo.InvariantCulture)} {GapWords(x.Kind)} in {Count(x.Repositories, "repository", "repositories")}")))));
        foreach (var ecosystem in coverage.TransitiveNotRecorded)
            writer.WriteLine($"transitive uses not recorded: {Token(ecosystem)} has no lockfile");
    }

    private static string GapWords(Open<DependencyCoverageGap> gap) => gap.Known switch
    {
        DependencyCoverageGap.FilesNotParsed => "files not parsed",
        DependencyCoverageGap.ManifestsWithoutLockfile => "manifests without lockfile",
        null => Words(gap),
        _ => "manifests no lockfile names"
    };

    private static void PackageFindings(TextWriter writer, ListPackageFindings request, PackageFindings findings)
    {
        if (findings.Versions.Count == 0) writer.WriteLine($"No findings for {Token(request.Ecosystem)}/{TextPresentation.Safe(request.Name)}.");
        foreach (var version in findings.Versions)
        {
            writer.WriteLine($"{TextPresentation.Safe(version.Version)}\t{Words(version.Origin)}\t{version.Open} open\t{version.Uncertain} uncertain\t"
                + $"{version.Dismissed} dismissed\t{version.Resolved} resolved\tin {Count(version.Repositories, "repository", "repositories")}");
            foreach (var advisory in version.Advisories)
            {
                writer.WriteLine($"  {TextPresentation.Safe(advisory.Advisory.AdvisoryId)}\t{Words(advisory.Advisory.Severity)}\t{advisory.Open} open"
                    + (advisory.FixedVersions.Count > 0 ? "\tfixed " + TextPresentation.Safe(string.Join(", ", advisory.FixedVersions)) : ""));
                if (advisory.Advisory.Title is { } title) writer.WriteLine("    " + TextPresentation.Safe(title));
            }
        }
    }
}
