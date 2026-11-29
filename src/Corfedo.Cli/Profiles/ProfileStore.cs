using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Client.Authentication;
using Corfedo.Client.Models;
using Corfedo.Cli.Authentication;

namespace Corfedo.Cli.Profiles;

internal sealed record CliProfile
{
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required Uri ApiBaseUri { get; init; }
    public ConnectionBinding? Binding { get; init; }
    public DpopKeyReference? DpopKey { get; init; }
    public string? KeyFile { get; init; }
    public ApiKeyIdentity? ApiKey { get; init; }
    /// <summary>The conversation <c>ask --continue</c> continues: the last one <c>ask</c> used with this profile.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LastConversationId { get; init; }
}

internal sealed record ApiKeyIdentity
{
    public required string ClientId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid ClientConnectionId { get; init; }
    public required string Resource { get; init; }

    internal static ApiKeyIdentity From(ConnectionInfo info) => new() { ClientId = info.ClientId, TenantId = info.TenantId,
        ActorId = info.ActorId, ClientConnectionId = info.ClientConnectionId, Resource = info.Resource };
    internal bool Matches(ConnectionInfo info) => ClientId == info.ClientId && TenantId == info.TenantId && ActorId == info.ActorId
        && ClientConnectionId == info.ClientConnectionId && Resource == info.Resource && info.Kind == "apiKey" && info.DpopBound;
}

internal sealed record ProfileConfig
{
    public string? DefaultProfile { get; set; }
    public List<CliProfile> Profiles { get; init; } = [];
}

internal sealed class ProfileStore(string? directory)
{
    private readonly Lazy<string> location = new(() =>
    {
        var path = directory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(path)) throw new CliException("profile_store_unavailable", 9);
        return directory is null ? Path.Combine(path, "corfedo") : Path.GetFullPath(path);
    });
    internal string DirectoryPath => location.Value;
    internal static ProfileStore UserDefault() => new(null);

    internal async Task<ProfileConfig> ReadAsync(CancellationToken ct)
    {
        var path = Path.Combine(DirectoryPath, "profiles.json");
        if (!File.Exists(path)) return new();
        RejectLinks(path);
        if (!OperatingSystem.IsWindows())
        {
            var writable = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
            if ((File.GetUnixFileMode(DirectoryPath) & writable) != 0 || (File.GetUnixFileMode(path) & writable) != 0)
                throw new CliException("profile_store_unavailable", 9);
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 256 * 1024) throw new CliException("invalid_profile_config", 9);
        ProfileConfig config;
        try { config = await JsonSerializer.DeserializeAsync(stream, ProfileJson.Default.ProfileConfig, ct).ConfigureAwait(false)
            ?? throw new CliException("invalid_profile_config", 9); }
        catch (JsonException) { throw new CliException("invalid_profile_config", 9); }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in config.Profiles)
        {
            if (profile is null || profile.Name is null || profile.ApiBaseUri is not { IsAbsoluteUri: true, Scheme: "https" }) throw new CliException("invalid_profile_config", 9);
            try { ValidateName(profile.Name); }
            catch (CliException) { throw new CliException("invalid_profile_config", 9); }
            if (!names.Add(profile.Name) || profile.Kind is not ("human" or "api-key")
                || (profile.Kind == "human" && (profile.Binding is not { } binding || binding.ApiBaseUri != profile.ApiBaseUri
                    || binding.TenantId == Guid.Empty || binding.ActorId == Guid.Empty || binding.ClientConnectionId == Guid.Empty
                    || profile.KeyFile is not null || profile.ApiKey is not null || profile.DpopKey is not { IsValid: true }))
                || (profile.Kind == "api-key" && (profile.Binding is not null || profile.DpopKey is not null || string.IsNullOrEmpty(profile.KeyFile)
                    || !Path.IsPathFullyQualified(profile.KeyFile) || profile.ApiKey is not { } apiKey
                    || string.IsNullOrEmpty(apiKey.ClientId) || apiKey.ClientId.Length > 100
                    || apiKey.ClientId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                    || apiKey.TenantId == Guid.Empty || apiKey.ActorId == Guid.Empty || apiKey.ClientConnectionId == Guid.Empty
                    || !Uri.TryCreate(apiKey.Resource, UriKind.Absolute, out var resource) || resource.Scheme != "https")))
                throw new CliException("invalid_profile_config", 9);
        }
        if (config.DefaultProfile is { } selected && !names.Contains(selected)) throw new CliException("invalid_profile_config", 9);
        return config;
    }

    internal async Task<CliProfile> ResolveAsync(string? name, CancellationToken ct)
    {
        var config = await ReadAsync(ct).ConfigureAwait(false);
        var selected = name ?? config.DefaultProfile ?? throw new CliException("profile_required", 2);
        ValidateName(selected);
        return config.Profiles.SingleOrDefault(profile => profile.Name == selected) ?? throw new CliException("profile_not_found", 2);
    }

    internal Task MutateAsync(Func<ProfileConfig, CancellationToken, Task> mutate, CancellationToken ct,
        Func<ProfileConfig, CancellationToken, Task>? afterCommit = null)
        => WithLockAsync(async (config, token) =>
        {
            await mutate(config, token).ConfigureAwait(false);
            await PublishAsync(config, token).ConfigureAwait(false);
            if (afterCommit is not null) await afterCommit(config, token).ConfigureAwait(false);
        }, ct);

    internal async Task WithLockAsync(Func<ProfileConfig, CancellationToken, Task> action, CancellationToken ct)
    {
        RejectLinks(Path.Combine(DirectoryPath, "profiles.lock"));
        Directory.CreateDirectory(DirectoryPath);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        RejectLinks(Path.Combine(DirectoryPath, "profiles.lock"));
        FileStream? held = null;
        while (held is null)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var lockOptions = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) lockOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                held = new FileStream(Path.Combine(DirectoryPath, "profiles.lock"), lockOptions);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33)
            { await Task.Delay(25, ct).ConfigureAwait(false); }
        }
        await using var profileLock = held;
        var config = await ReadAsync(ct).ConfigureAwait(false);
        await action(config, ct).ConfigureAwait(false);
    }

    private async Task PublishAsync(ProfileConfig config, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, ProfileJson.Default.ProfileConfig);
        if (bytes.Length > 256 * 1024) throw new CliException("profile_config_limit", 9);
        var temporary = Path.Combine(DirectoryPath, ".profiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            var writeOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) writeOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, writeOptions))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            RejectLinks(Path.Combine(DirectoryPath, "profiles.json"));
            File.Move(temporary, Path.Combine(DirectoryPath, "profiles.json"), overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void ValidateName(string value)
    {
        if (value.Length is < 1 or > 64 || value is "." or ".."
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new CliException("invalid_profile_name", 2);
    }

    private static void RejectLinks(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new CliException("profile_store_unavailable", 9);
        for (var item = new DirectoryInfo(Path.GetDirectoryName(path)!); item is not null; item = item.Parent)
            if (item.LinkTarget is not null) throw new CliException("profile_store_unavailable", 9);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ProfileConfig))]
[JsonSerializable(typeof(CliProfile))]
internal partial class ProfileJson : JsonSerializerContext;
