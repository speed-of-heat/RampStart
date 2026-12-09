using System.Diagnostics;
using RampStart.Core;
using RampStart.Core.Config;
using RampStart.Core.Scan;
using RampStart.Core.Win32;

namespace RampStart.App;

/// <summary>
/// "What's running and what does it cost?" — apps in the user's session by VRAM / RAM / CPU, with a
/// one-click way to add them to any group or phase: as a stop step (clean-up: closed before the flight,
/// restored after) or a start step (companion app).
/// </summary>
internal sealed class ScanForm : Form
{
    private const string CleanupGroup = "performanceCleanup";
    private const string CompanionGroup = "companions";
    private const int StopMode = 0, StartMode = 1;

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
    private readonly Button _add = new() { Text = "Add", AutoSize = true, Enabled = false };
    private readonly Button _remove = new() { Text = "Remove", AutoSize = true, Enabled = false };
    private readonly ComboBox _target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private AppSteps.Target? Target => _target.SelectedItem as AppSteps.Target;
    private bool Starting => _mode.SelectedIndex == StartMode;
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
                   "Tick apps, choose where they go and whether to stop or start them, then Add. Tick \"✓ in this group\" rows to Remove them.",
        };

        // Where ticked apps go, and as what.
        _mode.Items.AddRange(new object[] { "Stop before the flight (clean-up; restored after)", "Start before the flight (companion app)" });
        _mode.SelectedIndex = StopMode;
        var targetRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 0, 6, 4), WrapContents = false };
        targetRow.Controls.AddRange(new Control[]
        {
            new Label { Text = "Add ticked apps to", AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, _target,
            new Label { Text = "to", AutoSize = true, Margin = new Padding(8, 7, 3, 3) }, _mode,
        });
        _mode.SelectionChangeCommitted += (_, _) =>
        {
            // Follow the usual home for each kind, unless the user picked something else.
            var usual = Starting ? CompanionGroup : CleanupGroup;
            var other = Starting ? CleanupGroup : CompanionGroup;
            if (Target?.GroupName == other) SelectTarget(usual);
            OnTargetChanged();
        };
        _target.SelectionChangeCommitted += (_, _) => OnTargetChanged();

        Controls.Add(_list);
        Controls.Add(targetRow);
        Controls.Add(hint);
        Controls.Add(bottom);

        // Column headers: native in the light theme, drawn in the dark one (the native header stays light).
        _list.DrawColumnHeader += (_, e) =>
        {
            if (!Theme.IsDark) { e.DrawDefault = true; return; }
            var p = Theme.Current;
            using (var back = new SolidBrush(p.Card)) e.Graphics.FillRectangle(back, e.Bounds);
            using (var pen = new Pen(p.Border))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            }
            var align = e.Header?.TextAlign switch
            {
                HorizontalAlignment.Right => TextFormatFlags.Right,
                HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
                _ => TextFormatFlags.Left,
            };
            TextRenderer.DrawText(e.Graphics, e.Header?.Text, e.Font, Rectangle.Inflate(e.Bounds, -6, 0), p.Text,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        _list.DrawItem += (_, e) => e.DrawDefault = true;
        _list.DrawSubItem += (_, e) => e.DrawDefault = true;
        ApplyTheme();
        Theme.Changed += OnThemeChanged;
        FormClosed += (_, _) => Theme.Changed -= OnThemeChanged;

        Shown += async (_, _) => await ScanAsync();
    }

    private void OnThemeChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(() =>
        {
            ApplyTheme();
            Populate(); // greyed rows take the new colour
        }));
    }

    private void ApplyTheme()
    {
        Theme.Apply(this);
        _list.OwnerDraw = Theme.IsDark;
        _list.Invalidate();
    }

    private async Task ScanAsync()
    {
        _refresh.Enabled = _add.Enabled = _remove.Enabled = false;
        _status.Text = "Scanning (1 second CPU sample)…";
        UseWaitCursor = true;
        try
        {
            var cfg = _getConfig();
            FillTargets(cfg);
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
        !r.IsHelper && r.Entry.Closable &&
        (Starting ? r.Entry.Path != null : !r.Entry.InConfig || _removable.Contains(r.Entry.Name));

    private void FillTargets(RampConfig? cfg)
    {
        var current = Target?.Path;
        _target.Items.Clear();
        if (cfg is null) return;
        foreach (var t in AppSteps.Targets(cfg)) _target.Items.Add(t);
        var again = current is null ? null : _target.Items.Cast<AppSteps.Target>().FirstOrDefault(t => t.Path.Equals(current));
        if (again != null) _target.SelectedItem = again;
        else SelectTarget(Starting ? CompanionGroup : CleanupGroup);
    }

    private void SelectTarget(string group)
    {
        var t = _target.Items.Cast<AppSteps.Target>().FirstOrDefault(x => string.Equals(x.GroupName, group, StringComparison.OrdinalIgnoreCase))
                ?? _target.Items.Cast<AppSteps.Target>().FirstOrDefault();
        if (t != null) _target.SelectedItem = t;
    }

    private void OnTargetChanged()
    {
        LoadRemovable();
        Populate();
    }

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
                !e.InConfig ? "" : _removable.Contains(e.Name) ? "✓ in this group" : "✓",
            })
            {
                Tag = row,
                ToolTipText = e.Closable ? e.Path ?? e.Name : $"{e.Path}\nShared runtime: closes with the app that uses it.",
            };
            if (!CanTick(row)) item.ForeColor = Theme.Muted;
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
                    ForeColor = Theme.Muted,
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
        _add.Enabled = Target != null && (Starting ? ticked.Count > 0 : ticked.Any(e => !e.InConfig));
        _remove.Enabled = !Starting && ticked.Any(e => e.InConfig && _removable.Contains(e.Name));
    }

    private void LoadRemovable()
    {
        // Remove works on one-line stop rules in a group (not in a profile phase, where names repeat).
        if (Target?.GroupName is not { } group) { _removable = new(StringComparer.OrdinalIgnoreCase); return; }
        try { _removable = ConfigEditor.RemovableStopProcesses(_configPath, group); }
        catch (Exception ex) { Log.Warn($"Scan: couldn't read {group} rules: {ex.Message}"); _removable = new(StringComparer.OrdinalIgnoreCase); }
    }

    private void RemoveTicked()
    {
        var picked = Ticked().Where(e => e.InConfig && _removable.Contains(e.Name)).ToList();
        if (picked.Count == 0 || Target?.GroupName is not { } targetGroup) return;
        var list = string.Join("\n", picked.Select(e => $"  • {NameAndProcess(e)}"));
        if (MessageBox.Show(this,
                $"Stop managing these? Their rules are removed from \"{targetGroup}\", so they'll keep running during flights.\n\n{list}\n\n" +
                "Your config is backed up first.",
                "RampStart", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        try
        {
            var n = ConfigEditor.RemoveStopEntries(_configPath, targetGroup, picked.Select(e => e.Name).ToList());
            _onConfigChanged();
            var cfg = _getConfig();
            var stillManaged = cfg is null ? new HashSet<string>() : ProcessScanner.ReferencedProcessNames(cfg);
            _entries = _entries.Select(e => picked.Any(p => p.Name == e.Name) ? e with { InConfig = stillManaged.Contains(e.Name) } : e).ToList();
            LoadRemovable();
            Populate();
            _status.Text = $"Removed {n} rule(s) from {targetGroup}. Config reloaded.";
        }
        catch (Exception ex)
        {
            Log.Error("Removing stop rules failed", ex);
            MessageBox.Show(this, ex.Message, "RampStart – couldn't update config", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AddTicked()
    {
        if (Target is not { } target) return;
        if (Starting) { AddStartSteps(target); return; }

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
                $"Add these to {target.Label}? They'll be closed before each flight and restarted afterwards.\n\n{list}\n\n" +
                "Your config is backed up first.",
                "RampStart", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        if (Add(target, normal.Select(AppSteps.Stop).ToList()))
            _entries = _entries.Select(e => normal.Any(n => n.Name == e.Name) ? e with { InConfig = true } : e).ToList();
        LoadRemovable();
        Populate();
    }

    /// <summary>Start steps for the ticked apps, filled in from the running processes.</summary>
    private void AddStartSteps(AppSteps.Target target)
    {
        var picked = Ticked().ToList();
        if (picked.Count == 0) return;
        var steps = new List<AppSteps.Step>();
        var problems = new List<string>();
        var already = StartedIn(target);
        foreach (var e in picked)
        {
            if (already.Contains(e.Name)) { problems.Add($"{e.DisplayName}: already started in {target.Label}"); continue; }
            if (AppSteps.Start(e, out var problem) is { } step) steps.Add(step);
            else if (problem != null) problems.Add(problem);
        }
        var notes = problems.Count == 0 ? "" : "\n\nSkipped:\n" + string.Join("\n", problems.Select(p => $"  • {p}"));
        if (steps.Count == 0)
        {
            MessageBox.Show(this, $"Nothing to add.{notes}", "RampStart", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var admin = steps.Any(s => s.Comment != null)
            ? "\n\nApps that run as administrator are added switched off: set them up to start through a scheduled task, then enable them."
            : "";
        var list = string.Join("\n", steps.Select(s => $"  • {s.Name}{(s.Comment != null ? " (off – runs as administrator)" : "")}"));
        if (MessageBox.Show(this,
                $"Add start steps for these to {target.Label}?\n\n{list}{admin}{notes}\n\nYour config is backed up first. " +
                "Fine-tune them (window, close after flight…) in Edit config.",
                "RampStart", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        if (Add(target, steps))
            _entries = _entries.Select(e => steps.Any(s => s.Name == e.DisplayName) ? e with { InConfig = true } : e).ToList();
        Populate();
    }

    /// <summary>Process names already started by a launch step in the target.</summary>
    private HashSet<string> StartedIn(AppSteps.Target target)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cfg = _getConfig();
        if (cfg is null) return set;
        List<Core.Actions.ActionBase>? list = null;
        var seg = target.Path.Segments;
        if (target.GroupName is { } g) cfg.Groups.TryGetValue(g, out list);
        else if (seg.Count == 3 && seg[1] is int i && i < cfg.Profiles.Count)
            list = (string)seg[2] switch
            {
                "preFlight" => cfg.Profiles[i].PreFlight,
                "inFlight" => cfg.Profiles[i].InFlight,
                _ => cfg.Profiles[i].PostFlight,
            };
        foreach (var a in (IEnumerable<Core.Actions.ActionBase>?)list ?? Array.Empty<Core.Actions.ActionBase>())
            if (a is Core.Actions.LaunchAction l)
            {
                if (!string.IsNullOrWhiteSpace(l.ProcessName)) set.Add(l.ProcessName);
                if (!string.IsNullOrWhiteSpace(l.Path)) set.Add(Path.GetFileNameWithoutExtension(Core.Engine.ActionContext.Unquote(l.Path)));
            }
        return set;
    }

    private bool Add(AppSteps.Target target, IReadOnlyList<AppSteps.Step> steps)
    {
        try
        {
            var stamp = $"added from Scan, {DateTime.Now:yyyy-MM-dd}";
            // One call per distinct comment, so each step keeps its own note.
            foreach (var group in steps.GroupBy(s => s.Comment))
                ConfigEditor.AddSteps(_configPath, target.Path, group.Select(s => s.Json).ToList(),
                    group.Key is null ? stamp : $"{stamp}: {group.Key}");
            _onConfigChanged();
            _status.Text = $"Added {steps.Count} step(s) to {target.Label}. Config reloaded.";
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Adding steps from Scan failed", ex);
            MessageBox.Show(this, ex.Message, "RampStart – couldn't update config", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    /// <summary>"Outlook Background (olkBg)", or just the process name when that's all there is.</summary>
    private static string NameAndProcess(ScanEntry e) =>
        e.DisplayName.Equals(e.Name, StringComparison.OrdinalIgnoreCase) ? e.Name : $"{e.DisplayName} ({e.Name})";

    private static string Fmt(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} GB"
        : $"{bytes / (double)(1L << 20):0} MB";
}
