using System.IO.Compression;

namespace MovieInfo.Infrastructure.Providers;

internal static class ZipSubtitleExtractor
{
    public static byte[] ExtractSrtIfZipped(byte[] payload)
    {
        if (payload.Length < 4 || payload[0] != 0x50 || payload[1] != 0x4B)
            return payload;

        try
        {
            using var ms = new MemoryStream(payload);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

            var srtEntry = archive.Entries
                .Where(e => e.Length > 0 && e.FullName.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Length)
                .FirstOrDefault()
                ?? archive.Entries
                    .Where(e => e.Length > 0 && (e.FullName.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) ||
                                                 e.FullName.EndsWith(".ass", StringComparison.OrdinalIgnoreCase) ||
                                                 e.FullName.EndsWith(".sub", StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(e => e.Length)
                    .FirstOrDefault();

            if (srtEntry is null)
                return payload;

            using var entryStream = srtEntry.Open();
            using var output = new MemoryStream();
            entryStream.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            return payload;
        }
    }
}
