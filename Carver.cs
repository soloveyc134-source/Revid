namespace FreeDmde;

public record Sig(string Ext, byte[] Header, byte[] Footer, int FooterExtra, int MaxSize);

/// <summary>Відновлення за сигнатурами (як PhotoRec): шукає заголовки на межах секторів.</summary>
public static class Carver
{
    public static readonly Sig[] Sigs =
    {
        new("jpg", new byte[] { 0xFF, 0xD8, 0xFF }, new byte[] { 0xFF, 0xD9 }, 0, 25 << 20),
        new("png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, new byte[] { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 }, 0, 25 << 20),
        new("gif", "GIF8"u8.ToArray(), new byte[] { 0x00, 0x3B }, 0, 10 << 20),
        new("pdf", "%PDF-"u8.ToArray(), "%%EOF"u8.ToArray(), 1, 50 << 20),
        new("zip", new byte[] { 0x50, 0x4B, 3, 4 }, new byte[] { 0x50, 0x4B, 5, 6 }, 18, 50 << 20), // також docx/xlsx
    };

    public static int Run(DiskReader d, long start, long end, string outDir, Action<long, int> report, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        const int Chunk = 1 << 20;
        int found = 0, iter = 0;
        long pos = start / 512 * 512, skipTo = 0;

        while (pos < end)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(Chunk, end - pos);
            var buf = d.Read(pos, n);
            long next = pos + n;

            for (int o = 0; o < n; o += 512)
            {
                long abs = pos + o;
                if (abs < skipTo) continue;
                foreach (var sig in Sigs)
                {
                    if (o + sig.Header.Length > n) continue;
                    if (!buf.AsSpan(o, sig.Header.Length).SequenceEqual(sig.Header)) continue;

                    int maxRead = (int)Math.Min(sig.MaxSize, end - abs);
                    var data = d.Read(abs, maxRead);
                    int idx = data.AsSpan(sig.Header.Length).IndexOf(sig.Footer);
                    if (idx < 0) continue;
                    int len = Math.Min(maxRead, sig.Header.Length + idx + sig.Footer.Length + sig.FooterExtra);

                    found++;
                    File.WriteAllBytes(Path.Combine(outDir, $"f{found:D5}_s{abs / 512}.{sig.Ext}"), data.AsSpan(0, len).ToArray());
                    skipTo = (abs + len + 511) / 512 * 512;
                    break;
                }
            }

            pos = Math.Max(next, skipTo);
            if ((iter++ & 15) == 0) report(pos, found);
        }
        report(end, found);
        return found;
    }
}
