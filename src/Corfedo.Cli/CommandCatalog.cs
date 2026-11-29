namespace Corfedo.Cli;

internal static class CommandCatalog
{
    internal static readonly string[] Implemented =
    [
        "version", "update", "capabilities", "schema", "profile list", "profile show", "profile use", "profile remove",
        "auth login", "auth configure-api-key", "auth status", "auth logout", "auth disconnect", "connection show", "repositories list",
        "scope lookup", "search", "read", "tree", "outline", "symbols", "chunks",
        "completions", "ask", "conversations list", "conversations show", "conversations delete",
        "contexts list", "contexts show", "contexts create", "contexts change", "contexts delete",
        "dependencies", "packages complete", "packages usage", "packages uses",
        "security findings", "security finding", "security package", "security advisories", "security advisory"
    ];

    internal static readonly IReadOnlyDictionary<string, string> RequestModels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["scope lookup"] = "LookupScopeNames",
        ["search"] = "SearchCode",
        ["read"] = "ReadCodeFile",
        ["tree"] = "ListCodeTree",
        ["outline"] = "ListCodeSymbols",
        ["symbols"] = "LookupCodeSymbols",
        ["chunks"] = "ReadCodeChunks",
        ["completions"] = "CompleteCode",
        ["dependencies"] = "ListDependencies",
        ["packages complete"] = "CompletePackages",
        ["packages usage"] = "GetPackageUsage",
        ["packages uses"] = "ListPackageUses",
        ["security findings"] = "ListSecurityFindings",
        ["security finding"] = "GetSecurityFinding",
        ["security package"] = "ListPackageFindings",
        ["security advisories"] = "ListAdvisories"
    };
}
