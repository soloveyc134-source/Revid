using System.Text;

namespace FreeDmde;

public class MainForm : Form
{
    sealed class DiskItem
    {
        public string Path = "", Label = "";
        public override string ToString() => Label;
    }

    DiskReader? _disk;
    List<PartInfo> _parts = new();
    List<FsEntry> _all = new(), _view = new();
    IFileSystem? _fs;
    CancellationTokenSource? _cts;

    readonly ComboBox cbDisk = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly Button btnOpen = new() { Text = "Відкрити", AutoSize = true };
    readonly Button btnRefresh = new() { Text = "Оновити список", AutoSize = true };
    readonly Button btnImage = new() { Text = "Відкрити образ…", AutoSize = true };
    readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    readonly Label lblStatus = new() { Dock = DockStyle.Bottom, Height = 22, Text = "Готово. Програма лише читає диски." };

    // Hex
    readonly NumericUpDown nudLba = new() { Width = 150, Minimum = 0, Maximum = 1_000_000_000_000 };
    readonly TextBox txtHex = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, Font = new Font("Consolas", 10), ScrollBars = ScrollBars.Vertical, WordWrap = false };

    // Partitions
    readonly ListView lvParts = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };

    // Files
    readonly ListView lvFiles = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true };
    readonly CheckBox chkDel = new() { Text = "Лише видалені", AutoSize = true };
    readonly TextBox txtFilter = new() { Width = 220 };
    readonly Button btnRecover = new() { Text = "Відновити вибране…", AutoSize = true };

    // Carving
    readonly TextBox txtOut = new() { Width = 360 };
    readonly Button btnBrowse = new() { Text = "Обрати папку…", AutoSize = true };
    readonly CheckBox chkPart = new() { Text = "Лише вибраний розділ", AutoSize = true };
    readonly Button btnCarve = new() { Text = "Старт", AutoSize = true };
    readonly Button btnStop = new() { Text = "Стоп", AutoSize = true };
    readonly Label lblCarve = new() { AutoSize = true, Padding = new Padding(8, 6, 0, 0) };
    readonly ListBox lstLog = new() { Dock = DockStyle.Fill };

    TabPage tabFiles = new("Файли");

    public MainForm()
    {
        Text = "Recovery Solo — відновлення файлів (лише читання)";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        Width = 1100; Height = 700;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(4) };
        top.Controls.AddRange(new Control[] { new Label { Text = "Диск:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, cbDisk, btnOpen, btnRefresh, btnImage });
        Controls.Add(tabs); Controls.Add(top); Controls.Add(lblStatus);

        BuildHexTab(); BuildPartTab(); BuildFilesTab(); BuildCarveTab();

        btnRefresh.Click += (_, _) => RefreshDrives();
        btnOpen.Click += (_, _) => { if (cbDisk.SelectedItem is DiskItem it) OpenDisk(it.Path); };
        btnImage.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = "Образи диска|*.img;*.dd;*.raw;*.bin|Усі файли|*.*" };
            if (dlg.ShowDialog() == DialogResult.OK) OpenDisk(dlg.FileName);
        };
        Shown += (_, _) => RefreshDrives();
        FormClosed += (_, _) => _disk?.Dispose();
    }

    void SetStatus(string s) => lblStatus.Text = s;

    // ---------- Диски ----------
    void RefreshDrives()
    {
        cbDisk.Items.Clear();
        for (int i = 0; i < 16; i++)
        {
            string p = $@"\\.\PhysicalDrive{i}";
            try
            {
                using var d = new DiskReader(p);
                cbDisk.Items.Add(new DiskItem { Path = p, Label = $"PhysicalDrive{i} — {d.Length / 1e9:F1} ГБ" });
            }
            catch { }
        }
        if (cbDisk.Items.Count > 0) cbDisk.SelectedIndex = 0;
        else SetStatus("Фізичні диски не знайдено (запусти від адміністратора) — можна відкрити образ.");
    }

    void OpenDisk(string path)
    {
        try
        {
            _disk?.Dispose();
            _disk = new DiskReader(path);
            _parts = PartitionParser.Parse(_disk);
            if (_parts.Count == 0) _parts.Add(PartitionParser.Make(_disk, "(весь том / без таблиці)", 0, _disk.Length / 512, "-"));

            lvParts.Items.Clear();
            foreach (var p in _parts)
                lvParts.Items.Add(new ListViewItem(new[] { p.Name, p.StartLba.ToString("N0"), p.Sectors.ToString("N0"), $"{p.Sectors * 512 / 1e9:F2} ГБ", p.Type, p.Fs }));

            _all.Clear(); _view.Clear(); lvFiles.VirtualListSize = 0; _fs = null;
            nudLba.Value = 0; ShowHex();
            tabs.SelectedIndex = 1;
            SetStatus($"Відкрито {path}: {_disk.Length / 1e9:F2} ГБ, розділів: {_parts.Count}. Двічі клікни розділ, щоб прочитати файли.");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Помилка"); }
    }

    // ---------- Hex ----------
    void BuildHexTab()
    {
        var page = new TabPage("Hex / сектори");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(4) };
        var prev = new Button { Text = "◀", AutoSize = true };
        var next = new Button { Text = "▶", AutoSize = true };
        bar.Controls.AddRange(new Control[] { new Label { Text = "Сектор (LBA):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, nudLba, prev, next });
        page.Controls.Add(txtHex); page.Controls.Add(bar);
        tabs.TabPages.Add(page);
        prev.Click += (_, _) => nudLba.Value = Math.Max(0, nudLba.Value - 8);
        next.Click += (_, _) => nudLba.Value += 8;
        nudLba.ValueChanged += (_, _) => ShowHex();
    }

    void ShowHex()
    {
        if (_disk == null) return;
        try
        {
            long lba = (long)nudLba.Value, off = lba * 512;
            var b = _disk.Read(off, 4096);
            var sb = new StringBuilder();
            sb.AppendLine("Зсув      00 01 02 03 04 05 06 07  08 09 0A 0B 0C 0D 0E 0F  ASCII");
            for (int i = 0; i < b.Length; i += 16)
            {
                sb.Append((off + i).ToString("X8")).Append("  ");
                for (int j = 0; j < 16; j++) { sb.Append(b[i + j].ToString("X2")).Append(' '); if (j == 7) sb.Append(' '); }
                sb.Append(' ');
                for (int j = 0; j < 16; j++) sb.Append(b[i + j] >= 32 && b[i + j] < 127 ? (char)b[i + j] : '.');
                sb.AppendLine();
            }
            txtHex.Text = sb.ToString();
        }
        catch (Exception ex) { txtHex.Text = ex.Message; }
    }

    // ---------- Розділи ----------
    void BuildPartTab()
    {
        var page = new TabPage("Розділи");
        foreach (var (n, w) in new[] { ("Назва", 200), ("Початок (LBA)", 120), ("Секторів", 120), ("Розмір", 100), ("Тип", 120), ("ФС", 80) })
            lvParts.Columns.Add(n, w);
        page.Controls.Add(lvParts);
        tabs.TabPages.Add(page);
        lvParts.DoubleClick += (_, _) => ScanPartition();
    }

    async void ScanPartition()
    {
        if (_disk == null || lvParts.SelectedIndices.Count == 0) return;
        var p = _parts[lvParts.SelectedIndices[0]];
        var disk = _disk;
        try
        {
            SetStatus("Сканування файлової системи…");
            var (fs, list) = await Task.Run(() =>
            {
                IFileSystem f = p.Fs switch
                {
                    "NTFS" => new NtfsFs(disk, p.Offset),
                    "FAT32" => new Fat32Fs(disk, p.Offset),
                    "exFAT" => new ExFatFs(disk, p.Offset),
                    _ => throw new NotSupportedException($"Файлова система «{p.Fs}» поки не підтримується")
                };
                return (f, f.List());
            });
            _fs = fs; _all = list;
            ApplyFilter();
            tabs.SelectedTab = tabFiles;
            SetStatus($"Записів: {list.Count:N0}, з них видалених: {list.Count(x => x.IsDeleted):N0}");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Помилка"); SetStatus("Помилка сканування"); }
    }

    // ---------- Файли ----------
    void BuildFilesTab()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(4) };
        bar.Controls.AddRange(new Control[] { chkDel, new Label { Text = "Пошук:", AutoSize = true, Padding = new Padding(8, 6, 0, 0) }, txtFilter, btnRecover });
        lvFiles.Columns.Add("Шлях", 600); lvFiles.Columns.Add("Розмір", 110); lvFiles.Columns.Add("Стан", 100);
        tabFiles.Controls.Add(lvFiles); tabFiles.Controls.Add(bar);
        tabs.TabPages.Add(tabFiles);

        lvFiles.RetrieveVirtualItem += (_, e) =>
        {
            var x = _view[e.ItemIndex];
            e.Item = new ListViewItem(new[] { x.Path, x.IsDir ? "<DIR>" : x.Size.ToString("N0"), x.IsDeleted ? "видалений" : "існує" });
        };
        chkDel.CheckedChanged += (_, _) => ApplyFilter();
        txtFilter.TextChanged += (_, _) => ApplyFilter();
        btnRecover.Click += async (_, _) => await RecoverSelected();
    }

    void ApplyFilter()
    {
        string q = txtFilter.Text.Trim();
        _view = _all.Where(e => (!chkDel.Checked || e.IsDeleted) &&
                                (q == "" || e.Path.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        lvFiles.VirtualListSize = _view.Count;
        lvFiles.Invalidate();
    }

    async Task RecoverSelected()
    {
        if (_fs == null || lvFiles.SelectedIndices.Count == 0) return;
        using var dlg = new FolderBrowserDialog { Description = "Куди зберегти? Обери ІНШИЙ диск, не той, що відновлюєш!" };
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var selected = lvFiles.SelectedIndices.Cast<int>().Select(i => _view[i]).ToList();
        var items = Expand(selected, chkDel.Checked);
        var fs = _fs; string root = dlg.SelectedPath; int ok = 0, fail = 0;
        SetStatus($"Відновлення: {items.Count:N0} об'єктів…");
        btnRecover.Enabled = false;
        var log = new List<string>();
        await Task.Run(() =>
        {
            int n = 0;
            foreach (var e in items)
            {
                try
                {
                    string target = TargetPath(root, e.Path);
                    if (e.IsDir) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    string file = Unique(target);
                    using (var o = new FileStream(file, FileMode.CreateNew))
                        fs.Recover(e, o);
                    long got = new FileInfo(file).Length;
                    if (got == 0 || got < e.Size)
                    {
                        fail++;
                        log.Add($"{e.Path} | у списку {e.Size} Б, записано {got} Б | даних про розташування: {(e.Tag == null ? "немає" : e.Tag.ToString())}");
                    }
                    else ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    log.Add($"{e.Path} | {e.Size} Б | {ex.GetType().Name}: {ex.Message}");
                }
                if (++n % 20 == 0) BeginInvoke(() => SetStatus($"Відновлення… оброблено {n:N0}"));
            }
        });
        btnRecover.Enabled = true;
        SetStatus($"Відновлено файлів: {ok:N0}, помилок: {fail:N0}");
        if (log.Count > 0)
        {
            log.Insert(0, $"ФС: {fs.GetType().Name}; помилок: {fail}; успішно: {ok}");
            string report = Path.Combine(root, "recovery_log.txt");
            try { File.WriteAllLines(report, log); } catch { }
            MessageBox.Show(string.Join("\n\n", log.Take(6)) + $"\n\nПовний звіт: {report}", "Звіт про помилки");
        }
    }

    /// <summary>Вибрані записи плюс увесь вміст вибраних папок.</summary>
    List<FsEntry> Expand(List<FsEntry> selected, bool deletedOnly)
    {
        var picked = new HashSet<FsEntry>(selected);
        var folders = new HashSet<string>(selected.Where(x => x.IsDir).Select(x => x.Path));
        var result = new List<FsEntry>();
        foreach (var e in _all)
        {
            if (picked.Contains(e)) { result.Add(e); continue; }
            if (deletedOnly && !e.IsDeleted) continue;
            string p = e.Path;
            int cut;
            while ((cut = p.LastIndexOf('\\')) > 0)
            {
                p = p[..cut];
                if (folders.Contains(p)) { result.Add(e); break; }
            }
        }
        return result;
    }

    static string TargetPath(string root, string diskPath)
    {
        var bad = Path.GetInvalidFileNameChars();
        var parts = diskPath.Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            // прибирає заборонені символи, а також "." і ".."
            string clean = string.Concat(part.Select(c => bad.Contains(c) ? '_' : c)).TrimEnd(' ', '.');
            return clean == "" ? "_" : clean;
        });
        return Path.Combine(parts.Prepend(root).ToArray());
    }

    static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
        }
    }

    // ---------- Carving ----------
    void BuildCarveTab()
    {
        var page = new TabPage("Пошук за сигнатурами");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 70, Padding = new Padding(4), WrapContents = true };
        bar.Controls.AddRange(new Control[]
        {
            new Label { Text = "Папка виводу:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, txtOut, btnBrowse,
            chkPart, btnCarve, btnStop, lblCarve
        });
        page.Controls.Add(lstLog); page.Controls.Add(bar);
        tabs.TabPages.Add(page);
        btnStop.Enabled = false;

        btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Обери папку на ІНШОМУ диску" };
            if (dlg.ShowDialog() == DialogResult.OK) txtOut.Text = dlg.SelectedPath;
        };
        btnStop.Click += (_, _) => _cts?.Cancel();
        btnCarve.Click += async (_, _) => await StartCarve();
    }

    async Task StartCarve()
    {
        if (_disk == null) { MessageBox.Show("Спочатку відкрий диск."); return; }
        if (txtOut.Text.Trim() == "") { MessageBox.Show("Вкажи папку виводу."); return; }

        long s = 0, e = _disk.Length;
        if (chkPart.Checked && lvParts.SelectedIndices.Count > 0)
        {
            var p = _parts[lvParts.SelectedIndices[0]];
            s = p.Offset; e = Math.Min(s + p.Sectors * 512, _disk.Length);
        }
        var d = _disk; string outDir = txtOut.Text.Trim();
        _cts = new CancellationTokenSource(); var ct = _cts.Token;
        btnCarve.Enabled = false; btnStop.Enabled = true;
        lstLog.Items.Add($"Старт: {s / 512:N0} … {e / 512:N0} (сектори)");
        try
        {
            int n = await Task.Run(() => Carver.Run(d, s, e, outDir, (pos, found) =>
                BeginInvoke(() => lblCarve.Text = $"{(pos - s) * 100 / Math.Max(1, e - s)}% — знайдено файлів: {found}"), ct));
            lstLog.Items.Add($"Готово. Збережено файлів: {n}");
        }
        catch (OperationCanceledException) { lstLog.Items.Add("Зупинено користувачем."); }
        catch (Exception ex) { lstLog.Items.Add("Помилка: " + ex.Message); }
        finally { btnCarve.Enabled = true; btnStop.Enabled = false; }
    }
}
