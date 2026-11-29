using Corfedo.Client;
using Corfedo.Client.Models;
using Corfedo.Client.Pagination;
using Corfedo.Cli.Composition;
using Corfedo.Cli.Profiles;

namespace Corfedo.Cli.Dependencies;

/// <summary>The dependency, package and security reads the commands use, over the SDK's <see cref="CorfedoClient.Dependencies"/>,
/// <see cref="CorfedoClient.Packages"/> and <see cref="CorfedoClient.Security"/> operations.</summary>
internal interface IDependencyClient
{
    Task<DependencyPage> ListDependenciesAsync(ListDependencies request, CancellationToken ct);
    Task<DependencyText> ListDependenciesTextAsync(ListDependencies request, CancellationToken ct);
    IAsyncEnumerable<DependencyPage> DependencyPagesAsync(ListDependencies request, PageTraversalOptions options);
    Task<PackageCompletions> CompletePackagesAsync(CompletePackages request, CancellationToken ct);
    Task<string> CompletePackagesTextAsync(CompletePackages request, CancellationToken ct);
    Task<PackageUsage> GetPackageUsageAsync(GetPackageUsage request, CancellationToken ct);
    Task<PackageUsePage> ListPackageUsesAsync(ListPackageUses request, CancellationToken ct);
    Task<string> ListPackageUsesTextAsync(ListPackageUses request, CancellationToken ct);
    IAsyncEnumerable<PackageUsePage> PackageUsePagesAsync(ListPackageUses request, PageTraversalOptions options);
    Task<SecurityFindingPage> ListFindingsAsync(ListSecurityFindings request, CancellationToken ct);
    Task<string> ListFindingsTextAsync(ListSecurityFindings request, CancellationToken ct);
    IAsyncEnumerable<SecurityFindingPage> FindingPagesAsync(ListSecurityFindings request, PageTraversalOptions options);
    Task<SecurityFindingDetail> GetFindingAsync(GetSecurityFinding request, CancellationToken ct);
    Task<SecurityFindingText> GetFindingTextAsync(GetSecurityFinding request, CancellationToken ct);
    Task<PackageFindings> ListPackageFindingsAsync(ListPackageFindings request, CancellationToken ct);
    Task<AdvisoryPage> ListAdvisoriesAsync(ListAdvisories request, CancellationToken ct);
    Task<string> ListAdvisoriesTextAsync(ListAdvisories request, CancellationToken ct);
    IAsyncEnumerable<AdvisoryPage> AdvisoryPagesAsync(ListAdvisories request, PageTraversalOptions options);
    Task<Advisory> GetAdvisoryAsync(string advisoryId, CancellationToken ct);
    Task<string> GetAdvisoryTextAsync(string advisoryId, CancellationToken ct);
}

/// <summary>Opens the dependency and security reads of a profile's verified connection.</summary>
internal delegate Task<DependencySession> DependencyOpener(CliProfile profile, CorfedoClientOptions options, CancellationToken ct);

internal sealed class DependencySession(IDependencyClient client, IAsyncDisposable? owner = null) : IAsyncDisposable
{
    internal IDependencyClient Client { get; } = client;
    public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static async Task<DependencySession> OpenAsync(CliProfile profile, ProfileStore profiles, CorfedoClientOptions options, CancellationToken ct)
    {
        var held = await ClientFactory.OpenAsync(profile, profiles, options, ct).ConfigureAwait(false);
        return new(new SdkDependencyClient(held.Client), held);
    }
}

internal sealed class SdkDependencyClient(CorfedoClient client) : IDependencyClient
{
    public Task<DependencyPage> ListDependenciesAsync(ListDependencies request, CancellationToken ct) => client.Dependencies.ListAsync(request, ct);
    public Task<DependencyText> ListDependenciesTextAsync(ListDependencies request, CancellationToken ct) => client.Dependencies.ListTextAsync(request, ct);
    public IAsyncEnumerable<DependencyPage> DependencyPagesAsync(ListDependencies request, PageTraversalOptions options) => client.Pages.DependenciesAsync(request, options);
    public Task<PackageCompletions> CompletePackagesAsync(CompletePackages request, CancellationToken ct) => client.Packages.CompleteAsync(request, ct);
    public Task<string> CompletePackagesTextAsync(CompletePackages request, CancellationToken ct) => client.Packages.CompleteTextAsync(request, ct);
    public Task<PackageUsage> GetPackageUsageAsync(GetPackageUsage request, CancellationToken ct) => client.Packages.GetUsageAsync(request, ct);
    public Task<PackageUsePage> ListPackageUsesAsync(ListPackageUses request, CancellationToken ct) => client.Packages.ListUsesAsync(request, ct);
    public Task<string> ListPackageUsesTextAsync(ListPackageUses request, CancellationToken ct) => client.Packages.ListUsesTextAsync(request, ct);
    public IAsyncEnumerable<PackageUsePage> PackageUsePagesAsync(ListPackageUses request, PageTraversalOptions options) =>
        client.Pages.PackageUsesAsync(request, options);
    public Task<SecurityFindingPage> ListFindingsAsync(ListSecurityFindings request, CancellationToken ct) => client.Security.ListFindingsAsync(request, ct);
    public Task<string> ListFindingsTextAsync(ListSecurityFindings request, CancellationToken ct) => client.Security.ListFindingsTextAsync(request, ct);
    public IAsyncEnumerable<SecurityFindingPage> FindingPagesAsync(ListSecurityFindings request, PageTraversalOptions options) =>
        client.Pages.SecurityFindingsAsync(request, options);
    public Task<SecurityFindingDetail> GetFindingAsync(GetSecurityFinding request, CancellationToken ct) => client.Security.GetFindingAsync(request, ct);
    public Task<SecurityFindingText> GetFindingTextAsync(GetSecurityFinding request, CancellationToken ct) => client.Security.GetFindingTextAsync(request, ct);
    public Task<PackageFindings> ListPackageFindingsAsync(ListPackageFindings request, CancellationToken ct) => client.Security.ListPackageFindingsAsync(request, ct);
    public Task<AdvisoryPage> ListAdvisoriesAsync(ListAdvisories request, CancellationToken ct) => client.Security.ListAdvisoriesAsync(request, ct);
    public Task<string> ListAdvisoriesTextAsync(ListAdvisories request, CancellationToken ct) => client.Security.ListAdvisoriesTextAsync(request, ct);
    public IAsyncEnumerable<AdvisoryPage> AdvisoryPagesAsync(ListAdvisories request, PageTraversalOptions options) => client.Pages.AdvisoriesAsync(request, options);
    public Task<Advisory> GetAdvisoryAsync(string advisoryId, CancellationToken ct) => client.Security.GetAdvisoryAsync(advisoryId, ct);
    public Task<string> GetAdvisoryTextAsync(string advisoryId, CancellationToken ct) => client.Security.GetAdvisoryTextAsync(advisoryId, ct);
}
