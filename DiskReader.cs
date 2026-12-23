using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FreeDmde;

/// <summary>Читання сирого диска (\\.\PhysicalDriveN) або файлу-образу. ТІЛЬКИ читання.</summary>
public sealed class DiskReader : IDisposable
{
    const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, out long outBuf, uint outSize, out uint ret, IntPtr ov);

    readonly SafeFileHandle _h;
    public long Length { get; }
    public string Name { get; }
    public const int SectorSize = 512;

    public DiskReader(string path)
    {
        Name = path;
        if (path.StartsWith(@"\\.\"))
        {
            // GENERIC_READ, FILE_SHARE_READ|WRITE, OPEN_EXISTING
            _h = CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (_h.IsInvalid)
                throw new IOException($"Не вдалося відкрити {path} (код {Marshal.GetLastWin32Error()}). Запусти від імені адміністратора.");
            if (!DeviceIoControl(_h, IOCTL_DISK_GET_LENGTH_INFO, IntPtr.Zero, 0, out long len, 8, out _, IntPtr.Zero))
                throw new IOException("Не вдалося визначити розмір диска.");
            Length = len;
        }
        else
        {
            _h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Length = RandomAccess.GetLength(_h);
        }
    }

    /// <summary>Читає довільний діапазон; внутрішньо вирівнює по секторах. За межами диска — нулі.</summary>
    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || count < 0) throw new ArgumentOutOfRangeException();
        long start = offset / SectorSize * SectorSize;
        long end = (offset + count + SectorSize - 1) / SectorSize * SectorSize;
        long maxEnd = Length / SectorSize * SectorSize;
        if (end > maxEnd) end = Math.Max(start, maxEnd);
        var buf = new byte[end - start];
        int got = 0;
        while (got < buf.Length)
        {
            int n = RandomAccess.Read(_h, buf.AsSpan(got), start + got);
            if (n <= 0) break;
            got += n;
        }
        var result = new byte[count];
        long skip = offset - start;
        long avail = Math.Min(count, Math.Max(0, got - skip));
        if (avail > 0) Buffer.BlockCopy(buf, (int)skip, result, 0, (int)avail);
        return result;
    }

    public void Dispose() => _h.Dispose();
}
