using System.Text;

namespace FreeDmde;

public record PartInfo(string Name, long StartLba, long Sectors, string Type, string Fs)
{
    public long Offset => StartLba * 512;
}

public static class PartitionParser
{
    public static List<PartInfo> Parse(DiskReader d)
    {
        var list = new List<PartInfo>();
        var s0 = d.Read(0, 512);
        if (s0[510] != 0x55 || s0[511] != 0xAA) return list;

        bool gpt = false;
        for (int i = 0; i < 4; i++)
        {
            int o = 446 + i * 16;
            byte t = s0[o + 4];
            if (t == 0) continue;
            if (t == 0xEE) { gpt = true; continue; }
            uint lba = BitConverter.ToUInt32(s0, o + 8), n = BitConverter.ToUInt32(s0, o + 12);
            list.Add(Make(d, $"MBR #{i + 1}", lba, n, $"0x{t:X2}"));
        }

        if (gpt)
        {
            list.Clear();
            var h = d.Read(512, 512);
            if (Encoding.ASCII.GetString(h, 0, 8) == "EFI PART")
            {
                long eLba = BitConverter.ToInt64(h, 72);
                uint cnt = Math.Min(BitConverter.ToUInt32(h, 80), 256u);
                uint sz = BitConverter.ToUInt32(h, 84);
                if (sz >= 128 && sz <= 1024)
                {
                    var tbl = d.Read(eLba * 512, (int)(cnt * sz));
                    for (int i = 0; i < cnt; i++)
                    {
                        int o = (int)(i * sz);
                        var type = new Guid(tbl.AsSpan(o, 16));
                        if (type == Guid.Empty) continue;
                        long first = BitConverter.ToInt64(tbl, o + 32), last = BitConverter.ToInt64(tbl, o + 40);
                        string name = Encoding.Unicode.GetString(tbl, o + 56, 72).TrimEnd('\0');
                        list.Add(Make(d, name == "" ? $"GPT #{i + 1}" : name, first, last - first + 1, GptType(type)));
                    }
                }
            }
        }
        return list;
    }

    static string GptType(Guid g) => g.ToString().ToUpperInvariant()[..8] switch
    {
        "EBD0A0A2" => "Basic data",
        "C12A7328" => "EFI System",
        "E3C9E316" => "MSR",
        "DE94BBA4" => "Windows RE",
        _ => g.ToString()[..8]
    };

    public static PartInfo Make(DiskReader d, string name, long lba, long sectors, string type)
    {
        string fs = "?";
        try
        {
            var b = d.Read(lba * 512, 512);
            if (Encoding.ASCII.GetString(b, 3, 8) == "NTFS    ") fs = "NTFS";
            else if (Encoding.ASCII.GetString(b, 3, 8) == "EXFAT   ") fs = "exFAT";
            else if (Encoding.ASCII.GetString(b, 82, 5) == "FAT32") fs = "FAT32";
        }
        catch { }
        return new PartInfo(name, lba, sectors, type, fs);
    }
}
