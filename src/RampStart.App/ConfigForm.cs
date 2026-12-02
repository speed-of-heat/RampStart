using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RampStart.Core;
using RampStart.Core.Actions;
using RampStart.Core.Config;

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

    private JsoncDocument _doc;
    private string _savedText;
    private DateTime _savedStampUtc;
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private Action? _pendingCommit;
    private bool _building;

    // ---- controls
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
    private readonly Label _heading = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 34, Padding = new Padding(8, 8, 8, 0),
        Font = new Font(SystemFonts.MessageBoxFont ?? Control.DefaultFont, FontStyle.Bold),
    };
    private readonly Label _comment = new()
    {
        Dock = DockStyle.Top, AutoSize = false, Height = 22, Padding = new Padding(8, 0, 8, 0),
        ForeColor = SystemColors.GrayText, AutoEllipsis = true,
    };
    private readonly Panel _fieldsHost = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(8, 4, 8, 4) };
    private readonly TableLayoutPanel _fields = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
    };
    private readonly TextBox _help = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None, BackColor = SystemColors.Control, WordWrap = true,
    };
    private readonly ToolTip _tips = new() { AutoPopDelay = 20000 };
    private readonly LinkLabel _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private string _statusDetail = "";

    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
    private readonly ToolStripDropDownButton _add = new("Add step") { ToolTipText = "Add a step after the selected one" };
    private readonly ToolStripButton _duplicate = new("Duplicate");
    private readonly ToolStripButton _delete = new("Delete");
    private readonly ToolStripButton _up = new("▲ Up") { ToolTipText = "Move up (Alt+Up)" };
    private readonly ToolStripButton _down = new("▼ Down") { ToolTipText = "Move down (Alt+Down)" };
    private readonly ToolStripDropDownButton _moveTo = new("Move to");
    private readonly ToolStripButton _toggle = new("Disable") { ToolTipText = "Turn the step off without deleting it" };
    private readonly ToolStripButton _addGroup = new("New group");
    private readonly ToolStripButton _addProfile = new("New profile");
    private readonly ToolStripButton _rename = new("Rename group");
    private readonly ToolStripButton _undoButton = new("Undo") { ToolTipText = "Ctrl+Z" };
    private readonly ToolStripButton _redoButton = new("Redo") { ToolTipText = "Ctrl+Y" };

    private readonly Button _save = new() { Text = "Save", AutoSize = true };
    private readonly Button _revert = new() { Text = "Revert", AutoSize = true };
    private readonly Button _openText = new() { Text = "Open as text", AutoSize = true };
    private readonly Button _close = new() { Text = "Close", AutoSize = true };

    private static readonly Lazy<string> Reference = new(LoadReference);

    public ConfigForm(string path, Action onSaved, Action<string> openFile)
    {
        _path = path;
        _onSaved = onSaved;
        _openFile = openFile;
        _savedText = File.ReadAllText(path);
        _savedStampUtc = File.GetLastWriteTimeUtc(path);
        _doc = new JsoncDocument(_savedText); // throws JsoncException if the file can't be parsed

        Text = "RampStart – config";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1100, 720);
        MinimumSize = new Size(800, 480);
        KeyPreview = true;

        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _fieldsHost.Controls.Add(_fields);

        // Right-hand side: heading, comment, fields above, reference text below.
        var rightSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        rightSplit.Panel1.Controls.Add(_fieldsHost);
        rightSplit.Panel1.Controls.Add(_comment);
        rightSplit.Panel1.Controls.Add(_heading);
        var helpBox = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };
        helpBox.Controls.Add(_help);
        rightSplit.Panel2.Controls.Add(helpBox);

        var split = new SplitContainer { Dock = DockStyle.Fill };
        split.Panel1.Controls.Add(_tree);
        split.Panel2.Controls.Add(rightSplit);

        _tools.Items.AddRange(new ToolStripItem[]
        {
            _add, _duplicate, _delete, new ToolStripSeparator(), _up, _down, _moveTo, _toggle, new ToolStripSeparator(),
            _addGroup, _rename, _addProfile, new ToolStripSeparator(), _undoButton, _redoButton,
        });
        foreach (var type in TypeRegistry.Actions.Keys.Order(StringComparer.OrdinalIgnoreCase))
            _add.DropDownItems.Add(type, null, (_, _) => AddStep(type));
        _moveTo.DropDownOpening += (_, _) => FillMoveTargets();
        _moveTo.DropDownItems.Add("(none)"); // so the arrow shows before the first opening

        _duplicate.Click += (_, _) => Duplicate();
        _delete.Click += (_, _) => DeleteSelected();
        _up.Click += (_, _) => MoveSelected(-1);
        _down.Click += (_, _) => MoveSelected(+1);
        _toggle.Click += (_, _) => ToggleSelected();
        _addGroup.Click += (_, _) => AddGroup();
        _rename.Click += (_, _) => RenameGroup();
        _addProfile.Click += (_, _) => AddProfile();
        _undoButton.Click += (_, _) => Undo();
        _redoButton.Click += (_, _) => Redo();

        _save.Click += (_, _) => Save();
        _revert.Click += (_, _) => Revert();
        _openText.Click += (_, _) => _openFile(_path);
        _close.Click += (_, _) => Close();
        _status.LinkClicked += (_, _) =>
        {
            if (_statusDetail.Length > 0)
                MessageBox.Show(this, _statusDetail, "Config problems", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
            rightSplit.SplitterDistance = (int)(rightSplit.Height * 0.62);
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
                    tip = _doc.TrailingComment(o);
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
        { "process", "processes", "path", "command", "taskName", "ref", "preset", "serviceName", "title", "untilProcess", "seconds", "url" };

    private static string ActionLabel(JObject o)
    {
        var type = o.GetString("type") ?? "?";
        if (o.GetString("name") is { Length: > 0 } name) return $"{name}  · {type}";
        foreach (var k in KeyFields)
            if (o[k] is { } v)
                return $"{type} {(v is JValue { String: { } s } ? s : JsoncDocument.Compact(v))}";
        return type;
    }

    // ================================================================ fields

    private void ShowSelected()
    {
        _pendingCommit = null;
        _fields.SuspendLayout();
        var old = _fields.Controls.Cast<Control>().ToList();
        _fields.Controls.Clear();
        foreach (var ctl in old) ctl.Dispose();
        _fields.RowStyles.Clear();
        _fields.RowCount = 0;
        _comment.Text = "";

        var info = Selected;
        try
        {
            switch (info?.Kind)
            {
                case NodeKind.Dcs:
                    _heading.Text = "DCS";
                    AddFields(typeof(DcsSettings), info.Path, () => EnsureObject(JPath.Root, "dcs", 0));
                    _help.Text = Section("### `dcs`");
                    break;
                case NodeKind.General:
                    _heading.Text = "General";
                    AddFields(typeof(GeneralSettings), info.Path, () => EnsureObject(JPath.Root, "general", 1));
                    _help.Text = Section("### `general`");
                    break;
                case NodeKind.Profile:
                    _heading.Text = $"Profile – {_tree.SelectedNode!.Text}";
                    AddFields(typeof(Profile), info.Path, null);
                    _help.Text = Section("### Profile") + Blank + Section("## Conditions");
                    break;
                case NodeKind.Phase:
                    _heading.Text = $"{_tree.SelectedNode!.Parent.Text} – {Phases.First(p => p.Key == (string)info.Path.Last).Label}";
                    AddNote("Steps run top to bottom. Use Add step, the arrows and Move to; select a step to edit it.");
                    _help.Text = Section("### Profile");
                    break;
                case NodeKind.Group:
                    _heading.Text = $"Group – {info.Path.Last}";
                    AddNote($"Include it in a phase with a \"group\" step whose ref is \"{info.Path.Last}\". " +
                            "Rename group updates those steps too.");
                    _help.Text = Section("### `group`");
                    break;
                case NodeKind.Action when _doc.Find(info.Path) is JObject o:
                    var type = o.GetString("type") ?? "";
                    _heading.Text = $"{type} step";
                    _comment.Text = _doc.TrailingComment(o) is { } c ? $"// {c}" : "";
                    if (TypeRegistry.Actions.TryGetValue(type, out var t)) AddFields(t, info.Path, null);
                    else AddNote($"Unknown step type \"{type}\". Edit it as text.");
                    _help.Text = Section($"### `{type}`") + Blank + Section("## Common action keys") + Blank + Section("## Conditions");
                    break;
                default:
                    _heading.Text = info?.Kind switch
                    {
                        NodeKind.Groups => "Groups",
                        NodeKind.Profiles => "Profiles",
                        _ => "Settings",
                    };
                    AddNote(info?.Kind switch
                    {
                        NodeKind.Groups => "Reusable lists of steps. Select a group to see its steps; New group adds one.",
                        NodeKind.Profiles => "Fly uses the first profile whose \"when\" is true, so order matters (use ▲/▼).",
                        _ => "Select an item on the left to edit it.",
                    });
                    _help.Text = Section("## Top level");
                    break;
            }
        }
        catch (Exception ex)
        {
            AddNote($"Can't show this item: {ex.Message}");
        }
        _help.Select(0, 0);
        _fields.ResumeLayout();
        UpdateChrome();
    }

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

    /// <param name="ensure">Creates the object if it's missing (e.g. no "general" yet) and returns its path.</param>
    private void AddFields(Type t, JPath objectPath, Func<JPath>? ensure)
    {
        object? defaults = null;
        try { defaults = Activator.CreateInstance(t); } catch { }

        foreach (var (prop, key) in ConfigProperties(t))
        {
            var current = (_doc.Find(objectPath) as JObject)?[key];
            var def = defaults is null ? null : SafeGet(prop, defaults);
            var label = new Label { Text = key, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 10, 3) };
            var editor = CreateEditor(prop.PropertyType, key, current, def, objectPath, ensure);
            editor.Margin = new Padding(3, 3, 3, 3);
            editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _tips.SetToolTip(label, DescribeType(prop.PropertyType, def));
            _fields.Controls.Add(label, 0, _fields.RowCount);
            _fields.Controls.Add(editor, 1, _fields.RowCount);
            _fields.RowCount++;
        }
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
            else if (u == typeof(string)) json = JsoncDocument.Quote(box.Text);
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

    private void FillMoveTargets()
    {
        _moveTo.DropDownItems.Clear();
        if (Selected is not { Kind: NodeKind.Action } info || info.Path.Last is not int)
        {
            _moveTo.DropDownItems.Add(new ToolStripMenuItem("Select a step first") { Enabled = false });
            return;
        }
        var from = info.Path;
        var root = RootObject;

        void AddTarget(string label, JPath array, Action<JsoncDocument>? prepare)
        {
            if (array.Equals(from.Parent)) return;
            _moveTo.DropDownItems.Add(label, null, (_, _) =>
            {
                CommitPending();
                var index = (_doc.Find(array) as JArray)?.Items.Count ?? 0;
                ApplyEdit(d =>
                {
                    prepare?.Invoke(d);
                    d.MoveItem(from, array, index);
                }, structural: true, selectKey: ActionKey(array.Append(index)));
            });
        }

        if (root["groups"] is JObject groups)
            foreach (var g in groups.Properties)
                if (g.Value is JArray) AddTarget($"Group: {g.Name}", new JPath("groups", g.Name), null);
        if (root["profiles"] is JArray profiles)
        {
            if (_moveTo.DropDownItems.Count > 0) _moveTo.DropDownItems.Add(new ToolStripSeparator());
            for (var p = 0; p < profiles.Items.Count; p++)
            {
                var ppath = new JPath("profiles", p);
                var name = (profiles.Items[p] as JObject)?.GetString("name") ?? $"Profile {p + 1}";
                foreach (var (key, label) in Phases)
                {
                    var target = ppath.Append(key);
                    AddTarget($"{name} › {label}", target, d => d.Ensure(ppath, key, array: true));
                }
            }
        }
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
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================================================================ status and chrome

    private void Revalidate()
    {
        try
        {
            ConfigLoader.LoadText(_doc.Text);
            SetStatus("✓ Config is valid", error: false);
        }
        catch (Exception ex)
        {
            var lines = ex.Message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var first = lines.Length > 1 && lines[0].EndsWith(':') ? lines[1].TrimStart('•', ' ') : lines.FirstOrDefault() ?? ex.Message;
            SetStatus($"⚠ {first}{(lines.Length > 2 ? $"  (+{lines.Length - 2} more – click)" : "  (click for details)")}", error: true);
            _statusDetail = ex.Message;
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
        Text = $"RampStart – config{(IsDirty ? " •" : "")}  ({_path})";
        var info = Selected;
        var item = SelectedItem() is not null;
        var isAction = info?.Kind == NodeKind.Action;
        _add.Enabled = info?.Kind is NodeKind.Action or NodeKind.Group or NodeKind.Phase;
        _duplicate.Enabled = item;
        _delete.Enabled = item || info?.Kind == NodeKind.Group;
        _up.Enabled = _down.Enabled = item;
        _moveTo.Enabled = _toggle.Enabled = isAction;
        _rename.Enabled = info?.Kind == NodeKind.Group;
        if (isAction && _doc.Find(info!.Path) is JObject o)
            _toggle.Text = o["enabled"] is JValue { Kind: JValueKind.False } ? "Enable" : "Disable";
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
