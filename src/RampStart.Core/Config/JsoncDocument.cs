using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RampStart.Core.Config;

// A small JSONC (JSON with comments and trailing commas) model that remembers where every value sits
// in the source text, so the config editor can change one value, add or remove an entry, or move an
// entry, and leave every other character – comments, blank lines, alignment – exactly as it was.

public abstract class JNode
{
    /// <summary>Offset of the value's first character.</summary>
    public int Start { get; internal set; }
    /// <summary>Offset just past the value's last character.</summary>
    public int End { get; internal set; }
}

public enum JValueKind { String, Number, True, False, Null }

public sealed class JValue : JNode
{
    public JValueKind Kind { get; internal set; }
    /// <summary>Source text of the value, quotes and escapes included.</summary>
    public string Raw { get; internal set; } = "";
    /// <summary>Unescaped text for strings; null otherwise.</summary>
    public string? String { get; internal set; }
}

public sealed class JProperty
{
    public string Name { get; internal set; } = "";
    /// <summary>Offset of the key's opening quote.</summary>
    public int KeyStart { get; internal set; }
    /// <summary>Offset just past the key's closing quote.</summary>
    public int KeyEnd { get; internal set; }
    public JNode Value { get; internal set; } = null!;
}

public sealed class JObject : JNode
{
    public List<JProperty> Properties { get; } = new();

    /// <summary>Property by name; config keys are matched case-insensitively, as the loader does.</summary>
    public JProperty? Get(string name) =>
        Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public JNode? this[string name] => Get(name)?.Value;

    public string? GetString(string name) => (this[name] as JValue)?.String;
}

public sealed class JArray : JNode
{
    public List<JNode> Items { get; } = new();
}

public sealed class JsoncException(string message, int offset, int line, int column)
    : Exception($"{message} (line {line}, column {column})")
{
    public int Offset { get; } = offset;
    public int Line { get; } = line;
    public int Column { get; } = column;
}

/// <summary>Address of a node: property names (string) and array indexes (int) from the root.</summary>
public sealed class JPath : IEquatable<JPath>
{
    private readonly object[] _segments;

    public JPath(params object[] segments) => _segments = segments;

    public static JPath Root { get; } = new();

    public IReadOnlyList<object> Segments => _segments;
    public int Count => _segments.Length;
    public object Last => _segments[^1];

    public JPath Append(object segment) => new([.. _segments, segment]);
    public JPath Parent => new(_segments[..^1]);

    public override string ToString()
    {
        var sb = new StringBuilder();
        foreach (var s in _segments)
        {
            if (s is int i) sb.Append('[').Append(i).Append(']');
            else { if (sb.Length > 0) sb.Append('.'); sb.Append(s); }
        }
        return sb.ToString();
    }

    public bool Equals(JPath? other) => other is not null && ToString() == other.ToString();
    public override bool Equals(object? obj) => Equals(obj as JPath);
    public override int GetHashCode() => ToString().GetHashCode();
}

/// <summary>
/// A JSONC text plus its parse tree. Every edit changes <see cref="Text"/> in place and re-parses,
/// so node offsets are always current. Edits address nodes by <see cref="JPath"/>.
/// </summary>
public sealed class JsoncDocument
{
    private static readonly JsonSerializerOptions LiteralOptions = new()
    {
        // The file is local and hand-edited: keep "–", "é" and quotes readable rather than \u escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Text { get; private set; }
    public JNode Root { get; private set; }
    /// <summary>"\r\n" or "\n", whichever the file uses.</summary>
    public string NewLine { get; private set; }

    public JsoncDocument(string text)
    {
        Text = text;
        Root = Parse(text);
        NewLine = text.Contains("\r\n") ? "\r\n" : "\n";
    }

    private void SetText(string text)
    {
        var root = Parse(text); // throws before anything changes if an edit produced bad JSON
        Text = text;
        Root = root;
    }

    // ---------------------------------------------------------------- reading

    public JNode? Find(JPath path)
    {
        JNode? node = Root;
        foreach (var seg in path.Segments)
        {
            node = (node, seg) switch
            {
                (JObject o, string name) => o[name],
                (JArray a, int i) when i >= 0 && i < a.Items.Count => a.Items[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>The "// comment" on the same line after a value (after its comma), if any.</summary>
    public string? TrailingComment(JNode node) => Trailing(node.End).Comment;

    /// <summary>The value as one compact line: { "a": 1, "b": [2, 3] }. Comments inside are dropped.</summary>
    public static string Compact(JNode node) => node switch
    {
        JValue v => v.Raw,
        JObject { Properties.Count: 0 } => "{}",
        JObject o => "{ " + string.Join(", ", o.Properties.Select(p => $"{Quote(p.Name)}: {Compact(p.Value)}")) + " }",
        JArray { Items.Count: 0 } => "[]",
        JArray a => "[" + string.Join(", ", a.Items.Select(Compact)) + "]",
        _ => "",
    };

    /// <summary>JSON string literal, without escaping non-ASCII.</summary>
    public static string Quote(string s) => JsonSerializer.Serialize(s, LiteralOptions);

    /// <summary>JSON literal for a CLR value (string, bool, number, enum as camelCase string).</summary>
    public static string Literal(object? value) => value switch
    {
        null => "null",
        string s => Quote(s),
        bool b => b ? "true" : "false",
        Enum e => Quote(JsonNamingPolicy.CamelCase.ConvertName(e.ToString())),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Quote(value.ToString() ?? ""),
    };

    // ---------------------------------------------------------------- editing

    /// <summary>Replace a value (found by path) with new JSON text.</summary>
    public void Replace(JPath path, string json)
    {
        var node = Find(path) ?? throw new InvalidOperationException($"Nothing at {path}");
        SetText(Text[..node.Start] + Reindent(json, "", IndentOf(node.Start)) + Text[node.End..]);
    }

    /// <summary>Set (or add) a property; a null value removes it.</summary>
    public void SetProperty(JPath objectPath, string name, string? json)
    {
        if (Find(objectPath) is not JObject obj) throw new InvalidOperationException($"No object at {objectPath}");
        var existing = obj.Get(name);
        if (json is null)
        {
            if (existing != null) RemoveEntry(obj, obj.Properties.IndexOf(existing));
            return;
        }
        if (existing != null) { Replace(objectPath.Append(existing.Name), json); return; }
        InsertEntry(obj, obj.Properties.Count, $"{Quote(name)}: {json}", null);
    }

    /// <summary>Make sure objectPath.name is an object/array, adding an empty one if it's missing.</summary>
    public void Ensure(JPath objectPath, string name, bool array, int index = -1)
    {
        if (Find(objectPath) is not JObject obj) throw new InvalidOperationException($"No object at {objectPath}");
        if (obj[name] != null) return;
        InsertEntry(obj, index < 0 ? obj.Properties.Count : Math.Min(index, obj.Properties.Count),
            $"{Quote(name)}: {(array ? "[]" : "{}")}", null);
    }

    public void InsertItem(JPath arrayPath, int index, string json, string? comment = null)
    {
        if (Find(arrayPath) is not JArray arr) throw new InvalidOperationException($"No array at {arrayPath}");
        InsertEntry(arr, Math.Clamp(index, 0, arr.Items.Count), json, comment);
    }

    public void InsertProperty(JPath objectPath, int index, string name, string json, string? comment = null)
    {
        if (Find(objectPath) is not JObject obj) throw new InvalidOperationException($"No object at {objectPath}");
        if (obj.Get(name) != null) throw new InvalidOperationException($"\"{name}\" already exists");
        InsertEntry(obj, Math.Clamp(index, 0, obj.Properties.Count), $"{Quote(name)}: {json}", comment);
    }

    /// <summary>Remove the item or property at path.</summary>
    public void Remove(JPath path)
    {
        var parent = Find(path.Parent) ?? throw new InvalidOperationException($"Nothing at {path.Parent}");
        var index = (parent, path.Last) switch
        {
            (JArray a, int i) when i >= 0 && i < a.Items.Count => i,
            (JObject o, string n) when o.Get(n) is { } p => o.Properties.IndexOf(p),
            _ => throw new InvalidOperationException($"Nothing at {path}"),
        };
        RemoveEntry(parent, index);
    }

    /// <summary>Rename a property, keeping its value and position.</summary>
    public void RenameProperty(JPath objectPath, string oldName, string newName)
    {
        if (Find(objectPath) is not JObject obj || obj.Get(oldName) is not { } p)
            throw new InvalidOperationException($"No \"{oldName}\" at {objectPath}");
        if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase) && obj.Get(newName) != null)
            throw new InvalidOperationException($"\"{newName}\" already exists");
        SetText(Text[..p.KeyStart] + Quote(newName) + Text[p.KeyEnd..]);
    }

    /// <summary>The source text of an entry (item, or property incl. key) and its trailing comment.</summary>
    public (string Json, string? Comment) Extract(JPath path)
    {
        var node = Find(path) ?? throw new InvalidOperationException($"Nothing at {path}");
        var start = node.Start;
        if (path.Last is string name && Find(path.Parent) is JObject o && o.Get(name) is { } p) start = p.KeyStart;
        var indent = StartsLine(start) ? IndentOf(start) : "";
        return (Reindent(Text[start..node.End], indent, ""), Trailing(node.End).Comment);
    }

    /// <summary>
    /// Move an array item to another array (or elsewhere in the same one), with its trailing comment.
    /// toIndex is the position in the target array after the item has been removed.
    /// </summary>
    public void MoveItem(JPath from, JPath toArray, int toIndex)
    {
        var (json, comment) = Extract(from);
        var before = Text;
        Remove(from);
        try { InsertItem(toArray, toIndex, json, comment); }
        catch { SetText(before); throw; }
    }

    // ---------------------------------------------------------------- entry insert / remove

    private record struct Entry(int Start, int End);

    private static List<Entry> Entries(JNode container) => container switch
    {
        JObject o => o.Properties.Select(p => new Entry(p.KeyStart, p.Value.End)).ToList(),
        JArray a => a.Items.Select(i => new Entry(i.Start, i.End)).ToList(),
        _ => throw new InvalidOperationException("Not a container"),
    };

    private void InsertEntry(JNode container, int index, string entry, string? comment)
    {
        var entries = Entries(container);
        var t = Text;
        var nl = NewLine;
        var open = t[container.Start];
        var close = t[container.End - 1];
        var multiline = t.IndexOf('\n', container.Start, container.End - container.Start) >= 0;
        var commentText = comment is null ? "" : $"   // {comment}";

        if (entries.Count == 0)
        {
            var closeLine = LineStart(container.End - 1);
            if (multiline && IsBlank(closeLine, container.End - 1))
            {
                // {\n   ...\n  }  → new line just above the closing bracket.
                var indent = IndentOf(container.End - 1) + "  ";
                SetText(t.Insert(closeLine, $"{indent}{Reindent(entry, "", indent)},{commentText}{nl}"));
            }
            else
            {
                // {} or [] → expand onto separate lines.
                var parentIndent = IndentOf(LineStart(container.Start));
                var indent = parentIndent + "  ";
                SetText(t[..container.Start] +
                        $"{open}{nl}{indent}{Reindent(entry, "", indent)},{commentText}{nl}{parentIndent}{close}" +
                        t[container.End..]);
            }
            return;
        }

        if (index < entries.Count)
        {
            var target = entries[index];
            if (multiline && StartsLine(target.Start))
            {
                var indent = IndentOf(target.Start);
                SetText(t.Insert(LineStart(target.Start), $"{indent}{Reindent(entry, "", indent)},{commentText}{nl}"));
            }
            else SetText(t.Insert(target.Start, $"{entry}, "));
            return;
        }

        // Append after the last entry.
        var last = entries[^1];
        var trail = Trailing(last.End);
        if (multiline && StartsLine(last.Start) && trail.ReachesEol)
        {
            var indent = IndentOf(last.Start);
            var lineEnd = trail.End;                                   // before the newline
            var insertAt = lineEnd < t.Length ? AfterNewline(lineEnd) : lineEnd;
            var prefix = lineEnd < t.Length ? "" : nl;
            var s = t.Insert(insertAt, $"{prefix}{indent}{Reindent(entry, "", indent)},{commentText}{nl}");
            if (!trail.HasComma) s = s.Insert(last.End, ",");          // lower offset, so insertAt is unaffected
            SetText(s);
        }
        else SetText(t.Insert(last.End, $", {entry}"));
    }

    private void RemoveEntry(JNode container, int index)
    {
        var entries = Entries(container);
        var e = entries[index];
        var t = Text;
        var trail = Trailing(e.End);

        if (StartsLine(e.Start) && trail.ReachesEol)
        {
            // Whole lines: indentation through the trailing comment and the newline.
            var end = trail.End < t.Length ? AfterNewline(trail.End) : trail.End;
            SetText(t[..LineStart(e.Start)] + t[end..]);
        }
        else if (index + 1 < entries.Count)
            SetText(t[..e.Start] + t[entries[index + 1].Start..]);     // "a, b" → "b"
        else if (index > 0)
            SetText(t[..entries[index - 1].End] + t[e.End..]);         // "a, b" → "a" (keeps a trailing comma)
        else
            SetText(t[..e.Start] + t[(trail.HasComma ? trail.CommaEnd : e.End)..]);
    }

    // ---------------------------------------------------------------- text helpers

    private record struct TrailInfo(bool HasComma, int CommaEnd, string? Comment, int End, bool ReachesEol);

    /// <summary>What follows a value on its line: optional comma, optional // comment.</summary>
    private TrailInfo Trailing(int pos)
    {
        var t = Text;
        var i = pos;
        while (i < t.Length && (t[i] == ' ' || t[i] == '\t')) i++;
        var hasComma = i < t.Length && t[i] == ',';
        var commaEnd = hasComma ? ++i : pos;
        while (i < t.Length && (t[i] == ' ' || t[i] == '\t')) i++;
        string? comment = null;
        if (i + 1 < t.Length && t[i] == '/' && t[i + 1] == '/')
        {
            var stop = t.IndexOf('\n', i);
            if (stop < 0) stop = t.Length;
            if (stop > i && t[stop - 1] == '\r') stop--;
            comment = t[(i + 2)..stop].Trim();
            i = stop;
        }
        var reachesEol = i >= t.Length || t[i] == '\r' || t[i] == '\n';
        return new TrailInfo(hasComma, commaEnd, comment, i, reachesEol);
    }

    private int LineStart(int pos) => pos <= 0 ? 0 : Text.LastIndexOf('\n', pos - 1) + 1;

    /// <summary>Whitespace at the start of pos's line.</summary>
    private string IndentOf(int pos)
    {
        var ls = LineStart(pos);
        var i = ls;
        while (i < Text.Length && (Text[i] == ' ' || Text[i] == '\t')) i++;
        return Text[ls..i];
    }

    private bool IsBlank(int from, int to)
    {
        for (var i = from; i < to; i++) if (Text[i] != ' ' && Text[i] != '\t') return false;
        return true;
    }

    /// <summary>Only whitespace before pos on its line.</summary>
    private bool StartsLine(int pos) => IsBlank(LineStart(pos), pos);

    private int AfterNewline(int pos)
    {
        var i = pos;
        if (i < Text.Length && Text[i] == '\r') i++;
        if (i < Text.Length && Text[i] == '\n') i++;
        return i;
    }

    /// <summary>Re-indent the second and later lines of a multi-line snippet.</summary>
    private static string Reindent(string text, string from, string to)
    {
        if (!text.Contains('\n') || from == to) return text;
        var lines = text.Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var l = lines[i];
            lines[i] = from.Length > 0 && l.StartsWith(from, StringComparison.Ordinal) ? to + l[from.Length..]
                : from.Length == 0 ? to + l
                : l;
        }
        return string.Join('\n', lines);
    }

    // ---------------------------------------------------------------- parser

    public static JNode Parse(string text) => new Parser(text).ParseDocument();

    private sealed class Parser(string t)
    {
        private int _i;

        public JNode ParseDocument()
        {
            if (t.Length > 0 && t[0] == '﻿') _i = 1;
            SkipTrivia();
            var root = ParseValue();
            SkipTrivia();
            if (_i < t.Length) Fail("Unexpected text after the end of the document");
            return root;
        }

        private JNode ParseValue()
        {
            if (_i >= t.Length) Fail("Unexpected end of file");
            return t[_i] switch
            {
                '{' => ParseObject(),
                '[' => ParseArray(),
                '"' => ParseString(),
                't' => ParseWord("true", JValueKind.True),
                'f' => ParseWord("false", JValueKind.False),
                'n' => ParseWord("null", JValueKind.Null),
                var c when c == '-' || char.IsAsciiDigit(c) => ParseNumber(),
                var c => Fail<JNode>($"Unexpected '{c}'"),
            };
        }

        private JObject ParseObject()
        {
            var o = new JObject { Start = _i };
            _i++;
            SkipTrivia();
            while (true)
            {
                if (_i >= t.Length) Fail("Missing '}'");
                if (t[_i] == '}') { _i++; break; }
                if (t[_i] != '"') Fail("Expected a property name in double quotes");
                var key = ParseString();
                SkipTrivia();
                if (_i >= t.Length || t[_i] != ':') Fail("Expected ':'");
                _i++;
                SkipTrivia();
                var value = ParseValue();
                o.Properties.Add(new JProperty { Name = key.String!, KeyStart = key.Start, KeyEnd = key.End, Value = value });
                SkipTrivia();
                if (_i < t.Length && t[_i] == ',') { _i++; SkipTrivia(); continue; }
                if (_i < t.Length && t[_i] == '}') { _i++; break; }
                Fail("Expected ',' or '}'");
            }
            o.End = _i;
            return o;
        }

        private JArray ParseArray()
        {
            var a = new JArray { Start = _i };
            _i++;
            SkipTrivia();
            while (true)
            {
                if (_i >= t.Length) Fail("Missing ']'");
                if (t[_i] == ']') { _i++; break; }
                a.Items.Add(ParseValue());
                SkipTrivia();
                if (_i < t.Length && t[_i] == ',') { _i++; SkipTrivia(); continue; }
                if (_i < t.Length && t[_i] == ']') { _i++; break; }
                Fail("Expected ',' or ']'");
            }
            a.End = _i;
            return a;
        }

        private JValue ParseString()
        {
            var start = _i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (_i >= t.Length || t[_i] == '\n') Fail("Unterminated string");
                var c = t[_i++];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                if (_i >= t.Length) Fail("Unterminated string");
                var e = t[_i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        ushort code = 0;
                        if (_i + 4 > t.Length || !ushort.TryParse(t.AsSpan(_i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            Fail("Bad \\u escape");
                        sb.Append((char)code);
                        _i += 4;
                        break;
                    default: Fail($"Bad escape '\\{e}'"); break;
                }
            }
            return new JValue { Kind = JValueKind.String, Start = start, End = _i, Raw = t[start.._i], String = sb.ToString() };
        }

        private JValue ParseNumber()
        {
            var start = _i;
            while (_i < t.Length && (char.IsAsciiDigit(t[_i]) || t[_i] is '-' or '+' or '.' or 'e' or 'E')) _i++;
            var raw = t[start.._i];
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) Fail($"Bad number '{raw}'");
            return new JValue { Kind = JValueKind.Number, Start = start, End = _i, Raw = raw };
        }

        private JValue ParseWord(string word, JValueKind kind)
        {
            if (string.CompareOrdinal(t, _i, word, 0, word.Length) != 0) Fail($"Expected {word}");
            var start = _i;
            _i += word.Length;
            return new JValue { Kind = kind, Start = start, End = _i, Raw = word };
        }

        private void SkipTrivia()
        {
            while (_i < t.Length)
            {
                var c = t[_i];
                if (char.IsWhiteSpace(c)) { _i++; continue; }
                if (c == '/' && _i + 1 < t.Length && t[_i + 1] == '/')
                {
                    while (_i < t.Length && t[_i] != '\n') _i++;
                    continue;
                }
                if (c == '/' && _i + 1 < t.Length && t[_i + 1] == '*')
                {
                    var close = t.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                    if (close < 0) Fail("Unterminated /* comment");
                    _i = close + 2;
                    continue;
                }
                break;
            }
        }

        private void Fail(string message) => throw Error(message);
        private T Fail<T>(string message) => throw Error(message);

        private JsoncException Error(string message)
        {
            var pos = Math.Min(_i, t.Length);
            var line = 1;
            var lineStart = 0;
            for (var k = 0; k < pos; k++)
                if (t[k] == '\n') { line++; lineStart = k + 1; }
            return new JsoncException(message, pos, line, pos - lineStart + 1);
        }
    }
}
