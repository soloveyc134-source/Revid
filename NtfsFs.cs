using System.Text;

namespace FreeDmde;

public sealed class NtfsFs : IFileSystem
{
    sealed record Tag(long Size, byte[]? Resident, List<(long Lcn, long Len)>? Runs);
    sealed record Rec(long No, string Name, long Parent, bool IsDir, bool InUse, Tag? Data);

    readonly DiskReader _d;
    readonly long _base;
    readonly int _cs, _rs;
    readonly long _mftLcn;

    public NtfsFs(DiskReader d, long baseOffset)
    {
        _d = d; _base = baseOffset;
        var b = d.Read(baseOffset, 512);
        int bps = BitConverter.ToUInt16(b, 11);
        _cs = bps * b[13];
        _mftLcn = BitConverter.ToInt64(b, 48);
        sbyte c = (sbyte)b[64];
        _rs = c > 0 ? c * _cs : 1 << (-c);
        if (_cs <= 0 || _rs <= 0 || _rs > 65536) throw new InvalidDataException("Некоректний NTFS boot sector");
    }

    static bool Fixup(byte[] r)
    {
        if (r.Length < 48 || r[0] != 'F' || r[1] != 'I' || r[2] != 'L' || r[3] != 'E') return false;
        int uo = BitConverter.ToUInt16(r, 4), uc = BitConverter.ToUInt16(r, 6);
        for (int i = 1; i < uc; i++)
        {
            int p = i * 512 - 2;
            if (p + 2 > r.Length || uo + i * 2 + 2 > r.Length) break;
            r[p] = r[uo + i * 2]; r[p + 1] = r[uo + i * 2 + 1];
        }
        return true;
    }

    static IEnumerable<int> Attrs(byte[] r)
    {
        int o = BitConverter.ToUInt16(r, 20);
        while (o + 8 <= r.Length)
        {
            uint t = BitConverter.ToUInt32(r, o);
            if (t == 0xFFFFFFFF) yield break;
            int len = (int)BitConverter.ToUInt32(r, o + 4);
            if (len <= 0 || o + len > r.Length) yield break;
            yield return o;
            o += len;
        }
    }

    static List<(long Lcn, long Len)> ParseRuns(byte[] b, int off, int end)
    {
        var runs = new List<(long, long)>();
        long lcn = 0;
        while (off < end && off < b.Length && b[off] != 0)
        {
            int h = b[off++];
            int ls = h & 0xF, os = h >> 4;
            if (off + ls + os > b.Length) break;
            long len = 0;
            for (int i = 0; i < ls; i++) len |= (long)b[off + i] << (8 * i);
            off += ls;
            long delta = 0;
            for (int i = 0; i < os; i++) delta |= (long)b[off + i] << (8 * i);
            if (os > 0 && (b[off + os - 1] & 0x80) != 0) delta -= 1L << (8 * os);
            off += os;
            if (os == 0) runs.Add((-1, len));      // sparse
            else { lcn += delta; runs.Add((lcn, len)); }
        }
        return runs;
    }

    static Tag? ReadData(byte[] r, int o)
    {
        if (r[o + 8] == 0)
        {
            uint sz = BitConverter.ToUInt32(r, o + 16);
            int off = BitConverter.ToUInt16(r, o + 20);
            if (o + off + sz > r.Length) return null;
            return new Tag(sz, r.AsSpan(o + off, (int)sz).ToArray(), null);
        }
        long real = BitConverter.ToInt64(r, o + 48);
        int runOff = BitConverter.ToUInt16(r, o + 32);
        int len = (int)BitConverter.ToUInt32(r, o + 4);
        return new Tag(real, null, ParseRuns(r, o + runOff, o + len));
    }

    void ParseRecord(byte[] r, long no, List<Rec> recs)
    {
        if (!Fixup(r)) return;
        if (BitConverter.ToInt64(r, 32) != 0) return;     // extension record
        ushort flags = BitConverter.ToUInt16(r, 22);
        string? name = null; long parent = 0; int rank = -1; Tag? data = null;
        foreach (int o in Attrs(r))
        {
            uint t = BitConverter.ToUInt32(r, o);
            if (t == 0x30 && r[o + 8] == 0)
            {
                int c = o + BitConverter.ToUInt16(r, o + 20);
                if (c + 66 > r.Length) continue;
                int nl = r[c + 64];
                if (c + 66 + nl * 2 > r.Length) continue;
                int rk = r[c + 65] == 2 ? 0 : 1;           // DOS-імена гірші
                if (rk > rank)
                {
                    rank = rk;
                    parent = BitConverter.ToInt64(r, c) & 0xFFFFFFFFFFFF;
                    name = Encoding.Unicode.GetString(r, c + 66, nl * 2);
                }
            }
            else if (t == 0x80 && r[o + 9] == 0 && data == null) data = ReadData(r, o);
        }
        if (name != null) recs.Add(new Rec(no, name, parent, (flags & 2) != 0, (flags & 1) != 0, data));
    }

    public List<FsEntry> List()
    {
        var r0 = _d.Read(_base + _mftLcn * _cs, _rs);
        if (!Fixup(r0)) throw new InvalidDataException("$MFT не знайдено (пошкоджений boot sector?)");
        Tag? mft = null;
        foreach (int o in Attrs(r0))
            if (BitConverter.ToUInt32(r0, o) == 0x80 && r0[o + 9] == 0 && r0[o + 8] != 0) mft = ReadData(r0, o);
        if (mft?.Runs == null) throw new InvalidDataException("Не вдалося прочитати data runs $MFT");

        long total = mft.Size / _rs, no = 0;
        var recs = new List<Rec>();
        foreach (var (lcn, len) in mft.Runs)
        {
            long bytes = len * _cs, pos = 0;
            while (pos < bytes && no < total)
            {
                int chunk = (int)Math.Min(bytes - pos, (4 << 20) / _rs * _rs);
                byte[]? buf = lcn < 0 ? null : _d.Read(_base + lcn * _cs + pos, chunk);
                for (int o = 0; o + _rs <= chunk && no < total; o += _rs, no++)
                {
                    if (buf == null) continue;
                    var r = new byte[_rs];
                    Buffer.BlockCopy(buf, o, r, 0, _rs);
                    ParseRecord(r, no, recs);
                }
                pos += chunk;
            }
        }

        var map = recs.ToDictionary(x => x.No);
        var cache = new Dictionary<long, string>();
        var result = new List<FsEntry>(recs.Count);
        foreach (var x in recs)
        {
            if (x.No < 16) continue;                       // системні метафайли
            result.Add(new FsEntry
            {
                Path = PathOf(x.No, map, cache, 0),
                Size = x.IsDir ? 0 : x.Data?.Size ?? 0,
                IsDir = x.IsDir,
                IsDeleted = !x.InUse,
                Tag = x.Data
            });
        }
        return result;
    }

    static string PathOf(long no, Dictionary<long, Rec> map, Dictionary<long, string> cache, int depth)
    {
        if (no == 5) return "";
        if (cache.TryGetValue(no, out var s)) return s;
        if (!map.TryGetValue(no, out var r) || depth > 64) return "\\<?>";
        var p = PathOf(r.Parent, map, cache, depth + 1) + "\\" + r.Name;
        cache[no] = p;
        return p;
    }

    public void Recover(FsEntry e, Stream o)
    {
        if (e.Tag is not Tag t) return;
        if (t.Resident != null) { o.Write(t.Resident); return; }
        if (t.Runs == null) return;
        long left = t.Size;
        foreach (var (lcn, len) in t.Runs)
        {
            long bytes = len * _cs, pos = 0;
            while (pos < bytes && left > 0)
            {
                int n = (int)Math.Min(Math.Min(bytes - pos, 1 << 20), left);
                byte[] buf = lcn < 0 ? new byte[n] : _d.Read(_base + lcn * _cs + pos, n);
                o.Write(buf, 0, n);
                pos += n; left -= n;
            }
        }
    }
}
