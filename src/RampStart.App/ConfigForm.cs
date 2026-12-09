using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RampStart.Core;
using RampStart.Core.Actions;
using RampStart.Core.Config;
using RampStart.Core.Engine;
using RampStart.Core.Win32;

namespace RampStart.App;

/// <summary>
/// Structured editor for rampstart.jsonc. It edits the file's text surgically (see JsoncDocument),
/// so comments, blank lines and layout survive. Fields come from the action classes by reflection,
/// so a new action type or setting appears here without UI work. Nothing is written until Save,
/// and Save refuses a config that wouldn't load.
/// </summary>
internal sealed class ConfigForm : Form
{
    private enum NodeKind { Settings, Dcs, General, Groups, Group, Profiles, Profile, Phase, Action }

    private sealed record NodeInfo(NodeKind Kind, JPath Path)
    {
        public string Key => $"{Kind}:{Path}";
    }

    private static readonly (string Key, string Label)[] Phases =
    {
        ("preFlight", "Pre-flight"), ("inFlight", "In-flight"), ("postFlight", "Post-flight"),
    };

    private readonly string _path;
    private readonly Action _onSaved;
    private readonly Action<string> _openFile;
    private readonly Func<bool> _sessionRunning;
    private bool _testing;

    private JsoncDocument _doc;
    private string _savedText;
    private DateTime _savedStampUtc;
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private Action? _pendingCommit;
    private bool _building;

    // ---- controls
    private readonly TreeView _tree = new()
    {
        Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true,
        ShowLines = false, FullRowSelect = true, BorderStyle = BorderStyle.None,
    };
    private readonly Label _heading = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 30, Padding = new Padding(10, 10, 10, 0),
        Font = new Font(SystemFonts.MessageBoxFont ?? Control.DefaultFont, FontStyle.Bold),
    };
    /// <summary>The step's trailing // comment, or a one-line description of the item.</summary>
    private readonly Label _subtitle = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 24, Padding = new Padding(10, 2, 10, 0),
        ForeColor = SystemColors.GrayText, AutoEllipsis = true,
    };
    private readonly LinkLabel _helpLink = new() { Text = "Help", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right };
    private readonly Panel _fieldsHost = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(10, 6, 10, 6) };
    private readonly TableLayoutPanel _fields = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
    };
    private string _helpTitle = "";
    private string _helpText = "";
    private Form? _helpWindow;
    private bool _showAllFields;
    private readonly ToolTip _tips = new() { AutoPopDelay = 30000, InitialDelay = 300 };
    private readonly LinkLabel _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private string _statusDetail = "";
    /// <summary>Problems from the last validation, with locations where known.</summary>
    private IReadOnlyList<ConfigProblem> _problems = Array.Empty<ConfigProblem>();
    /// <summary>The fields on show: their labels and editors by key, and the object they edit.</summary>
    private readonly Dictionary<string, (Label Label, Control Editor, string Tip)> _fieldRows = new(StringComparer.OrdinalIgnoreCase);
    private JPath? _fieldsPath;
    private readonly ContextMenuStrip _problemMenu = new();

    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top, Padding = new Padding(6, 2, 6, 2) };
    private readonly ToolStripDropDownButton _add = new("+ Add");
    private readonly ToolStripButton _undoButton = new("Undo") { ToolTipText = "Undo (Ctrl+Z)" };
    private readonly ToolStripButton _redoButton = new("Redo") { ToolTipText = "Redo (Ctrl+Y)" };
    private readonly ContextMenuStrip _treeMenu = new();
    private TreeNode? _dropTarget;

    private readonly Button _save = new() { Text = "Save", AutoSize = true };
    private readonly Button _revert = new() { Text = "Revert", AutoSize = true };
    private readonly Button _openText = new() { Text = "Open as text", AutoSize = true };
    private readonly Button _close = new() { Text = "Close", AutoSize = true };

    private static readonly Lazy<string> Reference = new(LoadReference);

    public ConfigForm(string path, Action onSaved, Action<string> openFile, Func<bool> sessionRunning)
    {
        _path = path;
        _onSaved = onSaved;
        _openFile = openFile;
        _sessionRunning = sessionRunning;
        _savedText = File.ReadAllText(path);
        _savedStampUtc = File.GetLastWriteTimeUtc(path);
        _doc = new JsoncDocument(_savedText); // throws JsoncException if the file can't be parsed

        Text = "RampStart config";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1100, 720);
        MinimumSize = new Size(800, 480);
        KeyPreview = true;

        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _fieldsHost.Controls.Add(_fields);

        // Right-hand side: heading (with a Help link), subtitle, then the fields.
        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_fieldsHost);
        right.Controls.Add(_subtitle);
        right.Controls.Add(_heading);
        _heading.Controls.Add(_helpLink);
        _heading.Resize += (_, _) => _helpLink.Location = new Point(_heading.Width - _helpLink.Width - 12, 10);
        _helpLink.LinkClicked += (_, _) => ShowHelp();

        var split = new SplitContainer { Dock = DockStyle.Fill };
        split.Panel1.Controls.Add(_tree);
        split.Panel2.Controls.Add(right);

        // Toolbar: Add (step / group / profile), Undo, Redo. Everything else is on the tree's right-click menu.
        _tools.Items.AddRange(new ToolStripItem[] { _add, new ToolStripSeparator(), _undoButton, _redoButton });
        _add.DropDownOpening += (_, _) => FillAddMenu(_add.DropDownItems);
        _add.DropDownItems.Add("(none)"); // so the arrow shows before the first opening
        _undoButton.Click += (_, _) => Undo();
        _redoButton.Click += (_, _) => Redo();

        _tree.ItemHeight = (int)(_tree.Font.Height * 1.6);
        _tree.ContextMenuStrip = _treeMenu;
        _treeMenu.Opening += (_, e) => e.Cancel = !FillTreeMenu();
        _tree.NodeMouseClick += (_, e) => { if (e.Button == MouseButtons.Right) _tree.SelectedNode = e.Node; };
        SetUpDragAndDrop();

        _save.Click += (_, _) => Save();
        _revert.Click += (_, _) => Revert();
        _openText.Click += (_, _) => _openFile(_path);
        _tips.SetToolTip(_openText, _path);
        _close.Click += (_, _) => Close();
        _status.LinkClicked += (_, _) =>
        {
            if (_problems.Count == 1) GoTo(_problems[0]);
            else if (_problems.Count > 1)
            {
                // Several: let the user pick which one to go to.
                _problemMenu.Items.Clear();
                foreach (var pr in _problems)
                {
                    var problem = pr;
                    _problemMenu.Items.Add(FriendlyProblem(problem), null, (_, _) => GoTo(problem));
                }
                _problemMenu.Show(_status, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
            }
            else if (_statusDetail.Length > 0)
                MessageBox.Show(this, _statusDetail, "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false };
        buttons.Controls.AddRange(new Control[] { _close, _save, _revert, _openText });
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, AutoSize = true, Padding = new Padding(6) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_status, 0, 0);
        bottom.Controls.Add(buttons, 1, 0);

        Controls.Add(split);
        Controls.Add(_tools);
        Controls.Add(bottom);

        _tree.BeforeSelect += (_, _) => { if (!_building) CommitPending(); };
        _tree.AfterSelect += (_, _) => { if (!_building) ShowSelected(); };

        Load += (_, _) =>
        {
            split.SplitterDistance = 340;
        };

        BuildTree(null);
        Revalidate();
        UpdateChrome();
    }

    // ================================================================ tree

    private NodeInfo? Selected => _tree.SelectedNode?.Tag as NodeInfo;
    private JObject RootObject => _doc.Root as JObject ?? throw new InvalidOperationException("The config isn't a JSON object.");

    private void BuildTree(string? selectKey)
    {
        selectKey ??= Selected?.Key;
        var expanded = new HashSet<string>();
        foreach (var n in AllNodes()) if (n.IsExpanded && n.Tag is NodeInfo i) expanded.Add(i.Key);
        var first = _tree.Nodes.Count == 0;

        _building = true;
        _tree.BeginUpdate();
        try
        {
            _tree.Nodes.Clear();
            var root = RootObject;

            var settings = Node("Settings", new NodeInfo(NodeKind.Settings, JPath.Root));
            settings.Nodes.Add(Node("DCS", new NodeInfo(NodeKind.Dcs, new JPath("dcs"))));
            settings.Nodes.Add(Node("General", new NodeInfo(NodeKind.General, new JPath("general"))));
            _tree.Nodes.Add(settings);

            var groups = Node("Groups", new NodeInfo(NodeKind.Groups, new JPath("groups")));
            if (root["groups"] is JObject g)
                foreach (var p in g.Properties)
                {
                    var path = new JPath("groups", p.Name);
                    var gn = Node("", new NodeInfo(NodeKind.Group, path));
                    if (p.Value is JArray items) AddActions(gn, path, items);
                    groups.Nodes.Add(gn);
                }
            _tree.Nodes.Add(groups);

            var profiles = Node("Profiles", new NodeInfo(NodeKind.Profiles, new JPath("profiles")));
            if (root["profiles"] is JArray ps)
                for (var i = 0; i < ps.Items.Count; i++)
                {
                    var ppath = new JPath("profiles", i);
                    var pn = Node("", new NodeInfo(NodeKind.Profile, ppath));
                    var pobj = ps.Items[i] as JObject;
                    foreach (var (key, _) in Phases)
                    {
                        var phasePath = ppath.Append(key);
                        var phase = Node("", new NodeInfo(NodeKind.Phase, phasePath));
                        if (pobj?[key] is JArray items) AddActions(phase, phasePath, items);
                        pn.Nodes.Add(phase);
                    }
                    profiles.Nodes.Add(pn);
                }
            _tree.Nodes.Add(profiles);

            RefreshLabels();

            TreeNode? select = null;
            foreach (var n in AllNodes())
            {
                if (n.Tag is not NodeInfo info) continue;
                if (first ? n.Level == 0 || info.Kind is NodeKind.Profile : expanded.Contains(info.Key)) n.Expand();
                if (info.Key == selectKey) select = n;
            }
            if (select != null) { select.EnsureVisible(); }
            _tree.SelectedNode = select ?? _tree.Nodes[0];
        }
        finally
        {
            _tree.EndUpdate();
            _building = false;
        }
        ShowSelected();
    }

    private static TreeNode Node(string text, NodeInfo info) => new(text) { Tag = info };

    private static void AddActions(TreeNode parent, JPath arrayPath, JArray items)
    {
        for (var i = 0; i < items.Items.Count; i++)
            parent.Nodes.Add(Node("", new NodeInfo(NodeKind.Action, arrayPath.Append(i))));
    }

    private IEnumerable<TreeNode> AllNodes()
    {
        var stack = new Stack<TreeNode>(_tree.Nodes.Cast<TreeNode>().Reverse());
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            foreach (var c in n.Nodes.Cast<TreeNode>().Reverse()) stack.Push(c);
        }
    }

    /// <summary>Recompute every node's text and colour from the document (paths don't change).</summary>
    private void RefreshLabels()
    {
        foreach (var n in AllNodes())
        {
            if (n.Tag is not NodeInfo info) continue;
            var node = _doc.Find(info.Path);
            string text;
            var disabled = false;
            string? tip = null;
            switch (info.Kind)
            {
                case NodeKind.Group:
                    text = $"{info.Path.Last}  ({(node as JArray)?.Items.Count ?? 0})";
                    break;
                case NodeKind.Profile:
                    text = (node as JObject)?.GetString("name") is { Length: > 0 } name ? name : $"Profile {(int)info.Path.Last + 1}";
                    break;
                case NodeKind.Phase:
                    var label = Phases.First(p => p.Key == (string)info.Path.Last).Label;
                    text = node is JArray a ? $"{label}  ({a.Items.Count})" : label;
                    break;
                case NodeKind.Action when node is JObject o:
                    text = ActionLabel(o);
                    disabled = o["enabled"] is JValue { Kind: JValueKind.False };
                    var stepType = o.GetString("type") ?? "?";
                    tip = StepTitles.GetValueOrDefault(stepType, stepType) +
                          (_doc.TrailingComment(o) is { } note ? $"\n// {note}" : "");
                    break;
                case NodeKind.Action:
                    text = "(not an object)";
                    break;
                default:
                    text = n.Text;
                    break;
            }
            if (disabled) text += "  (off)";
            if (n.Text != text) n.Text = text;
            n.ForeColor = disabled ? SystemColors.GrayText : SystemColors.WindowText;
            n.ToolTipText = tip ?? "";
        }
    }

    private static readonly string[] KeyFields =
        { "process", "processes", "device", "path", "command", "taskName", "ref", "preset", "serviceName", "title", "untilProcess", "seconds", "url" };

    private static string ActionLabel(JObject o)
    {
        var type = o.GetString("type") ?? "?";
        if (o.GetString("name") is { Length: > 0 } name) return name;
        if (string.Equals(type, "run", StringComparison.OrdinalIgnoreCase) && o.GetString("command") is { } cmd)
            return $"{cmd} {o.GetString("arguments")}".TrimEnd();
        foreach (var k in KeyFields)
            if (o[k] is { } v)
                return $"{type} {(v is JValue { String: { } s } ? s : JsoncDocument.Compact(v))}";
        return type;
    }

    // ================================================================ fields

    private static readonly Dictionary<string, string> StepTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launch"] = "Start a program", ["stop"] = "Stop a program", ["run"] = "Run a command",
        ["schtask"] = "Run a scheduled task", ["service"] = "Change a Windows service", ["window"] = "Arrange windows",
        ["wait"] = "Wait", ["optionsPreset"] = "DCS options preset", ["dcsUpdateCheck"] = "Check for a DCS update",
        ["group"] = "Run a group", ["audio"] = "Audio device",
    };

    private void ShowSelected()
    {
        _pendingCommit = null;
        _fields.SuspendLayout();
        var old = _fields.Controls.Cast<Control>().ToList();
        _fields.Controls.Clear();
        foreach (var ctl in old) ctl.Dispose();
        _fields.RowStyles.Clear();
        _fields.RowCount = 0;
        _fieldRows.Clear();
        _fieldsPath = null;
        _subtitle.Text = "";

        var info = Selected;
        try
        {
            switch (info?.Kind)
            {
                case NodeKind.Dcs:
                    SetHeading("DCS", "Where DCS lives and how it's started.", "dcs settings", Section("### `dcs`"));
                    AddFields(typeof(DcsSettings), "dcs", info.Path, () => EnsureObject(JPath.Root, "dcs", 0));
                    break;
                case NodeKind.General:
                    SetHeading("General", "", "general settings", Section("### `general`"));
                    AddFields(typeof(GeneralSettings), "general", info.Path, () => EnsureObject(JPath.Root, "general", 1));
                    break;
                case NodeKind.Profile:
                    SetHeading(_tree.SelectedNode!.Text, "Profile", "Profiles", Section("### Profile") + Blank + Section("## Conditions"));
                    AddFields(typeof(Profile), "profile", info.Path, null);
                    AddNote("To pick a headset or its audio devices from the lists, power the headset on first " +
                            "(and start its software): devices that are off aren't listed.");
                    break;
                case NodeKind.Phase:
                    SetHeading($"{_tree.SelectedNode!.Parent.Text} › {Phases.First(p => p.Key == (string)info.Path.Last).Label}",
                        "Steps run top to bottom.", "Profiles", Section("### Profile"));
                    AddNote("Right-click to add a step, or drag a program or shortcut here from Explorer or the desktop. " +
                            "Drag steps to reorder them or move them between phases and groups.");
                    break;
                case NodeKind.Group:
                    SetHeading($"{info.Path.Last}", "Group", "Groups", Section("### `group`"));
                    AddNote($"Runs wherever a \"Run a group\" step names \"{info.Path.Last}\". " +
                            "Right-click to add steps, rename it (those steps follow) or delete it. " +
                            "Drag a program or shortcut here from Explorer or the desktop to add a step that starts it.");
                    break;
                case NodeKind.Action when _doc.Find(info.Path) is JObject o:
                    var type = o.GetString("type") ?? "";
                    var comment = _doc.TrailingComment(o);
                    SetHeading(StepTitles.GetValueOrDefault(type, type), comment is null ? "" : $"// {comment}", $"\"{type}\" steps",
                        Section($"### `{type}`") + Blank + Section("## Common action keys") + Blank + Section("## Conditions"));
                    if (TypeRegistry.Actions.TryGetValue(type, out var t)) AddFields(t, type, info.Path, null);
                    else AddNote($"Unknown step type \"{type}\". Use Open as text to fix it.");
                    if (string.Equals(type, "service", StringComparison.OrdinalIgnoreCase)) AddServiceTasksRow(info.Path);
                    if (string.Equals(type, "launch", StringComparison.OrdinalIgnoreCase)) AddAppTasksRow(info.Path);
                    break;
                default:
                    var (title, note) = info?.Kind switch
                    {
                        NodeKind.Groups => ("Groups", "Reusable lists of steps. Right-click to add a group."),
                        NodeKind.Profiles => ("Profiles", "Fly uses the first profile whose \"Use when\" is true, so order matters. Drag to reorder; right-click to add."),
                        _ => ("Settings", "Select an item on the left to edit it."),
                    };
                    SetHeading(title, "", "the config file", Section("## Top level"));
                    AddNote(note);
                    break;
            }
        }
        catch (Exception ex)
        {
            AddNote($"Can't show this item: {ex.Message}");
        }
        MarkProblemFields();
        _fields.ResumeLayout();
        UpdateChrome();
    }

    /// <summary>
    /// Under a service step: whether RampStart's admin tasks for that service exist, and a button that
    /// creates (or removes) them through one UAC prompt.
    /// </summary>
    private void AddServiceTasksRow(JPath stepPath)
    {
        var status = new Label { AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(3, 12, 3, 3) };
        var setUp = new Button { AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        var remove = new LinkLabel { Text = "Remove admin tasks", AutoSize = true, Margin = new Padding(10, 11, 3, 3) };

        string? ServiceName() => (_doc.Find(stepPath) as JObject)?.GetString("serviceName");

        void UpdateRow()
        {
            var name = ServiceName();
            if (!ServiceTasks.IsValidName(name))
            {
                status.Text = "Fill in Service (its short name, e.g. WSearch) to set up the admin tasks it needs.";
                setUp.Text = "Set up admin tasks…";
                setUp.Enabled = remove.Visible = false;
                return;
            }
            setUp.Enabled = true;
            var exist = ServiceTasks.Exist(name!);
            status.Text = exist
                ? $"✓ Admin tasks for {name} are set up: RampStart changes it through them, without running as administrator."
                : $"Changing services needs admin rights. Set up admin tasks for {name} once (one UAC prompt) and RampStart uses " +
                  "them from then on. They live in Task Scheduler › RampStart and only run sc.exe start/stop/config for this service.";
            status.ForeColor = exist ? Color.ForestGreen : SystemColors.ControlText;
            setUp.Text = exist ? "Set up again…" : "Set up admin tasks…";
            remove.Visible = exist;
        }

        void RunHelper(bool create)
        {
            CommitPending();
            var name = ServiceName();
            if (!ServiceTasks.IsValidName(name)) { UpdateRow(); return; }
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Environment.ProcessPath!, $"{(create ? "--setup-service-tasks" : "--remove-service-tasks")} {name}")
                {
                    UseShellExecute = true,
                    Verb = "runas", // the UAC prompt
                });
                if (p is null) return;
                Cursor = Cursors.WaitCursor;
                p.WaitForExit();
                Cursor = Cursors.Default;
                var message = p.ExitCode switch
                {
                    0 => create ? $"Admin tasks for {name} set up." : $"Admin tasks for {name} removed.",
                    3 => $"There's no service called \"{name}\" on this PC. Check the name in Services (services.msc), the \"Service name\" line.",
                    _ => $"Couldn't {(create ? "set up" : "remove")} the admin tasks (code {p.ExitCode}). The log has the details.",
                };
                SetStatus(message, error: p.ExitCode != 0);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                SetStatus("Cancelled at the UAC prompt; nothing changed.", error: true);
            }
            finally { Cursor = Cursors.Default; }
            UpdateRow();
        }

        setUp.Click += (_, _) => RunHelper(create: true);
        remove.LinkClicked += (_, _) =>
        {
            if (Confirm($"Remove RampStart's admin tasks for {ServiceName()}? Service steps for it will then fail unless RampStart runs as administrator."))
                RunHelper(create: false);
        };
        UpdateRow();

        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 10, 0, 0), FlowDirection = FlowDirection.LeftToRight };
        panel.Controls.AddRange(new Control[] { status, setUp, remove });
        panel.SetFlowBreak(status, true);
        _fields.Controls.Add(panel, 0, _fields.RowCount);
        _fields.SetColumnSpan(panel, 2);
        _fields.RowCount++;
    }

    /// <summary>
    /// Run a copy of RampStart as administrator (UAC prompt) with the given arguments and wait for it.
    /// Returns its exit code, or null if the UAC prompt was cancelled.
    /// </summary>
    private int? RunElevatedHelper(string arguments)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            if (p is null) return 4;
            Cursor = Cursors.WaitCursor;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            SetStatus("Cancelled at the UAC prompt; nothing changed.", error: true);
            return null;
        }
        finally { Cursor = Cursors.Default; }
    }

    /// <summary>
    /// Under a "start a program" step: for apps that must run as administrator (VoiceAttack…), create RampStart's
    /// start and stop tasks for the step's Program through one UAC prompt, and point the step at them.
    /// </summary>
    private void AddAppTasksRow(JPath stepPath)
    {
        var startTask = (string proc) => AppTasks.TaskPath(proc, AppTasks.Op.Start);
        var stopTask = (string proc) => AppTasks.TaskPath(proc, AppTasks.Op.Stop);
        JObject? Step() => _doc.Find(stepPath) as JObject;
        string? Exe()
        {
            var raw = Step()?.GetString("path");
            return string.IsNullOrWhiteSpace(raw) ? null : ActionContext.Unquote(Environment.ExpandEnvironmentVariables(raw));
        }
        bool UsesOurTasks(string proc) =>
            string.Equals(Step()?.GetString("taskName"), startTask(proc), StringComparison.OrdinalIgnoreCase);

        var exe = Exe();
        var name = exe is null ? null : AppTasks.ProcessNameOf(exe);
        var exists = name != null && AppTasks.IsValidName(name) && AppTasks.Exist(name);
        var inUse = exists && UsesOurTasks(name!);

        var status = new Label { AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(3, 12, 3, 3) };
        var setUp = new Button { AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        var remove = new LinkLabel { Text = "Remove admin tasks", AutoSize = true, Margin = new Padding(10, 11, 3, 3), Visible = exists };
        if (inUse)
        {
            status.Text = $"✓ Started and closed as administrator through RampStart's admin tasks for {name} (Task Scheduler › RampStart).";
            status.ForeColor = Color.ForestGreen;
            setUp.Text = "Set up again…";
        }
        else
        {
            status.Text = "Does this app have to run as administrator? RampStart can start and close it through two admin tasks " +
                          "it creates for the Program above (one UAC prompt).";
            status.ForeColor = SystemColors.GrayText;
            setUp.Text = exists ? "Use its admin tasks" : "Set up admin tasks…";
        }

        void PointStepAtTasks(string n) => ApplyEdit(d =>
        {
            d.SetProperty(stepPath, "via", JsoncDocument.Quote("scheduledTask"));
            d.SetProperty(stepPath, "taskName", JsoncDocument.Quote(startTask(n)));
            d.SetProperty(stepPath, "closeMethod", JsoncDocument.Quote("scheduledTask"));
            d.SetProperty(stepPath, "closeTaskName", JsoncDocument.Quote(stopTask(n)));
        });

        setUp.Click += (_, _) =>
        {
            CommitPending();
            var path = Exe();
            if (AppTasks.CheckExe(path) is { } problem) { SetStatus($"Can't set up admin tasks: {problem}.", error: true); return; }
            var n = AppTasks.ProcessNameOf(path!);
            if (!(AppTasks.Exist(n) && !UsesOurTasks(n) && setUp.Text == "Use its admin tasks"))
            {
                var writable = AppTasks.FolderIsWritable(path!);
                var warning = writable
                    ? $"\n\nNote: your account can write to {Path.GetDirectoryName(path)}. Anything running as you could replace " +
                      $"{Path.GetFileName(path)} there and so get administrator rights through this task. That's true of any task " +
                      "that starts it as administrator, including one made by hand; installing the app under Program Files avoids it."
                    : "";
                if (!Confirm($"Create admin tasks for {n}?\n\nStart: runs {path} as administrator, on your desktop.\n" +
                             $"Close: ends your copies of {n}.exe.\n\nWindows will ask for administrator approval once.{warning}"))
                    return;
                var code = RunElevatedHelper($"--setup-app-tasks \"{path}\"");
                if (code is null) return;
                if (code != 0)
                {
                    SetStatus($"Couldn't set up the admin tasks (code {code}). The log has the details.", error: true);
                    return;
                }
            }
            PointStepAtTasks(n);
            SetStatus($"Admin tasks for {n} set up; the step now uses them. Save to keep the change.", error: false);
            BeginInvoke(new Action(ShowSelected));
        };

        remove.LinkClicked += (_, _) =>
        {
            CommitPending();
            var path = Exe();
            if (path is null) return;
            var n = AppTasks.ProcessNameOf(path);
            if (!Confirm($"Remove RampStart's admin tasks for {n}? The step goes back to starting and closing it directly.")) return;
            var code = RunElevatedHelper($"--remove-app-tasks \"{n}\"");
            if (code is null) return;
            if (UsesOurTasks(n))
                ApplyEdit(d =>
                {
                    foreach (var key in new[] { "via", "taskName", "closeMethod", "closeTaskName" }) d.SetProperty(stepPath, key, null);
                });
            SetStatus(code == 0 ? $"Admin tasks for {n} removed." : $"Couldn't remove the admin tasks (code {code}). The log has the details.", error: code != 0);
            BeginInvoke(new Action(ShowSelected));
        };

        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 10, 0, 0), FlowDirection = FlowDirection.LeftToRight };
        panel.Controls.AddRange(new Control[] { status, setUp, remove });
        panel.SetFlowBreak(status, true);
        _fields.Controls.Add(panel, 0, _fields.RowCount);
        _fields.SetColumnSpan(panel, 2);
        _fields.RowCount++;
    }

    /// <summary>
    /// Run the selected step once, on its own, with the config as it is in the editor (saved or not).
    /// Anything it would normally undo after a flight is kept in a journal that's never written to disk,
    /// and the user is offered to put it back straight away.
    /// </summary>
    private async Task TestSelectedAsync()
    {
        CommitPending();
        if (_testing || Selected is not { Kind: NodeKind.Action } info) return;
        if (_sessionRunning())
        {
            MessageBox.Show(this, "A session is running. Test steps once it has ended.", "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        RampConfig cfg;
        try { cfg = ConfigLoader.LoadText(_doc.Text); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Fix the config first:\n\n{ex.Message}", "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var found = FindAction(cfg, info.Path);
        if (found is null)
        {
            SetStatus("Couldn't find that step in the config.", error: true);
            return;
        }
        var (action, profile, phase) = found.Value;

        var label = action.DisplayName;
        if (!Confirm($"Run \"{label}\" now?\n\nIt does exactly what the step does in a flight. Its \"Only when\" condition " +
                     "and delay are ignored. If it changes something RampStart would put back after a flight, you can put it back " +
                     "straight away afterwards."))
            return;

        var journal = new SessionJournal { InMemory = true, Profile = profile.Name };
        // Steps that wait (for a window, for DCS to exit…) give up after two minutes in a test.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ctx = new ActionContext(cfg, profile, journal, cts.Token) { Phase = phase };
        var lines = new List<string>();
        void Capture(LogLevel level, string line) { lock (lines) lines.Add(line); }

        _testing = true;
        UseWaitCursor = true;
        SetStatus($"Testing \"{label}\"…", error: false);
        Exception? failure = null;
        Log.Written += Capture;
        try
        {
            Log.Info($"=== Testing step from the editor: {label} ===");
            await Task.Run(() => action.ExecuteAsync(ctx));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            failure = new TimeoutException("still waiting after two minutes, so the test stopped");
            Log.Warn($"    test of {label} stopped after two minutes");
        }
        catch (Exception ex)
        {
            failure = ex;
            Log.Error($"    test of {label} failed", ex);
        }
        finally
        {
            Log.Written -= Capture;
            UseWaitCursor = false;
            _testing = false;
        }

        string output;
        lock (lines) output = string.Join("\n", lines.Skip(1).TakeLast(15).Select(l => l.Length > 13 ? l[13..] : l));
        var verdict = failure is null ? $"✓ \"{label}\" ran without errors." : $"✗ \"{label}\" failed: {failure.Message}";
        SetStatus(verdict, error: failure != null);

        if (journal.IsEmpty)
        {
            MessageBox.Show(this, $"{verdict}\n\n{output}", "RampStart – step test",
                MessageBoxButtons.OK, failure is null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return;
        }
        var undo = string.Join("\n", journal.Items.AsEnumerable().Reverse().Select(i => $"  • {ProgressTracker.Capitalise(i.Label)}"));
        if (MessageBox.Show(this, $"{verdict}\n\n{output}\n\nPut back what it changed now? (this also tests the undo)\n{undo}",
                "RampStart – step test", MessageBoxButtons.YesNo, failure is null ? MessageBoxIcon.Question : MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        UseWaitCursor = true;
        try
        {
            lines.Clear();
            Log.Written += Capture;
            await Task.Run(() => SessionRunner.RestoreAsync(journal));
        }
        finally
        {
            Log.Written -= Capture;
            UseWaitCursor = false;
        }
        lock (lines) output = string.Join("\n", lines.Select(l => l.Length > 13 ? l[13..] : l));
        var failed = lines.Any(l => l.Contains("[ERROR]") || l.Contains("[WARN ]"));
        MessageBox.Show(this, $"{(failed ? "Put back, with problems:" : "✓ Put back.")}\n\n{output}", "RampStart – step test",
            MessageBoxButtons.OK, failed ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>The step at a tree path in a loaded config, with the profile and phase to run it under.</summary>
    private static (ActionBase Action, Profile Profile, FlightPhase Phase)? FindAction(RampConfig cfg, JPath path)
    {
        var s = path.Segments;
        if (cfg.Profiles.Count == 0) return null;
        if (s.Count == 3 && s[0] is "groups" && s[1] is string g && s[2] is int i &&
            cfg.Groups.FirstOrDefault(kv => string.Equals(kv.Key, g, StringComparison.OrdinalIgnoreCase)).Value is { } list && i < list.Count)
            return (list[i], cfg.Profiles[0], FlightPhase.PreFlight);
        if (s.Count == 4 && s[0] is "profiles" && s[1] is int p && p < cfg.Profiles.Count && s[2] is string phase && s[3] is int j)
        {
            var profile = cfg.Profiles[p];
            var (steps, ph) = phase switch
            {
                "inFlight" => (profile.InFlight, FlightPhase.InFlight),
                "postFlight" => (profile.PostFlight, FlightPhase.PostFlight),
                _ => (profile.PreFlight, FlightPhase.PreFlight),
            };
            return j < steps.Count ? (steps[j], profile, ph) : null;
        }
        return null;
    }

    private void SetHeading(string title, string subtitle, string helpTitle, string helpText)
    {
        _heading.Text = title;
        _subtitle.Text = subtitle;
        _helpTitle = helpTitle;
        _helpText = helpText;
        _helpLink.Visible = helpText.Length > 0;
        if (_helpWindow is { IsDisposed: false, Visible: true }) ShowHelp(); // keep an open help window in step
    }

    /// <summary>The config reference for the selected item, in a small window that stays open.</summary>
    private void ShowHelp()
    {
        if (_helpWindow is null || _helpWindow.IsDisposed)
        {
            _helpWindow = new Form
            {
                Size = new Size(560, 520), StartPosition = FormStartPosition.Manual, ShowInTaskbar = false,
                MinimizeBox = false, Owner = this, Icon = this.Icon,
            };
            _helpWindow.Location = new Point(Math.Max(0, Right - _helpWindow.Width), Top + 60);
            _helpWindow.Controls.Add(new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, WordWrap = true, TabStop = false,
            });
        }
        _helpWindow.Text = $"Help – {_helpTitle}";
        var box = (TextBox)_helpWindow.Controls[0];
        box.Text = _helpText;
        box.Select(0, 0);
        if (!_helpWindow.Visible) _helpWindow.Show(this);
    }

    /// <summary>Keys holding a single file or folder path.</summary>
    private static readonly HashSet<string> PathKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "workingDirectory", "restorePath", "presetFile", "installPath", "savedGames", "executable", "command", "undoCommand",
    };

    private const string Blank = "\r\n\r\n";

    private void AddNote(string text)
    {
        var l = new Label { Text = text, AutoSize = true, MaximumSize = new Size(600, 0), Margin = new Padding(3, 8, 3, 3) };
        _fields.Controls.Add(l, 0, _fields.RowCount);
        _fields.SetColumnSpan(l, 2);
        _fields.RowCount++;
    }

    /// <summary>Public settable config properties of a settings/profile/action class, in a sensible order.</summary>
    private static IEnumerable<(PropertyInfo Prop, string Key)> ConfigProperties(Type t)
    {
        var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
            .Where(p => p.Name != nameof(ActionBase.Type) && p.Name != nameof(RampConfig.Schema))
            .Where(p => p.PropertyType != typeof(List<ActionBase>)) // phases are tree nodes
            .ToList();
        // Name first, then the type's own settings, then the common ones from the base class.
        var ordered = props
            .OrderBy(p => p.Name == "Name" ? 0 : p.DeclaringType == t ? 1 : 2)
            .ThenBy(p => p.MetadataToken);
        foreach (var p in ordered)
            yield return (p, p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name));
    }

    /// <param name="scope">Catalog scope for labels and help: the step type, "profile", "dcs" or "general".</param>
    /// <param name="ensure">Creates the object if it's missing (e.g. no "general" yet) and returns its path.</param>
    private void AddFields(Type t, string scope, JPath objectPath, Func<JPath>? ensure)
    {
        object? defaults = null;
        try { defaults = Activator.CreateInstance(t); } catch { }

        // The main fields: the type's key fields plus anything already set. The rest sit behind "More settings".
        var main = new List<(PropertyInfo Prop, string Key, FieldMeta Meta)>();
        var more = new List<(PropertyInfo Prop, string Key, FieldMeta Meta)>();
        var obj = _doc.Find(objectPath) as JObject;
        foreach (var (prop, key) in ConfigProperties(t))
        {
            var meta = FieldCatalog.Get(scope, key);
            var hasProblem = _problems.Any(p => p.Key != null && p.Path != null && p.Path.Equals(objectPath) &&
                                                string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            (meta.Key || hasProblem || obj?[key] != null ? main : more).Add((prop, key, meta));
        }

        foreach (var f in main) AddField(scope, f.Prop, f.Key, f.Meta, objectPath, ensure, defaults);
        if (more.Count == 0) return;

        var toggle = new LinkLabel
        {
            Text = _showAllFields ? "▾ Fewer settings" : $"▸ More settings ({more.Count})",
            AutoSize = true, Margin = new Padding(3, 10, 3, 6),
        };
        toggle.LinkClicked += (_, _) =>
        {
            CommitPending();
            _showAllFields = !_showAllFields;
            ShowSelected();
        };
        _fields.Controls.Add(toggle, 0, _fields.RowCount);
        _fields.SetColumnSpan(toggle, 2);
        _fields.RowCount++;
        if (_showAllFields)
            foreach (var f in more) AddField(scope, f.Prop, f.Key, f.Meta, objectPath, ensure, defaults);
    }

    private void AddField(string scope, PropertyInfo prop, string key, FieldMeta meta, JPath objectPath, Func<JPath>? ensure, object? defaults)
    {
        var current = (_doc.Find(objectPath) as JObject)?[key];
        var def = defaults is null ? null : SafeGet(prop, defaults);
        var label = new Label { Text = meta.Label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 14, 3) };
        var editor = (scope, key) switch
        {
            ("audio", "device") => CreateAudioDevicePicker(objectPath, key, current, null),
            ("profile", "playbackDevice") => CreateAudioDevicePicker(objectPath, key, current, AudioFlow.Playback),
            ("profile", "microphoneDevice") => CreateAudioDevicePicker(objectPath, key, current, AudioFlow.Microphone),
            ("profile", "when") => CreateWhenEditor(prop.PropertyType, key, current, def, objectPath),
            _ => CreateEditor(prop.PropertyType, key, current, def, objectPath, ensure),
        };
        editor.Margin = new Padding(3, 4, 3, 4);
        editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        var tip = (meta.Help.Length > 0 ? meta.Help + "\n\n" : "") + $"{key}: {DescribeType(prop.PropertyType, def)}";
        _tips.SetToolTip(label, tip);
        _tips.SetToolTip(editor, tip);
        _fields.Controls.Add(label, 0, _fields.RowCount);
        _fields.Controls.Add(editor, 1, _fields.RowCount);
        _fields.RowCount++;
        _fieldRows[key] = (label, editor, tip);
        _fieldsPath = objectPath;
    }

    private static object? SafeGet(PropertyInfo p, object o)
    {
        try { return p.GetValue(o); } catch { return null; }
    }

    private static string DescribeType(Type t, object? def)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        var kind = u == typeof(bool) ? "true / false"
            : u.IsEnum ? string.Join(" | ", Enum.GetNames(u).Select(JsonNamingPolicy.CamelCase.ConvertName))
            : u == typeof(string) ? "text"
            : IsNumber(u) ? "number"
            : "JSON";
        return def is null or "" ? kind : $"{kind}; default {DefaultText(def)}";
    }

    private static string DefaultText(object? def) => def switch
    {
        null => "none",
        bool b => b ? "true" : "false",
        Enum e => JsonNamingPolicy.CamelCase.ConvertName(e.ToString()),
        string s => s.Length == 0 ? "none" : s,
        System.Collections.ICollection { Count: 0 } => "none",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => def.ToString() ?? "",
    };

    private static bool IsNumber(Type t) =>
        t == typeof(int) || t == typeof(long) || t == typeof(double) || t == typeof(float) || t == typeof(decimal);

    private Control CreateEditor(Type propType, string key, JNode? current, object? def, JPath objectPath, Func<JPath>? ensure)
    {
        var u = Nullable.GetUnderlyingType(propType) ?? propType;

        // Write (or with null, remove) this key, creating the parent object first if needed.
        bool Write(string? json) => ApplyEdit(d =>
        {
            var path = d.Find(objectPath) is JObject ? objectPath : ensure?.Invoke() ?? objectPath;
            d.SetProperty(path, key, json);
        });

        if (u == typeof(bool) || u.IsEnum)
        {
            var values = u == typeof(bool) ? new[] { "true", "false" } : Enum.GetNames(u).Select(JsonNamingPolicy.CamelCase.ConvertName).ToArray();
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            combo.Items.Add($"default ({DefaultText(def)})");
            combo.Items.AddRange(values.Cast<object>().ToArray());
            var currentText = current switch
            {
                JValue { Kind: JValueKind.True } => "true",
                JValue { Kind: JValueKind.False } => "false",
                JValue { String: { } s } => s,
                null => null,
                _ => JsoncDocument.Compact(current),
            };
            var index = currentText is null ? 0
                : Array.FindIndex(values, v => string.Equals(v, currentText, StringComparison.OrdinalIgnoreCase)) + 1;
            if (index <= 0 && currentText != null)
            {
                combo.Items.Add(currentText); // keep an unexpected value visible rather than hiding it
                index = combo.Items.Count - 1;
            }
            combo.SelectedIndex = index;
            combo.SelectionChangeCommitted += (_, _) =>
            {
                var i = combo.SelectedIndex;
                var json = i <= 0 ? null : u == typeof(bool) ? values[i - 1] : JsoncDocument.Quote((string)combo.Items[i]!);
                Write(json);
            };
            return combo;
        }

        var simple = u == typeof(string) || IsNumber(u);
        var box = new TextBox();
        if (!simple)
        {
            box.Multiline = true;
            box.Height = box.Font.Height * 3 + 8;
            box.ScrollBars = ScrollBars.Vertical;
            box.Font = new Font(FontFamily.GenericMonospace, box.Font.Size);
            box.PlaceholderText = "JSON, e.g. { \"type\": \"process\", \"name\": \"VarjoBase\" }";
        }
        else if (def is not (null or "")) box.PlaceholderText = $"default: {DefaultText(def)}";

        var original = current switch
        {
            null => "",
            JValue { String: { } s } when simple => s,
            JValue v when simple => v.Raw,
            _ => JsoncDocument.Compact(current),
        };
        box.Text = original;

        void Commit()
        {
            _pendingCommit = null;
            var text = u == typeof(string) ? box.Text : box.Text.Trim();
            if (text == original) return;
            string? json;
            if (text.Trim().Length == 0) json = null;
            else if (u == typeof(string))
            {
                // "Copy as path" in Explorer adds quotes; they aren't part of a path.
                var value = PathKeys.Contains(key) ? ActionContext.Unquote(box.Text) : box.Text;
                if (value != box.Text) box.Text = value;
                json = JsoncDocument.Quote(value);
                text = value;
            }
            else if (IsNumber(u))
            {
                if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ||
                    ((u == typeof(int) || u == typeof(long)) && d != Math.Floor(d)))
                {
                    SetStatus($"{key}: \"{text}\" isn't a {(u == typeof(int) || u == typeof(long) ? "whole number" : "number")}", error: true);
                    box.Text = original;
                    return;
                }
                json = JsoncDocument.Literal(d);
            }
            else
            {
                try { json = JsoncDocument.Compact(JsoncDocument.Parse(text)); }
                catch (JsoncException ex)
                {
                    SetStatus($"{key}: {ex.Message}", error: true);
                    return; // leave the text for the user to fix
                }
            }
            if (Write(json)) original = text;
        }

        box.TextChanged += (_, _) => _pendingCommit = Commit;
        box.Leave += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && (simple || e.Control)) { Commit(); e.SuppressKeyPress = true; }
            if (e.KeyCode == Keys.Escape) { box.Text = original; _pendingCommit = null; e.SuppressKeyPress = true; }
        };
        return box;
    }

    /// <summary>What the audio device picker lists: one connected device.</summary>
    private sealed record AudioDeviceItem(AudioDevice Device)
    {
        public override string ToString() => $"{Device.FriendlyName}   ({Device.Flow.ToString().ToLowerInvariant()})";
    }

    /// <summary>
    /// An audio device field: type a name, or pick from the devices connected right now.
    /// With no fixed flow (the audio step), picking also sets the step's "flow" if it isn't set,
    /// so the name can't be ambiguous.
    /// </summary>
    private Control CreateAudioDevicePicker(JPath objectPath, string key, JNode? current, AudioFlow? fixedFlow)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 360 };
        var original = (current as JValue)?.String ?? "";
        var flowText = (_doc.Find(objectPath) as JObject)?.GetString("flow");
        AudioFlow? flow = fixedFlow ?? (Enum.TryParse<AudioFlow>(flowText, ignoreCase: true, out var f) ? f : null);
        try
        {
            foreach (var d in AudioDevices.List().Where(d => flow is null || d.Flow == flow).OrderBy(d => d.Flow).ThenBy(d => d.FriendlyName))
                combo.Items.Add(new AudioDeviceItem(d));
        }
        catch (Exception ex) { Log.Debug($"Listing audio devices: {ex.Message}"); }
        if (combo.Items.Count == 0) combo.Items.Add("(no connected devices found – is it powered on? Or type the name)");
        combo.Text = original;

        combo.SelectionChangeCommitted += (_, _) =>
        {
            if (combo.SelectedItem is not AudioDeviceItem { Device: var d }) return;
            _pendingCommit = null;
            original = d.FriendlyName;
            ApplyEdit(doc =>
            {
                doc.SetProperty(objectPath, key, JsoncDocument.Quote(d.FriendlyName));
                if (flow is null)
                    doc.SetProperty(objectPath, "flow", JsoncDocument.Literal(d.Flow));
            });
            BeginInvoke(new Action(ShowSelected)); // show the plain name (and flow) in the fields
        };

        void Commit()
        {
            _pendingCommit = null;
            if (combo.SelectedItem is AudioDeviceItem) return; // handled above
            var text = combo.Text.Trim();
            if (text == original || text.StartsWith("(no connected", StringComparison.Ordinal)) return;
            if (ApplyEdit(doc => doc.SetProperty(objectPath, key, text.Length == 0 ? null : JsoncDocument.Quote(text))))
                original = text;
        }
        combo.TextUpdate += (_, _) => _pendingCommit = Commit;
        combo.Leave += (_, _) => Commit();
        combo.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { Commit(); e.SuppressKeyPress = true; } };
        return combo;
    }

    /// <summary>A connected USB device in the "Use when" picker.</summary>
    private sealed record UsbDeviceItem(UsbDevice Device)
    {
        public override string ToString() => $"{Device.Name}   ({Device.VidPid.Replace("&", " ")})";
    }

    /// <summary>
    /// The profile's "Use when": the condition as JSON, plus a list of the USB devices plugged in now.
    /// Picking one (your headset) writes { "type": "device", "instanceId": "*VID_xxxx&PID_yyyy*" }.
    /// </summary>
    private Control CreateWhenEditor(Type propType, string key, JNode? current, object? def, JPath objectPath)
    {
        var json = CreateEditor(propType, key, current, def, objectPath, null);
        json.Dock = DockStyle.Fill;

        var picker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 0) };
        picker.Items.Add("Pick the device that selects this profile (power your headset on first)…");
        picker.SelectedIndex = 0;
        var loaded = false;
        picker.DropDown += (_, _) =>
        {
            if (loaded) return;
            loaded = true;
            Cursor = Cursors.WaitCursor;
            try
            {
                foreach (var d in DeviceHelper.ListUsbDevices()) picker.Items.Add(new UsbDeviceItem(d));
                if (picker.Items.Count == 1) picker.Items.Add("(no USB devices found)");
            }
            catch (Exception ex) { picker.Items.Add($"(couldn't list devices: {ex.Message})"); }
            finally { Cursor = Cursors.Default; }
        };
        picker.SelectionChangeCommitted += (_, _) =>
        {
            if (picker.SelectedItem is not UsbDeviceItem { Device: var d }) return;
            _pendingCommit = null;
            var condition = $"{{ \"type\": \"device\", \"instanceId\": {JsoncDocument.Quote(d.Pattern)} }}";
            ApplyEdit(doc => doc.SetProperty(objectPath, key, condition));
            BeginInvoke(new Action(ShowSelected));
        };
        _tips.SetToolTip(picker, "Lists USB devices plugged in now. Power your headset on first.\n" +
                                 "The profile is then used whenever that device is connected.");

        var panel = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.Controls.Add(json, 0, 0);
        panel.Controls.Add(picker, 0, 1);
        return panel;
    }

    private JPath EnsureObject(JPath parent, string name, int index)
    {
        _doc.Ensure(parent, name, array: false, index);
        return parent.Append(name);
    }

    private void CommitPending()
    {
        var c = _pendingCommit;
        _pendingCommit = null;
        c?.Invoke();
    }

    // ================================================================ editing

    /// <summary>
    /// Apply an edit to the document. Field edits don't change the tree's shape, so only labels are
    /// refreshed; structural edits rebuild the tree and select <paramref name="selectKey"/>.
    /// </summary>
    private bool ApplyEdit(Action<JsoncDocument> edit, bool structural = false, string? selectKey = null)
    {
        var before = _doc.Text;
        try
        {
            edit(_doc);
        }
        catch (Exception ex)
        {
            _doc = new JsoncDocument(before); // an edit may have half-applied
            SetStatus(ex.Message, error: true);
            return false;
        }
        if (_doc.Text == before) return true;
        _undo.Push(before);
        _redo.Clear();
        if (structural) BuildTree(selectKey);
        else RefreshLabels();
        Revalidate();
        UpdateChrome();
        return true;
    }

    private (JPath Array, int Index)? SelectedItem()
    {
        var info = Selected;
        if (info is not { Kind: NodeKind.Action or NodeKind.Profile } || info.Path.Last is not int i) return null;
        return (info.Path.Parent, i);
    }

    private static string ActionKey(JPath path) => new NodeInfo(NodeKind.Action, path).Key;
    private static string KeyFor(NodeKind kind, JPath path) => new NodeInfo(kind, path).Key;

    private void AddStep(string type)
    {
        CommitPending();
        var info = Selected;
        JPath array;
        int index;
        Action<JsoncDocument>? prepare = null;
        switch (info?.Kind)
        {
            case NodeKind.Action when info.Path.Last is int i:
                array = info.Path.Parent;
                index = i + 1;
                break;
            case NodeKind.Group:
                array = info.Path;
                index = (_doc.Find(array) as JArray)?.Items.Count ?? 0;
                break;
            case NodeKind.Phase:
                array = info.Path;
                index = (_doc.Find(array) as JArray)?.Items.Count ?? 0;
                prepare = d => d.Ensure(info.Path.Parent, (string)info.Path.Last, array: true);
                break;
            default:
                SetStatus("Select a group, a phase or a step first.", error: true);
                return;
        }
        var json = $"{{ \"type\": {JsoncDocument.Quote(type)} }}";
        ApplyEdit(d =>
        {
            prepare?.Invoke(d);
            d.InsertItem(array, index, json);
        }, structural: true, selectKey: ActionKey(array.Append(index)));
        // Expand the parent so the new step is visible, and focus the first field.
        FocusFirstField();
    }

    private void FocusFirstField()
    {
        var first = _fields.Controls.OfType<Control>().FirstOrDefault(c => c is TextBox or ComboBox);
        if (first != null) BeginInvoke(new Action(() => first.Focus()));
    }

    private void Duplicate()
    {
        CommitPending();
        if (SelectedItem() is not { } sel) return;
        var (array, i) = sel;
        var kind = Selected!.Kind;
        ApplyEdit(d =>
        {
            var (json, comment) = d.Extract(array.Append(i));
            d.InsertItem(array, i + 1, json, comment);
            if (kind == NodeKind.Profile && d.Find(array.Append(i + 1)) is JObject p && p.GetString("name") is { } n)
                d.SetProperty(array.Append(i + 1), "name", JsoncDocument.Quote(UniqueProfileName(d, n + " copy")));
        }, structural: true, selectKey: KeyFor(kind, array.Append(i + 1)));
    }

    private void DeleteSelected()
    {
        CommitPending();
        var info = Selected;
        if (info is null) return;
        switch (info.Kind)
        {
            case NodeKind.Action when info.Path.Last is int i:
            {
                var count = (_doc.Find(info.Path.Parent) as JArray)?.Items.Count ?? 0;
                var next = count <= 1 ? null : ActionKey(info.Path.Parent.Append(Math.Min(i, count - 2)));
                ApplyEdit(d => d.Remove(info.Path), structural: true,
                    selectKey: next ?? KeyFor(ParentKind(info.Path), info.Path.Parent));
                break;
            }
            case NodeKind.Profile when info.Path.Last is int:
                if (Confirm($"Delete the profile \"{_tree.SelectedNode!.Text}\" and all its steps?"))
                    ApplyEdit(d => d.Remove(info.Path), structural: true, selectKey: KeyFor(NodeKind.Profiles, info.Path.Parent));
                break;
            case NodeKind.Group:
            {
                var name = (string)info.Path.Last;
                var users = GroupReferences(_doc, name).ToList();
                if (users.Count > 0)
                {
                    MessageBox.Show(this, $"\"{name}\" is still used by {users.Count} step(s):\n\n  " +
                        string.Join("\n  ", users.Select(Describe)) + "\n\nRemove or change those first.",
                        "Group in use", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (Confirm($"Delete the group \"{name}\" and all its steps?"))
                    ApplyEdit(d => d.Remove(info.Path), structural: true, selectKey: KeyFor(NodeKind.Groups, info.Path.Parent));
                break;
            }
        }
    }

    private static NodeKind ParentKind(JPath arrayPath) =>
        arrayPath.Count >= 1 && arrayPath.Segments[0] is "groups" ? NodeKind.Group : NodeKind.Phase;

    private string Describe(JPath stepPath)
    {
        // groups.x[3] → group "x"; profiles[0].preFlight[2] → VR › Pre-flight
        var s = stepPath.Segments;
        if (s[0] is "groups") return $"group \"{s[1]}\", step {(int)s[2] + 1}";
        var profile = (_doc.Find(new JPath("profiles", s[1])) as JObject)?.GetString("name") ?? $"profile {(int)s[1] + 1}";
        return $"{profile} › {Phases.First(p => p.Key == (string)s[2]).Label}, step {(int)s[3] + 1}";
    }

    private void MoveSelected(int delta)
    {
        CommitPending();
        if (SelectedItem() is not { } sel) return;
        var (array, i) = sel;
        var count = (_doc.Find(array) as JArray)?.Items.Count ?? 0;
        var target = i + delta;
        if (target < 0 || target >= count) return;
        var kind = Selected!.Kind;
        ApplyEdit(d => d.MoveItem(array.Append(i), array, target), structural: true, selectKey: KeyFor(kind, array.Append(target)));
    }

    /// <summary>"Move to" targets for the selected step: every group and every profile phase but its own.</summary>
    private void FillMoveTargets(ToolStripItemCollection items)
    {
        items.Clear();
        if (Selected is not { Kind: NodeKind.Action } info || info.Path.Last is not int) return;
        var from = info.Path;
        var root = RootObject;

        void AddTarget(string text, JPath array, Action<JsoncDocument>? prepare)
        {
            if (array.Equals(from.Parent)) return;
            items.Add(text, null, (_, _) => MoveTo(from, array, prepare));
        }

        if (root["groups"] is JObject groups)
            foreach (var g in groups.Properties)
                if (g.Value is JArray) AddTarget($"Group: {g.Name}", new JPath("groups", g.Name), null);
        if (root["profiles"] is JArray profiles)
        {
            if (items.Count > 0) items.Add(new ToolStripSeparator());
            for (var p = 0; p < profiles.Items.Count; p++)
            {
                var ppath = new JPath("profiles", p);
                var pname = (profiles.Items[p] as JObject)?.GetString("name") ?? $"Profile {p + 1}";
                foreach (var (key, phaseLabel) in Phases)
                    AddTarget($"{pname} › {phaseLabel}", ppath.Append(key), d => d.Ensure(ppath, key, array: true));
            }
        }
    }

    /// <summary>Move a step to the end of another array (creating a missing phase first).</summary>
    private void MoveTo(JPath from, JPath array, Action<JsoncDocument>? prepare, int? index = null)
    {
        CommitPending();
        var sameArray = array.Equals(from.Parent);
        var count = (_doc.Find(array) as JArray)?.Items.Count ?? 0;
        var to = index ?? (sameArray ? count - 1 : count);
        var kind = from.Segments[0] is "profiles" && from.Count == 2 ? NodeKind.Profile : NodeKind.Action;
        ApplyEdit(d =>
        {
            prepare?.Invoke(d);
            d.MoveItem(from, array, to);
        }, structural: true, selectKey: KeyFor(kind, array.Append(to)));
    }

    /// <summary>The toolbar's Add menu: a step (after the selection, or at the end of the selected group/phase), a group, a profile.</summary>
    private void FillAddMenu(ToolStripItemCollection items)
    {
        items.Clear();
        var step = new ToolStripMenuItem("Step") { Enabled = Selected?.Kind is NodeKind.Action or NodeKind.Group or NodeKind.Phase };
        if (!step.Enabled) step.ToolTipText = "Select a group, a phase or a step first";
        FillStepTypes(step.DropDownItems);
        items.Add(step);
        items.Add(new ToolStripSeparator());
        items.Add("Group…", null, (_, _) => AddGroup());
        items.Add("Profile", null, (_, _) => AddProfile());
    }

    private void FillStepTypes(ToolStripItemCollection items)
    {
        foreach (var type in TypeRegistry.Actions.Keys.OrderBy(k => StepTitles.GetValueOrDefault(k, k), StringComparer.OrdinalIgnoreCase))
            items.Add($"{StepTitles.GetValueOrDefault(type, type)}  ({type})", null, (_, _) => AddStep(type));
    }

    /// <summary>Right-click menu for the node under the mouse (already selected). False = nothing to show.</summary>
    private bool FillTreeMenu()
    {
        CommitPending();
        var items = _treeMenu.Items;
        items.Clear();
        var info = Selected;
        if (info is null) return false;

        ToolStripMenuItem Item(string text, Action onClick, string? keys = null, bool enabled = true)
        {
            var mi = new ToolStripMenuItem(text, null, (_, _) => onClick()) { Enabled = enabled };
            if (keys != null) mi.ShortcutKeyDisplayString = keys;
            items.Add(mi);
            return mi;
        }
        void AddStepMenu(string text)
        {
            var add = new ToolStripMenuItem(text);
            FillStepTypes(add.DropDownItems);
            items.Add(add);
        }

        switch (info.Kind)
        {
            case NodeKind.Action when _doc.Find(info.Path) is JObject o && info.Path.Last is int i:
            {
                var count = (_doc.Find(info.Path.Parent) as JArray)?.Items.Count ?? 0;
                var off = o["enabled"] is JValue { Kind: JValueKind.False };
                Item("Test this step now…", () => _ = TestSelectedAsync(), "Ctrl+T", enabled: !_testing);
                items.Add(new ToolStripSeparator());
                AddStepMenu("Add step after");
                Item("Duplicate", Duplicate, "Ctrl+D");
                Item(off ? "Enable" : "Disable", ToggleSelected, "Ctrl+E");
                items.Add(new ToolStripSeparator());
                Item("Move up", () => MoveSelected(-1), "Alt+Up", enabled: i > 0);
                Item("Move down", () => MoveSelected(+1), "Alt+Down", enabled: i < count - 1);
                var moveTo = new ToolStripMenuItem("Move to");
                FillMoveTargets(moveTo.DropDownItems);
                moveTo.Enabled = moveTo.DropDownItems.Count > 0;
                items.Add(moveTo);
                items.Add(new ToolStripSeparator());
                Item("Delete", DeleteSelected, "Del");
                break;
            }
            case NodeKind.Group:
                AddStepMenu("Add step");
                Item("Rename…", RenameGroup, "F2");
                items.Add(new ToolStripSeparator());
                Item("Delete group", DeleteSelected, "Del");
                break;
            case NodeKind.Phase:
                AddStepMenu("Add step");
                break;
            case NodeKind.Profile when info.Path.Last is int i:
            {
                var count = (_doc.Find(info.Path.Parent) as JArray)?.Items.Count ?? 0;
                Item("Duplicate", Duplicate, "Ctrl+D");
                Item("Move up", () => MoveSelected(-1), "Alt+Up", enabled: i > 0);
                Item("Move down", () => MoveSelected(+1), "Alt+Down", enabled: i < count - 1);
                items.Add(new ToolStripSeparator());
                Item("Delete profile", DeleteSelected, "Del");
                break;
            }
            case NodeKind.Groups:
                Item("New group…", AddGroup);
                break;
            case NodeKind.Profiles:
                Item("New profile", AddProfile);
                break;
            default:
                return false;
        }
        return items.Count > 0;
    }

    // ---------------------------------------------------------------- drag and drop

    /// <summary>
    /// Drag a step onto another step (it goes before it) or onto a group or phase (it goes at the end);
    /// drag a profile onto another profile to reorder.
    /// </summary>
    private void SetUpDragAndDrop()
    {
        _tree.AllowDrop = true;
        _tree.ItemDrag += (_, e) =>
        {
            if (e.Item is TreeNode { Tag: NodeInfo { Kind: NodeKind.Action or NodeKind.Profile } } n)
            {
                CommitPending();
                _tree.SelectedNode = n;
                _tree.DoDragDrop(n, DragDropEffects.Move);
            }
        };
        _tree.DragOver += (_, e) =>
        {
            var target = _tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)));
            bool ok;
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            {
                // Programs and shortcuts from Explorer or the desktop: onto a group, a phase or a step.
                ok = FileDropTarget(target) != null;
                e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
            }
            else
            {
                var source = e.Data?.GetData(typeof(TreeNode)) as TreeNode;
                ok = source != null && target != null && DropPlan(source, target) != null;
                e.Effect = ok ? DragDropEffects.Move : DragDropEffects.None;
            }
            HighlightDropTarget(ok ? target : null);
            if (target is { IsExpanded: false, Nodes.Count: > 0 } && target.Tag is NodeInfo { Kind: NodeKind.Group or NodeKind.Phase or NodeKind.Profile })
                target.Expand();
        };
        _tree.DragLeave += (_, _) => HighlightDropTarget(null);
        _tree.DragDrop += (_, e) =>
        {
            HighlightDropTarget(null);
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
            {
                var at = _tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)));
                // Let Explorer finish its side of the drag before any message box appears.
                BeginInvoke(new Action(() => AddFiles(at, files)));
                return;
            }
            var source = e.Data?.GetData(typeof(TreeNode)) as TreeNode;
            var target = _tree.GetNodeAt(_tree.PointToClient(new Point(e.X, e.Y)));
            if (source is null || target is null || DropPlan(source, target) is not { } plan) return;
            MoveTo(plan.From, plan.Array, plan.Prepare, plan.Index);
        };
    }

    private sealed record DropMove(JPath From, JPath Array, int Index, Action<JsoncDocument>? Prepare);

    /// <summary>Where dropped files go: the end of a group or phase, or just before a step. Null if nowhere.</summary>
    private (JPath Array, int Index, Action<JsoncDocument>? Prepare)? FileDropTarget(TreeNode? node)
    {
        if (node?.Tag is not NodeInfo t) return null;
        switch (t.Kind)
        {
            case NodeKind.Action when t.Path.Last is int i:
                return (t.Path.Parent, i, null);
            case NodeKind.Group:
                return (t.Path, (_doc.Find(t.Path) as JArray)?.Items.Count ?? 0, null);
            case NodeKind.Phase:
                return (t.Path, (_doc.Find(t.Path) as JArray)?.Items.Count ?? 0,
                    (JsoncDocument d) => d.Ensure(t.Path.Parent, (string)t.Path.Last, array: true));
            default:
                return null;
        }
    }

    /// <summary>Add a start step for each dropped program or shortcut.</summary>
    private void AddFiles(TreeNode? node, string[] files)
    {
        CommitPending();
        if (FileDropTarget(node) is not { } spot) return;
        var (array, index, prepare) = spot;
        var steps = new List<AppSteps.Step>();
        var problems = new List<string>();
        foreach (var f in files)
        {
            if (AppSteps.FromFile(f, out var problem) is { } step) steps.Add(step);
            else if (problem != null) problems.Add(problem);
        }
        if (steps.Count > 0)
            ApplyEdit(d =>
            {
                prepare?.Invoke(d);
                for (var k = 0; k < steps.Count; k++) d.InsertItem(array, index + k, steps[k].Json, steps[k].Comment);
            }, structural: true, selectKey: ActionKey(array.Append(index)));
        if (problems.Count > 0)
            MessageBox.Show(this, (steps.Count > 0 ? $"Added {steps.Count}. " : "") + "Couldn't add:\n\n" +
                                  string.Join("\n", problems.Select(p => $"  • {p}")),
                "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Where dropping source on target would put it, or null if it can't go there.</summary>
    private DropMove? DropPlan(TreeNode source, TreeNode target)
    {
        if (source == target || source.Tag is not NodeInfo s || target.Tag is not NodeInfo t || s.Path.Last is not int si) return null;
        var from = s.Path;

        if (s.Kind == NodeKind.Profile)
        {
            if (t.Kind != NodeKind.Profile || t.Path.Last is not int pi) return null;
            return new DropMove(from, from.Parent, pi, null); // removing first, then inserting at pi, lands it in the target's slot
        }

        switch (t.Kind)
        {
            case NodeKind.Action when t.Path.Last is int ti:
            {
                var same = t.Path.Parent.Equals(from.Parent);
                var index = same && si < ti ? ti - 1 : ti; // "before the target", allowing for the removal
                return same && index == si ? null : new DropMove(from, t.Path.Parent, index, null);
            }
            case NodeKind.Group:
            case NodeKind.Phase:
            {
                var same = t.Path.Equals(from.Parent);
                var count = (_doc.Find(t.Path) as JArray)?.Items.Count ?? 0;
                var index = same ? count - 1 : count;
                if (same && index == si) return null;
                Action<JsoncDocument>? prepare = t.Kind == NodeKind.Phase
                    ? d => d.Ensure(t.Path.Parent, (string)t.Path.Last, array: true)
                    : null;
                return new DropMove(from, t.Path, index, prepare);
            }
            default:
                return null;
        }
    }

    private void HighlightDropTarget(TreeNode? node)
    {
        if (_dropTarget == node) return;
        if (_dropTarget != null) { _dropTarget.BackColor = Color.Empty; _dropTarget.ForeColor = Color.Empty; RefreshLabels(); }
        _dropTarget = node;
        if (node != null) { node.BackColor = SystemColors.Highlight; node.ForeColor = SystemColors.HighlightText; }
    }

    private void ToggleSelected()
    {
        CommitPending();
        if (Selected is not { Kind: NodeKind.Action } info || _doc.Find(info.Path) is not JObject o) return;
        var disabled = o["enabled"] is JValue { Kind: JValueKind.False };
        // Turning it back on removes the key (enabled is the default) rather than writing "enabled": true.
        ApplyEdit(d => d.SetProperty(info.Path, "enabled", disabled ? null : "false"), structural: false);
        ShowSelected();
    }

    private void AddGroup()
    {
        CommitPending();
        var name = Prompt("New group", "Group name (letters, digits, - and _):", "");
        if (name is null) return;
        if (!IsGoodName(name)) return;
        ApplyEdit(d =>
        {
            d.Ensure(JPath.Root, "groups", array: false);
            var count = (d.Find(new JPath("groups")) as JObject)!.Properties.Count;
            d.InsertProperty(new JPath("groups"), count, name, "[]");
        }, structural: true, selectKey: KeyFor(NodeKind.Group, new JPath("groups", name)));
    }

    private void RenameGroup()
    {
        CommitPending();
        if (Selected is not { Kind: NodeKind.Group } info) return;
        var old = (string)info.Path.Last;
        var name = Prompt("Rename group", "New name:", old);
        if (name is null || name == old || !IsGoodName(name, old)) return;
        ApplyEdit(d =>
        {
            var refs = GroupReferences(d, old).ToList();
            d.RenameProperty(new JPath("groups"), old, name);
            foreach (var r in refs) d.SetProperty(r, "ref", JsoncDocument.Quote(name)); // paths unaffected by the rename
        }, structural: true, selectKey: KeyFor(NodeKind.Group, new JPath("groups", name)));
    }

    private bool IsGoodName(string name, string? except = null)
    {
        if (name.Length == 0 || !name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
        {
            SetStatus($"\"{name}\": use letters, digits, - and _ only.", error: true);
            return false;
        }
        if (RootObject["groups"] is JObject g && g.Get(name) is { } p && !string.Equals(p.Name, except, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus($"There's already a group called \"{p.Name}\".", error: true);
            return false;
        }
        return true;
    }

    /// <summary>Paths of every "group" step whose ref is <paramref name="group"/>.</summary>
    private static IEnumerable<JPath> GroupReferences(JsoncDocument d, string group)
    {
        if (d.Root is not JObject root) yield break;
        IEnumerable<JPath> InArray(JPath path)
        {
            if (d.Find(path) is not JArray a) yield break;
            for (var i = 0; i < a.Items.Count; i++)
                if (a.Items[i] is JObject o &&
                    string.Equals(o.GetString("type"), "group", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(o.GetString("ref"), group, StringComparison.OrdinalIgnoreCase))
                    yield return path.Append(i);
        }
        if (root["groups"] is JObject groups)
            foreach (var g in groups.Properties)
                foreach (var p in InArray(new JPath("groups", g.Name))) yield return p;
        if (root["profiles"] is JArray profiles)
            for (var i = 0; i < profiles.Items.Count; i++)
                foreach (var (key, _) in Phases)
                    foreach (var p in InArray(new JPath("profiles", i, key))) yield return p;
    }

    private void AddProfile()
    {
        CommitPending();
        var name = UniqueProfileName(_doc, "New profile");
        var json = $"{{ \"name\": {JsoncDocument.Quote(name)}, \"preFlight\": [], \"inFlight\": [], \"postFlight\": [] }}";
        int index = 0;
        ApplyEdit(d =>
        {
            d.Ensure(JPath.Root, "profiles", array: true);
            index = (d.Find(new JPath("profiles")) as JArray)!.Items.Count;
            d.InsertItem(new JPath("profiles"), index, json);
        }, structural: true, selectKey: KeyFor(NodeKind.Profile, new JPath("profiles", (RootObject["profiles"] as JArray)?.Items.Count ?? 0)));
    }

    private static string UniqueProfileName(JsoncDocument d, string wanted)
    {
        var names = ((d.Root as JObject)?["profiles"] as JArray)?.Items.OfType<JObject>()
            .Select(p => p.GetString("name")).Where(n => n != null).ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string?>();
        if (!names.Contains(wanted)) return wanted;
        for (var n = 2; ; n++)
            if (!names.Contains($"{wanted} {n}")) return $"{wanted} {n}";
    }

    // ================================================================ undo, save, revert

    private void Undo()
    {
        CommitPending();
        if (_undo.Count == 0) return;
        _redo.Push(_doc.Text);
        _doc = new JsoncDocument(_undo.Pop());
        BuildTree(null);
        Revalidate();
        UpdateChrome();
    }

    private void Redo()
    {
        CommitPending();
        if (_redo.Count == 0) return;
        _undo.Push(_doc.Text);
        _doc = new JsoncDocument(_redo.Pop());
        BuildTree(null);
        Revalidate();
        UpdateChrome();
    }

    private bool IsDirty => _doc.Text != _savedText;

    private bool Save()
    {
        CommitPending();
        if (!IsDirty) return true;
        try { ConfigLoader.LoadText(_doc.Text); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Not saved – RampStart couldn't load this config:\n\n{ex.Message}",
                "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        if (File.Exists(_path) && File.GetLastWriteTimeUtc(_path) != _savedStampUtc &&
            MessageBox.Show(this, "The config file has been changed outside this window since it was opened " +
                                  "(by your text editor or Scan, for example).\n\nOverwrite those changes?",
                "RampStart config", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        try
        {
            ConfigEditor.SaveText(_path, _doc.Text); // validates again, backs up the old file, writes
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't save:\n\n{ex.Message}", "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        _savedText = _doc.Text;
        _savedStampUtc = File.GetLastWriteTimeUtc(_path);
        Log.Info("Config saved from the editor");
        SetStatus("Saved. RampStart reloads it now (or after the current session).", error: false);
        UpdateChrome();
        try { _onSaved(); } catch (Exception ex) { Log.Debug($"Reload after save: {ex.Message}"); }
        return true;
    }

    private void Revert()
    {
        CommitPending();
        if (IsDirty && !Confirm("Discard your unsaved changes and reload the file?")) return;
        try
        {
            var text = File.ReadAllText(_path);
            var doc = new JsoncDocument(text);
            if (_doc.Text != text) _undo.Push(_doc.Text);
            _doc = doc;
            _savedText = text;
            _savedStampUtc = File.GetLastWriteTimeUtc(_path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't read the file:\n\n{ex.Message}", "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        BuildTree(null);
        Revalidate();
        UpdateChrome();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        CommitPending();
        if (IsDirty && e.CloseReason == CloseReason.UserClosing)
        {
            var r = MessageBox.Show(this, "Save your changes to the config?", "RampStart config",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel || (r == DialogResult.Yes && !Save())) e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.S: Save(); return true;
            // In a text field, Ctrl+Z/Y belong to the field.
            case Keys.Control | Keys.Z when !_fields.ContainsFocus: Undo(); return true;
            case Keys.Control | Keys.Y when !_fields.ContainsFocus: Redo(); return true;
            case Keys.Alt | Keys.Up when _tree.Focused: MoveSelected(-1); return true;
            case Keys.Alt | Keys.Down when _tree.Focused: MoveSelected(+1); return true;
            case Keys.Delete when _tree.Focused: DeleteSelected(); return true;
            case Keys.Control | Keys.D when _tree.Focused: Duplicate(); return true;
            case Keys.Control | Keys.T: _ = TestSelectedAsync(); return true;
            case Keys.Control | Keys.E when _tree.Focused: ToggleSelected(); return true;
            case Keys.F2 when _tree.Focused: RenameGroup(); return true;
            case Keys.F1: ShowHelp(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================================================================ status and chrome

    private void Revalidate()
    {
        try
        {
            ConfigLoader.LoadText(_doc.Text);
            _problems = Array.Empty<ConfigProblem>();
            SetStatus("✓ Config is valid", error: false);
        }
        catch (Exception ex)
        {
            _problems = ex is ConfigException ce ? ce.Problems : new[] { new ConfigProblem(ex.Message) };
            var first = FriendlyProblem(_problems[0]);
            var hint = _problems[0].Path != null ? "click to go there" : "click for details";
            SetStatus($"⚠ {first}  ({(_problems.Count > 1 ? $"+{_problems.Count - 1} more – " : "")}{hint})", error: true);
            _statusDetail = ex.Message;
        }
        MarkProblemFields();
    }

    /// <summary>
    /// A problem in the editor's terms: the tree item's name and the field's label, e.g.
    /// "FFB Bridge: needs Program" rather than group "companions"[3] (launch "FFB Bridge"): needs "path".
    /// </summary>
    private string FriendlyProblem(ConfigProblem p)
    {
        if (p.Path is null || p.Detail is null) return p.Message;
        var node = NodeFor(p.Path);
        var where = node?.Text ?? p.Path.ToString();
        var detail = p.Detail;
        if (p.Key != null)
        {
            var label = FieldCatalog.Get(ScopeOf(p.Path), p.Key).Label;
            detail = detail.Replace($"\"{p.Key}\"", label);
            if (detail.StartsWith(p.Key + " ", StringComparison.Ordinal)) detail = label + detail[p.Key.Length..];
        }
        return $"{where}: {detail}";
    }

    /// <summary>Catalog scope for an item: its step type, "profile", "dcs" or "general".</summary>
    private string ScopeOf(JPath path) =>
        path.Count == 1 ? (string)path.Last
        : path.Count == 2 && path.Segments[0] is "profiles" ? "profile"
        : (_doc.Find(path) as JObject)?.GetString("type") ?? "";

    /// <summary>The tree node for a path, or for the nearest item above it.</summary>
    private TreeNode? NodeFor(JPath path)
    {
        var nodes = AllNodes().Where(n => n.Tag is NodeInfo).ToList();
        for (var p = path; p.Count > 0; p = p.Parent)
        {
            var hit = nodes.FirstOrDefault(n => ((NodeInfo)n.Tag!).Path.Equals(p));
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>Select the item a problem is in and put the cursor in the field it's about.</summary>
    private void GoTo(ConfigProblem p)
    {
        if (p.Path is null || NodeFor(p.Path) is not { } node)
        {
            MessageBox.Show(this, p.Message, "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        node.EnsureVisible();
        if (_tree.SelectedNode != node) _tree.SelectedNode = node; // shows its fields
        if (p.Key is null) { _tree.Focus(); return; }
        if (!_fieldRows.ContainsKey(p.Key) && !_showAllFields)
        {
            _showAllFields = true; // the field may be under More settings
            ShowSelected();
        }
        if (_fieldRows.TryGetValue(p.Key, out var row))
        {
            _fieldsHost.ScrollControlIntoView(row.Editor);
            BeginInvoke(new Action(() => row.Editor.Focus()));
        }
    }

    /// <summary>Red labels (and the problem in the tooltip) on the fields on show that have problems.</summary>
    private void MarkProblemFields()
    {
        foreach (var (key, row) in _fieldRows)
        {
            var problems = _problems.Where(p => p.Key != null && p.Path != null && _fieldsPath != null &&
                                                p.Path.Equals(_fieldsPath) &&
                                                string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).ToList();
            row.Label.ForeColor = problems.Count > 0 ? Color.Firebrick : SystemColors.ControlText;
            var tip = problems.Count > 0 ? "⚠ " + string.Join("\n⚠ ", problems.Select(FriendlyProblem)) + "\n\n" + row.Tip : row.Tip;
            _tips.SetToolTip(row.Label, tip);
            _tips.SetToolTip(row.Editor, tip);
        }
    }

    private void SetStatus(string text, bool error)
    {
        _status.Text = text;
        _status.LinkArea = error ? new LinkArea(0, text.Length) : new LinkArea(0, 0);
        _status.LinkColor = error ? Color.Firebrick : SystemColors.ControlText;
        _status.ForeColor = error ? Color.Firebrick : Color.ForestGreen;
        if (!error) _statusDetail = "";
        else _statusDetail = text;
    }

    private void UpdateChrome()
    {
        Text = $"RampStart config{(IsDirty ? " •" : "")}";
        _undoButton.Enabled = _undo.Count > 0;
        _redoButton.Enabled = _redo.Count > 0;
        _save.Enabled = IsDirty;
        _revert.Enabled = IsDirty;
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, "RampStart config", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private string? Prompt(string title, string label, string initial)
    {
        using var f = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10),
        };
        var l = new Label { Text = label, AutoSize = true, Dock = DockStyle.Top };
        var box = new TextBox { Text = initial, Width = 320, Dock = DockStyle.Top };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Top, AutoSize = true };
        row.Controls.AddRange(new Control[] { cancel, ok });
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
        layout.Controls.Add(l);
        layout.Controls.Add(box);
        layout.Controls.Add(row);
        f.Controls.Add(layout);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        return f.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    // ================================================================ reference text

    private static string LoadReference()
    {
        try
        {
            using var s = typeof(ConfigForm).Assembly.GetManifestResourceStream("RampStart.config-reference.md");
            if (s is null) return "";
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }
        catch { return ""; }
    }

    /// <summary>A section of docs/config-reference.md (heading to the next heading), lightly de-markdowned.</summary>
    private static string Section(string headingPrefix)
    {
        var lines = Reference.Value.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(headingPrefix, StringComparison.OrdinalIgnoreCase));
        if (start < 0) return "";
        var level = lines[start].TakeWhile(c => c == '#').Count();
        var sb = new StringBuilder();
        sb.Append(Clean(lines[start].TrimStart('#', ' '))).Append("\r\n");
        for (var i = start + 1; i < lines.Length; i++)
        {
            var l = lines[i];
            var hashes = l.TakeWhile(c => c == '#').Count();
            if (hashes > 0 && hashes <= level) break;
            if (l.StartsWith("|---") || l.StartsWith("| ---")) continue;
            if (l.StartsWith('|'))
            {
                var cells = l.Trim('|').Split('|').Select(c => Clean(c.Trim())).Where(c => c.Length > 0);
                l = "  " + string.Join("  —  ", cells);
            }
            else l = Clean(l);
            sb.Append(l).Append("\r\n");
        }
        return sb.ToString().TrimEnd();
    }

    private static string Clean(string s) => s.Replace("`", "").Replace("**", "");
}
