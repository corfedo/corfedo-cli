namespace Corfedo.Cli.Input;

internal static class RequestInput
{
    internal static async Task<byte[]> ReadAsync(string path, Stream stdin, CancellationToken ct)
    {
        var file = path == "-" ? null : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var owned = file;
        var source = file ?? stdin;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var count = await source.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (count == 0) return buffer.ToArray();
            if (buffer.Length + count > 256 * 1024) throw new CliException("request_too_large", 2);
            buffer.Write(chunk, 0, count);
        }
    }
}
