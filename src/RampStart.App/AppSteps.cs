using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using RampStart.Core.Config;
using RampStart.Core.Scan;

namespace RampStart.App;

/// <summary>
/// Builds one-line "start" and "stop" steps for apps picked in Scan or dropped on the config editor
/// (.exe files, shortcuts and internet shortcuts).
/// </summary>
internal static class AppSteps
{
    /// <summary>A step ready to insert, and what to call it in messages.</summary>
    public sealed record Step(string Json, string Name, string? Comment = null);

    /// <summary>Where a step can go: a group or a profile phase.</summary>
    public sealed record Target(string Label, JPath Path)
    {
        public bool IsGroup => Path.Count == 2 && Path.Segments[0] is "groups";
        public string? GroupName => IsGroup ? (string)Path.Last : null;
        public override string ToString() => Label;
    }

    /// <summary>Every group, then every profile's pre-, in- and post-flight.</summary>
    public static List<Target> Targets(RampConfig cfg)
    {
        var list = cfg.Groups.Keys.Select(g => new Target($"Group: {g}", new JPath("groups", g))).ToList();
        for (var i = 0; i < cfg.Profiles.Count; i++)
        {
            var name = cfg.Profiles[i].Name;
            list.Add(new Target($"{name} › Pre-flight", new JPath("profiles", i, "preFlight")));
            list.Add(new Target($"{name} › In-flight", new JPath("profiles", i, "inFlight")));
            list.Add(new Target($"{name} › Post-flight", new JPath("profiles", i, "postFlight")));
        }
        return list;
    }

    public static Step Stop(ScanEntry e) => new(
        "{ \"type\": \"stop\", " +
        (e.DisplayName.Equals(e.Name, StringComparison.OrdinalIgnoreCase) ? "" : $"\"name\": {Q(e.DisplayName)}, ") +
        $"\"process\": {Q(e.Name)}, \"restore\": true }}",
        e.DisplayName);

    /// <summary>A start step for a running app, or null (with the reason) if it can't be started that way.</summary>
    public static Step? Start(ScanEntry e, out string? problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(e.Path))
        {
            problem = $"{e.DisplayName}: its program file couldn't be read";
            return null;
        }
        var json = $"{{ \"type\": \"launch\", \"name\": {Q(e.DisplayName)}, \"path\": {Q(e.Path)}";
        if (!Path.GetFileNameWithoutExtension(e.Path).Equals(e.Name, StringComparison.OrdinalIgnoreCase))
            json += $", \"processName\": {Q(e.Name)}";
        if (e.Elevated)
        {
            // RampStart can't start an admin app directly; leave it off until a scheduled task is set up.
            return new Step(json + ", \"enabled\": false }", e.DisplayName,
                "runs as administrator: set Start via = scheduledTask and its task, then enable");
        }
        return new Step(json + " }", e.DisplayName);
    }

    /// <summary>
    /// A start step for a dropped file: an .exe, a shortcut (.lnk, including Start-menu shortcuts to
    /// Store apps) or an internet shortcut (.url, e.g. a Steam game). Null (with the reason) otherwise.
    /// </summary>
    public static Step? FromFile(string file, out string? problem)
    {
        problem = null;
        var ext = Path.GetExtension(file).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(file);
        try
        {
            switch (ext)
            {
                case ".exe":
                {
                    var desc = FileVersionInfo.GetVersionInfo(file).FileDescription;
                    if (string.IsNullOrWhiteSpace(desc) || desc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) desc = name;
                    return new Step($"{{ \"type\": \"launch\", \"name\": {Q(desc.Trim())}, \"path\": {Q(file)} }}", desc.Trim());
                }
                case ".lnk":
                    return FromShortcut(file, name, out problem);
                case ".url":
                {
                    var line = File.ReadLines(file).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase));
                    var url = line is null ? null : line[4..].Trim();
                    if (string.IsNullOrEmpty(url)) { problem = $"{name}: no URL in the shortcut"; return null; }
                    return new Step($"{{ \"type\": \"launch\", \"name\": {Q(name)}, \"via\": \"shell\", \"path\": {Q(url)} }}", name,
                        "opened through its link; set Process name if it should be detected or closed");
                }
                default:
                    if (Directory.Exists(file)) { problem = $"{name}: is a folder"; return null; }
                    // Scripts, documents…: let Windows open them with their usual program.
                    return new Step($"{{ \"type\": \"launch\", \"name\": {Q(name)}, \"via\": \"shell\", \"path\": {Q(file)} }}", name);
            }
        }
        catch (Exception ex)
        {
            problem = $"{name}: {ex.Message}";
            return null;
        }
    }

    private static Step? FromShortcut(string lnk, string name, out string? problem)
    {
        problem = null;
        var link = (IShellLinkW)new ShellLinkComObject();
        try
        {
            ((IPersistFile)link).Load(lnk, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var target = sb.ToString();
            sb.Clear(); link.GetArguments(sb, sb.Capacity);
            var args = sb.ToString();
            sb.Clear(); link.GetWorkingDirectory(sb, sb.Capacity);
            var wd = sb.ToString();
            link.GetShowCmd(out var show);

            var json = new StringBuilder($"{{ \"type\": \"launch\", \"name\": {Q(name)}");
            if (string.IsNullOrEmpty(target))
            {
                // No file target: a Store app (or other shell item). Use its shell: address.
                var appId = ShellParsingName(link);
                if (appId is null) { problem = $"{name}: the shortcut doesn't point at a program RampStart can start"; return null; }
                json.Append($", \"via\": \"shell\", \"path\": {Q(appId)}");
            }
            else
            {
                var isExe = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                if (!isExe) json.Append(", \"via\": \"shell\"");
                json.Append($", \"path\": {Q(target)}");
                if (args.Length > 0) json.Append($", \"arguments\": {Q(args)}");
                if (wd.Length > 0) json.Append($", \"workingDirectory\": {Q(wd)}");
            }
            if (show == SW_SHOWMINNOACTIVE || show == 2 /* SW_SHOWMINIMIZED */) json.Append(", \"window\": \"minimized\"");
            json.Append(" }");
            return new Step(json.ToString(), name);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    /// <summary>shell:AppsFolder\{AUMID} for a shortcut to a Store app, else null.</summary>
    private static string? ShellParsingName(IShellLinkW link)
    {
        link.GetIDList(out var pidl);
        if (pidl == IntPtr.Zero) return null;
        try
        {
            if (SHGetNameFromIDList(pidl, SIGDN_DESKTOPABSOLUTEPARSING, out var p) != 0 || p == IntPtr.Zero) return null;
            string parsing;
            try { parsing = Marshal.PtrToStringUni(p) ?? ""; }
            finally { Marshal.FreeCoTaskMem(p); }
            const string appsFolder = "::{4234D49B-0245-4DF3-B780-3893943456E1}\\";
            return parsing.StartsWith(appsFolder, StringComparison.OrdinalIgnoreCase)
                ? "shell:AppsFolder\\" + parsing[appsFolder.Length..]
                : null;
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    private static string Q(string s) => JsoncDocument.Quote(s);

    // ------------------------------------------------------------ shortcut interop

    private const int SW_SHOWMINNOACTIVE = 7;
    private const uint SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000;

    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdnName, out IntPtr ppszName);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkComObject { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
