using System.Net;
using Corfedo.Client;
using Corfedo.Client.Authentication;
using Corfedo.Client.Models;
using Corfedo.Cli.Profiles;
using Corfedo.Cli.Authentication;

namespace Corfedo.Cli.Tests;

internal static class TestData
{
    internal static readonly DpopKeyReference DpopKey = new() { Tag = DpopKeyReference.Prefix + new string('a', 64), Kind = "softwareKeychain" };
    internal static CliProfile HumanProfile => new() { Name = "human", Kind = "human", ApiBaseUri = Binding.ApiBaseUri, Binding = Binding, DpopKey = DpopKey };
    internal static readonly ConnectionBinding Binding = new()
    {
        ApiBaseUri = new("https://acme.corfedo.example/"), Issuer = "https://acme.corfedo.example/",
        Resource = "https://acme.corfedo.example/api", ClientId = "cli-test",
        TenantId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        ActorId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ClientConnectionId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    };
    internal static readonly ApiKeyIdentity ApiKey = new() { ClientId = Binding.ClientId, Resource = Binding.Resource,
        TenantId = Binding.TenantId, ActorId = Binding.ActorId, ClientConnectionId = Binding.ClientConnectionId };
    internal static ConnectionInfo Connection => new() { ClientId = Binding.ClientId, Resource = Binding.Resource,
        TenantId = Binding.TenantId, ActorId = Binding.ActorId, ClientConnectionId = Binding.ClientConnectionId,
        Kind = "apiKey", ActorKind = "User", DpopBound = true,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), Permissions = new() { Repository = [], Tenant = [] }, RepositorySelection = new() { Mode = ConnectionSelectionMode.All, Count = 0 } };
    internal const string Repository = "github.com/corfedo/corfedo-cli";
    internal const string Revision = "0123456789abcdef0123456789abcdef01234567";

    // The SDK raises client failures only from its transport; tests construct them through the internal constructor.
    // Parameters are matched by name; those not given keep their defaults.
    internal static CorfedoClientException ClientFailure(CorfedoFailure failure, string operation, HttpStatusCode? status = null,
        string? serverCode = null, IReadOnlyList<string>? candidates = null, string? scope = null, ApiSpendingLimit? spendingLimit = null)
    {
        var constructor = typeof(CorfedoClientException).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single();
        var given = new Dictionary<string, object?>
        {
            ["failure"] = failure, ["operationId"] = operation, ["statusCode"] = status, ["serverCode"] = serverCode,
            ["candidates"] = candidates, ["scope"] = scope, ["spendingLimit"] = spendingLimit
        };
        return (CorfedoClientException)constructor.Invoke([.. constructor.GetParameters().Select(parameter =>
            given.TryGetValue(parameter.Name!, out var value) ? value : parameter.DefaultValue)]);
    }
}
