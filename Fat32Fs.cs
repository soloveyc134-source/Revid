using System.Text;

namespace FreeDmde;

public sealed class Fat32Fs : IFileSystem
{
    readonly DiskReader _d;
    readonly long _dataOff;
    readonly int _cs;
    readonly uint _root;
    readonly uint[] _fat;

    public Fat32Fs(DiskReader d, long baseOffset)
    {
        _d = d;
        var b = d.Read(baseOffset, 512);
        int bps = BitConverter.ToUInt16(b, 11), spc = b[13], res = BitConverter.ToUInt16(b, 14), nf = b[16];
        uint spf = BitConverter.ToUInt32(b, 36);
        _root = BitConverter.ToUInt32(b, 44);
        if (bps == 0 || spc == 0 || spf == 0) throw new InvalidDataException("Некоректний FAT32 boot sector");
        _cs = bps * spc;
        long fatBytes = (long)spf * bps;
        if (fatBytes > 1L << 30) throw new NotSupportedException("Таблиця FAT завелика для MVP");
        _dataOff = baseOffset + ((long)res + (long)nf * spf) * bps;
        var f = d.Read(baseOffset + (long)res * bps, (int)fatBytes);
        _fat = new uint[f.Length / 4];
        Buffer.BlockCopy(f, 0, _fat, 0, f.Length);
    }

    long ClusterOff(uint c) => _dataOff + (long)(c - 2) * _cs;

    IEnumerable<uint> Chain(uint c)
    {
        int guard = 0;
        while (c >= 2 && c < _fat.Length && c < 0x0FFFFFF8 && guard++ < 50_000_000)
        {
            yield return c;
            c = _fat[c] & 0x0FFFFFFF;
        }
    }

    byte[] ReadChain(uint c)
    {
        using var ms = new MemoryStream();
        foreach (var cl in Chain(c)) ms.Write(_d.Read(ClusterOff(cl), _cs));
        return ms.ToArray();
    }

    public List<FsEntry> List()
    {
        var list = new List<FsEntry>();
        Walk(ReadChain(_root), "", list, 0, false, new HashSet<uint> { _root });
        return list;
    }

    void Walk(byte[] data, string prefix, List<FsEntry> list, int depth, bool parentDeleted, HashSet<uint> visited)
    {
        if (depth > 24) return;
        string lfn = "";
        for (int o = 0; o + 32 <= data.Length; o += 32)
        {
            byte f = data[o];
            if (f == 0) break;
            byte attr = data[o + 11];
            if (attr == 0x0F)
            {
                string part = Encoding.Unicode.GetString(data, o + 1, 10)
                            + Encoding.Unicode.GetString(data, o + 14, 12)
                            + Encoding.Unicode.GetString(data, o + 28, 4);
                int end = part.IndexOfAny(new[] { '\0', '\uFFFF' });
                if (end >= 0) part = part[..end];
                lfn = part + lfn;
                continue;
            }
            if ((attr & 0x08) != 0) { lfn = ""; continue; }

            bool del = f == 0xE5;
            string name = Encoding.Latin1.GetString(data, o, 8).TrimEnd();
            string ext = Encoding.Latin1.GetString(data, o + 8, 3).TrimEnd();
            if (del && name.Length > 0) name = "_" + name[1..];
            if (name == "." || name == "..") { lfn = ""; continue; }
            string display = lfn != "" ? lfn : (ext == "" ? name : name + "." + ext);
            lfn = "";

            uint cl = ((uint)BitConverter.ToUInt16(data, o + 20) << 16) | BitConverter.ToUInt16(data, o + 26);
            uint size = BitConverter.ToUInt32(data, o + 28);
            bool dir = (attr & 0x10) != 0;
            string path = prefix + "\\" + display;
            list.Add(new FsEntry { Path = path, Size = dir ? 0 : size, IsDir = dir, IsDeleted = del || parentDeleted, Tag = (cl, (long)size) });
            if (dir && cl >= 2 && cl < _fat.Length && visited.Add(cl))
            {
                bool gone = del || parentDeleted;
                // у видаленої папки ланцюжок обнулено: читаємо перший кластер, якщо він схожий на папку
                var sub = gone ? _d.Read(ClusterOff(cl), _cs) : ReadChain(cl);
                if (!gone || (sub[0] == (byte)'.' && (sub[11] & 0x10) != 0))
                    Walk(sub, path, list, depth + 1, gone, visited);
            }
        }
    }

    public void Recover(FsEntry e, Stream o)
    {
        if (e.Tag is not ValueTuple<uint, long> t) return;
        var (start, size) = t;
        long left = size;
        IEnumerable<uint> clusters;
        if (e.IsDeleted)
        {
            // ланцюжок у FAT обнулено — припускаємо, що файл був неперервним
            long n = (size + _cs - 1) / _cs;
            clusters = Enumerable.Range(0, (int)n).Select(i => start + (uint)i);
        }
        else clusters = Chain(start);

        foreach (var c in clusters)
        {
            if (left <= 0) break;
            int n = (int)Math.Min(_cs, left);
            o.Write(_d.Read(ClusterOff(c), n), 0, n);
            left -= n;
        }
    }
}
