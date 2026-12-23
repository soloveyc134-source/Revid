using System.Text;

namespace FreeDmde;

public sealed class ExFatFs : IFileSystem
{
    readonly DiskReader _d;
    readonly long _heapOff;
    readonly int _cs;
    readonly uint _root;
    readonly uint[] _fat;

    public ExFatFs(DiskReader d, long baseOffset)
    {
        _d = d;
        var b = d.Read(baseOffset, 512);
        if (Encoding.ASCII.GetString(b, 3, 8) != "EXFAT   ") throw new InvalidDataException("Це не exFAT");
        int bpsShift = b[108], spcShift = b[109];
        if (bpsShift < 9 || bpsShift > 12 || spcShift > 25) throw new InvalidDataException("Некоректний exFAT boot sector");
        int bps = 1 << bpsShift;
        _cs = bps << spcShift;
        uint fatOff = BitConverter.ToUInt32(b, 80), fatLen = BitConverter.ToUInt32(b, 84), heap = BitConverter.ToUInt32(b, 88);
        _root = BitConverter.ToUInt32(b, 96);
        long fatBytes = (long)fatLen * bps;
        if (fatBytes > 1L << 30) throw new NotSupportedException("Таблиця FAT завелика для MVP");
        _heapOff = baseOffset + (long)heap * bps;
        var f = d.Read(baseOffset + (long)fatOff * bps, (int)fatBytes);
        _fat = new uint[f.Length / 4];
        Buffer.BlockCopy(f, 0, _fat, 0, f.Length);
    }

    long ClusterOff(uint c) => _heapOff + (long)(c - 2) * _cs;

    IEnumerable<uint> Chain(uint c)
    {
        int guard = 0;
        while (c >= 2 && c < _fat.Length && c < 0xFFFFFFF7 && guard++ < 50_000_000)
        {
            yield return c;
            c = _fat[c];
        }
    }

    IEnumerable<uint> Clusters(uint first, long size, bool contiguous)
    {
        if (contiguous)
        {
            long n = (size + _cs - 1) / _cs;
            for (long i = 0; i < n; i++) yield return first + (uint)i;
        }
        else foreach (var c in Chain(first)) yield return c;
    }

    byte[] ReadDir(uint first, long size, bool noChain)
    {
        using var ms = new MemoryStream();
        foreach (var c in Clusters(first, size, noChain))
        {
            ms.Write(_d.Read(ClusterOff(c), _cs));
            if (ms.Length > 64L << 20) break;
        }
        return ms.ToArray();
    }

    public List<FsEntry> List()
    {
        var list = new List<FsEntry>();
        Walk(ReadDir(_root, 0, false), "", list, 0, false, new HashSet<uint> { _root });
        return list;
    }

    void Walk(byte[] data, string prefix, List<FsEntry> list, int depth, bool parentDeleted, HashSet<uint> visited)
    {
        if (depth > 24) return;
        for (int o = 0; o + 32 <= data.Length; o += 32)
        {
            byte t = data[o];
            if (t == 0) break;
            if ((t | 0x80) != 0x85) continue;                 // лише записи файлів (0x85 / видалені 0x05)

            int n = data[o + 1];
            ushort attr = BitConverter.ToUInt16(data, o + 4);
            if (n < 2 || o + 32 * (n + 1) > data.Length) continue;

            int s = o + 32;
            if ((data[s] | 0x80) != 0xC0) continue;            // stream extension
            byte flags = data[s + 1];
            int nameLen = data[s + 3];
            uint first = BitConverter.ToUInt32(data, s + 20);
            long size = (long)BitConverter.ToUInt64(data, s + 24);

            var sb = new StringBuilder();
            for (int k = 2; k <= n; k++)
            {
                int e = o + 32 * k;
                if ((data[e] | 0x80) != 0xC1) break;
                sb.Append(Encoding.Unicode.GetString(data, e + 2, 30));
            }
            string name = sb.Length > nameLen ? sb.ToString(0, nameLen) : sb.ToString();

            bool del = parentDeleted || (t & 0x80) == 0, dir = (attr & 0x10) != 0, noChain = (flags & 2) != 0;
            string path = prefix + "\\" + name;
            list.Add(new FsEntry { Path = path, Size = dir ? 0 : size, IsDir = dir, IsDeleted = del, Tag = (first, size, noChain) });

            if (dir && first >= 2 && visited.Add(first))
                Walk(ReadDir(first, size, noChain || del), path, list, depth + 1, del, visited);
            o += 32 * n;
        }
    }

    public void Recover(FsEntry e, Stream o)
    {
        if (e.Tag is not ValueTuple<uint, long, bool> t) return;
        var (first, size, noChain) = t;
        if (size <= 0 || first < 2 || size > _d.Length) return;
        long left = size;
        // видалені файли: ланцюжок у FAT недостовірний — припускаємо неперервне розташування
        foreach (var c in Clusters(first, size, noChain || e.IsDeleted))
        {
            if (left <= 0) break;
            int n = (int)Math.Min(_cs, left);
            o.Write(_d.Read(ClusterOff(c), n), 0, n);
            left -= n;
        }
    }
}
