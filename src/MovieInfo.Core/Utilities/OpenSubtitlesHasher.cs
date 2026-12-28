namespace MovieInfo.Core.Utilities;

/// <summary>
/// Computes the standard 64-bit OpenSubtitles movie hash (file size + first 64KB + last 64KB).
/// </summary>
public static class OpenSubtitlesHasher
{
    private const int ChunkSize = 65536;

    public static async Task<string?> ComputeHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            return null;

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ChunkSize, useAsync: true);
        return await ComputeHashAsync(stream, cancellationToken);
    }

    public static async Task<string?> ComputeHashAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek || stream.Length < ChunkSize)
            return null;

        ulong hash = (ulong)stream.Length;
        var buffer = new byte[ChunkSize];

        // First 64KB
        stream.Seek(0, SeekOrigin.Begin);
        var readFirst = await ReadExactAsync(stream, buffer, cancellationToken);
        hash += SumChunk(buffer, readFirst);

        // Last 64KB
        stream.Seek(-ChunkSize, SeekOrigin.End);
        var readLast = await ReadExactAsync(stream, buffer, cancellationToken);
        hash += SumChunk(buffer, readLast);

        return hash.ToString("x16");
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static ulong SumChunk(byte[] buffer, int length)
    {
        ulong sum = 0;
        var aligned = length - (length % 8);
        for (var i = 0; i < aligned; i += 8)
        {
            sum += BitConverter.ToUInt64(buffer, i);
        }
        return sum;
    }
}
