using System.Diagnostics;
using RampStart.Core;
using RampStart.Core.Config;
using RampStart.Core.Scan;
using RampStart.Core.Win32;

namespace RampStart.App;

/// <summary>
/// "What's running and what does it cost?" — apps in the user's session by VRAM / RAM / CPU, with a
/// one-click way to add them to the performanceCleanup group (stop before the flight, restore after).
/// </summary>
internal sealed class ScanForm : Form
{
    private const string TargetGroup = "performanceCleanup";

    private readonly Func<RampConfig?> _getConfig;
    private readonly string _configPath;
    private readonly Action _onConfigChanged;

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
        GridLines = false, HideSelection = false, ShowItemToolTips = true,
    };
    private readonly Label _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Button _add = new() { Text = $"Add to {TargetGroup}", AutoSize = true, Enabled = false };
    private readonly Button _remove = new() { Text = $"Remove from {TargetGroup}", AutoSize = true, Enabled = false };
    private readonly Button _close = new() { Text = "Done", AutoSize = true };

    private List<ScanEntry> _entries = new();
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a list row stands for: a top-level app, or one of its helpers.</summary>
    private sealed record Row(ScanEntry Entry, bool IsHelper);
    private HashSet<string> _removable = new(StringComparer.OrdinalIgnoreCase);
    private int _sortColumn = 2;
    private bool _sortDescending = true;

    public ScanForm(Func<RampConfig?> getConfig, string configPath, Action onConfigChanged)
    {
        _getConfig = getConfig;
        _configPath = configPath;
        _onConfigChanged = onConfigChanged;

        Text = "RampStart – running apps";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 640);
        MinimumSize = new Size(700, 400);
        CancelButton = _close;

        foreach (var (name, width, align) in new (string, int, HorizontalAlignment)[]
                 {
                     ("App", 260, HorizontalAlignment.Left),
                     ("Process", 170, HorizontalAlignment.Left),
                     ("VRAM", 85, HorizontalAlignment.Right),
                     ("RAM", 85, HorizontalAlignment.Right),
                     ("CPU", 60, HorizontalAlignment.Right),
                     ("Procs", 50, HorizontalAlignment.Right),
                     ("Admin", 55, HorizontalAlignment.Center),
                     ("In config", 75, HorizontalAlignment.Center),
                 })
            _list.Columns.Add(name, width, align);

        _list.ColumnClick += (_, e) =>
        {
            _sortDescending = e.Column == _sortColumn ? !_sortDescending : e.Column >= 2;
            _sortColumn = e.Column;
            Populate();
        };
        _list.ItemCheck += (_, e) =>
        {
            if (_list.Items[e.Index].Tag is Row r && !CanTick(r)) e.NewValue = e.CurrentValue;
        };
        _list.MouseClick += (_, e) =>
        {
            // Click the ▸/▾ at the start of the App column to expand/collapse helpers.
            var hit = _list.HitTest(e.Location);
            if (hit.Item?.Tag is not Row { IsHelper: false, Entry.Helpers.Count: > 0 } r) return;
            // The label starts after the checkbox, so a click there doesn't also tick the row.
            var label = _list.GetItemRect(hit.Item.Index, ItemBoundsPortion.Label);
            if (e.X >= label.Left && e.X < label.Left + 24) Toggle(r.Entry.Name);
        };
        _list.KeyDown += (_, e) =>
        {
            if (_list.FocusedItem?.Tag is not Row { IsHelper: false, Entry.Helpers.Count: > 0 } r) return;
            if (e.KeyCode == Keys.Right && !_expanded.Contains(r.Entry.Name)) { Toggle(r.Entry.Name); e.Handled = true; }
            if (e.KeyCode == Keys.Left && _expanded.Contains(r.Entry.Name)) { Toggle(r.Entry.Name); e.Handled = true; }
        };
        _list.ItemChecked += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) =>
        {
            if (_list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is Row { Entry.Path: { } p })
                Process.Start(SystemPrograms.Explorer, $"/select,\"{p}\"")?.Dispose();
        };

        _refresh.Click += async (_, _) => await ScanAsync();
        _add.Click += (_, _) => AddTicked();
        _remove.Click += (_, _) => RemoveTicked();
        _close.Click += (_, _) => Close(); // modeless window: DialogResult alone doesn't close it

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false };
        buttons.Controls.AddRange(new Control[] { _close, _remove, _add, _refresh });

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, AutoSize = true, Padding = new Padding(6) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_status, 0, 0);
        bottom.Controls.Add(buttons, 1, 0);

        var hint = new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = 36, Padding = new Padding(8, 6, 8, 0),
            Text = "Apps running in your session (Windows components hidden); figures include each app's helpers, shown with ▸. " +
                   "Tick apps to close before each flight (they come back afterwards), or tick \"✓ cleanup\" rows to stop managing them.",
        };

        Controls.Add(_list);
        Controls.Add(hint);
        Controls.Add(bottom);

        Shown += async (_, _) => await ScanAsync();
    }

    private async Task ScanAsync()
    {
        _refresh.Enabled = _add.Enabled = _remove.Enabled = false;
        _status.Text = "Scanning (1 second CPU sample)…";
        UseWaitCursor = true;
        try
        {
            var cfg = _getConfig();
            _entries = await Task.Run(() => ProcessScanner.ScanAsync(cfg));
            LoadRemovable();
            Populate();
            var vram = _entries.Sum(e => e.TotalVram);
            var ram = _entries.Sum(e => e.TotalRam);
            var gpuNote = vram == 0 ? " (no GPU memory data – the counters may be unavailable)" : "";
            _status.Text = $"{_entries.Count} apps · {Fmt(vram)} VRAM · {Fmt(ram)} RAM{gpuNote}";
        }
        catch (Exception ex)
        {
            Log.Error("Scan failed", ex);
            _status.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            UseWaitCursor = false;
            _refresh.Enabled = true;
        }
    }

    private void Toggle(string name)
    {
        if (!_expanded.Remove(name)) _expanded.Add(name);
        var top = _list.TopItem?.Index ?? 0;
        Populate();
        if (_list.Items.Count > 0) _list.TopItem = _list.Items[Math.Min(top, _list.Items.Count - 1)];
    }

    private bool CanTick(Row r) =>
        !r.IsHelper && r.Entry.Closable && (!r.Entry.InConfig || _removable.Contains(r.Entry.Name));

    private void Populate()
    {
        var ticked = Ticked().Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<ScanEntry> rows = _sortColumn switch
        {
            0 => _entries.OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase),
            1 => _entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            3 => _entries.OrderBy(e => e.TotalRam),
            4 => _entries.OrderBy(e => e.TotalCpu ?? -1),
            5 => _entries.OrderBy(e => e.TotalInstances),
            6 => _entries.OrderBy(e => e.Elevated),
            7 => _entries.OrderBy(e => e.InConfig),
            _ => _entries.OrderBy(e => e.TotalVram),
        };
        if (_sortDescending) rows = rows.Reverse();

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var e in rows)
        {
            var expanded = _expanded.Contains(e.Name);
            var arrow = e.Helpers.Count == 0 ? "    " : expanded ? "▾ " : "▸ ";
            var row = new Row(e, false);
            var item = new ListViewItem(new[]
            {
                arrow + e.DisplayName + (e.Helpers.Count > 0 ? $"  (+{e.Helpers.Count})" : ""),
                e.Name,
                e.TotalVram > 0 ? Fmt(e.TotalVram) : "–",
                Fmt(e.TotalRam),
                e.TotalCpu is { } c ? $"{c:0.0}%" : "?",
                e.TotalInstances.ToString(),
                e.Elevated ? "yes" : "",
                !e.InConfig ? "" : _removable.Contains(e.Name) ? "✓ cleanup" : "✓",
            })
            {
                Tag = row,
                ToolTipText = e.Closable ? e.Path ?? e.Name : $"{e.Path}\nShared runtime: closes with the app that uses it.",
            };
            if (!CanTick(row)) item.ForeColor = SystemColors.GrayText;
            if (ticked.Contains(e.Name) && CanTick(row)) item.Checked = true;
            _list.Items.Add(item);

            if (!expanded) continue;
            foreach (var h in e.Helpers)
            {
                _list.Items.Add(new ListViewItem(new[]
                {
                    "        └ " + h.DisplayName,
                    h.Name,
                    h.VramBytes > 0 ? Fmt(h.VramBytes) : "–",
                    Fmt(h.RamBytes),
                    h.CpuPercent is { } hc ? $"{hc:0.0}%" : "?",
                    h.Instances.ToString(),
                    "",
                    "",
                })
                {
                    Tag = new Row(h, true),
                    ForeColor = SystemColors.GrayText,
                    ToolTipText = $"{h.Path}\nPart of {e.DisplayName}: closes and restarts with it.",
                });
            }
        }
        _list.EndUpdate();
        UpdateButtons();
    }

    private IEnumerable<ScanEntry> Ticked() => _list.CheckedItems.Cast<ListViewItem>()
        .Select(i => (Row)i.Tag!).Where(r => !r.IsHelper).Select(r => r.Entry);

    private void UpdateButtons()
    {
        var ticked = Ticked().ToList();
        _add.Enabled = ticked.Any(e => !e.InConfig);
        _remove.Enabled = ticked.Any(e => e.InConfig && _removable.Contains(e.Name));
    }

    private void LoadRemovable()
    {
        try { _removable = ConfigEditor.RemovableStopProcesses(_configPath, TargetGroup); }
        catch (Exception ex) { Log.Warn($"Scan: couldn't read {TargetGroup} rules: {ex.Message}"); _removable.Clear(); }
    }

    private void RemoveTicked()
    {
        var picked = Ticked().Where(e => e.InConfig && _removable.Contains(e.Name)).ToList();
        if (picked.Count == 0) return;
        var list = string.Join("\n", picked.Select(e => $"  • {NameAndProcess(e)}"));
        if (MessageBox.Show(this,
                $"Stop managing these? Their rules are removed from \"{TargetGroup}\", so they'll keep running during flights.\n\n{list}\n\n" +
                "Your config is backed up first.",
                "RampStart", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        try
        {
            var n = ConfigEditor.RemoveStopEntries(_configPath, TargetGroup, picked.Select(e => e.Name).ToList());
            _onConfigChanged();
            var cfg = _getConfig();
            var stillManaged = cfg is null ? new HashSet<string>() : ProcessScanner.ReferencedProcessNames(cfg);
            _entries = _entries.Select(e => picked.Any(p => p.Name == e.Name) ? e with { InConfig = stillManaged.Contains(e.Name) } : e).ToList();
            LoadRemovable();
            Populate();
            _status.Text = $"Removed {n} rule(s) from {TargetGroup}. Config reloaded.";
        }
        catch (Exception ex)
        {
            Log.Error("Removing stop rules failed", ex);
            MessageBox.Show(this, ex.Message, "RampStart – couldn't update config", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AddTicked()
    {
        var picked = Ticked().Where(e => !e.InConfig).ToList();
        if (picked.Count == 0) return;

        var elevated = picked.Where(e => e.Elevated).ToList();
        var normal = picked.Where(e => !e.Elevated).ToList();
        if (elevated.Count > 0)
        {
            MessageBox.Show(this,
                $"{string.Join(", ", elevated.Select(NameAndProcess))} run as administrator, so RampStart can't close them directly " +
                "and they won't be added.\n\nCreate a kill task with scripts\\New-RampStartKillTask.ps1 and add a stop rule with " +
                "\"method\": \"scheduledTask\" by hand.",
                "RampStart", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        if (normal.Count == 0) return;

        var list = string.Join("\n", normal.Select(e => $"  • {NameAndProcess(e)}"));
        if (MessageBox.Show(this,
                $"Add these to \"{TargetGroup}\"? They'll be closed before each flight and restarted afterwards.\n\n{list}\n\n" +
                "Your config is backed up first.",
                "RampStart", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        try
        {
            ConfigEditor.AddStopEntries(_configPath, TargetGroup,
                normal.Select(e => new ConfigEditor.StopEntry(e.Name, e.DisplayName == e.Name ? null : e.DisplayName)).ToList());
            _onConfigChanged();
            _entries = _entries.Select(e => normal.Any(n => n.Name == e.Name) ? e with { InConfig = true } : e).ToList();
            LoadRemovable();
            Populate();
            _status.Text = $"Added {normal.Count} app(s) to {TargetGroup}. Config reloaded.";
        }
        catch (Exception ex)
        {
            Log.Error("Adding stop rules failed", ex);
            MessageBox.Show(this, ex.Message, "RampStart – couldn't update config", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>"Outlook Background (olkBg)", or just the process name when that's all there is.</summary>
    private static string NameAndProcess(ScanEntry e) =>
        e.DisplayName.Equals(e.Name, StringComparison.OrdinalIgnoreCase) ? e.Name : $"{e.DisplayName} ({e.Name})";

    private static string Fmt(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} GB"
        : $"{bytes / (double)(1L << 20):0} MB";
}
