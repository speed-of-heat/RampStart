using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace RampStart.Core.Win32;

public enum TitleMatch { Contains, Exact, StartsWith, Regex }

public sealed record WindowInfo(IntPtr Handle, uint ProcessId, string Title, bool Visible);

public static class WindowHelper
{
    public static List<WindowInfo> EnumerateTopLevel(bool includeHidden = false)
    {
        var list = new List<WindowInfo>();
        NativeMethods.EnumWindows((h, _) =>
        {
            var visible = NativeMethods.IsWindowVisible(h);
            if (!visible && !includeHidden) return true;
            NativeMethods.GetWindowThreadProcessId(h, out var pid);
            var len = NativeMethods.GetWindowTextLength(h);
            var sb = new StringBuilder(len + 1);
            if (len > 0) NativeMethods.GetWindowText(h, sb, sb.Capacity);
            list.Add(new WindowInfo(h, pid, sb.ToString(), visible));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<WindowInfo> Find(string? title, TitleMatch match, string? processName, bool includeHidden = false)
    {
        HashSet<uint>? pids = null;
        if (!string.IsNullOrWhiteSpace(processName))
            pids = ProcessHelper.Find(processName).Select(p => (uint)p.Id).ToHashSet();

        Regex? rx = match == TitleMatch.Regex && title != null
            ? new Regex(title, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : null;

        return EnumerateTopLevel(includeHidden).Where(w =>
        {
            if (pids != null && !pids.Contains(w.ProcessId)) return false;
            // When matching on process only, prefer windows that actually have a title (main windows).
            if (string.IsNullOrEmpty(title)) return pids != null && w.Title.Length > 0;
            return match switch
            {
                TitleMatch.Exact => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase),
                TitleMatch.StartsWith => w.Title.StartsWith(title, StringComparison.OrdinalIgnoreCase),
                TitleMatch.Regex => rx!.IsMatch(w.Title),
                _ => w.Title.Contains(title, StringComparison.OrdinalIgnoreCase),
            };
        }).ToList();
    }

    public static void Minimise(IntPtr h) => NativeMethods.ShowWindow(h, NativeMethods.SW_MINIMIZE);
    public static void Hide(IntPtr h) => NativeMethods.ShowWindow(h, NativeMethods.SW_HIDE);
    public static void Restore(IntPtr h) => NativeMethods.ShowWindow(h, NativeMethods.SW_RESTORE);
    public static void Close(IntPtr h) => NativeMethods.PostMessage(h, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    /// <summary>
    /// Bring a window to the foreground. Windows blocks SetForegroundWindow from background
    /// processes; a synthetic Alt press is the long-standing, documented-in-practice workaround.
    /// </summary>
    public static bool Focus(IntPtr h)
    {
        if (NativeMethods.IsIconic(h)) NativeMethods.ShowWindow(h, NativeMethods.SW_RESTORE);
        NativeMethods.keybd_event(NativeMethods.VK_MENU, 0, 0, UIntPtr.Zero);
        var ok = NativeMethods.SetForegroundWindow(h);
        NativeMethods.keybd_event(NativeMethods.VK_MENU, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        return ok;
    }

    /// <summary>Post WM_CLOSE to every top-level window (visible or not) owned by the process.</summary>
    public static int PostCloseToProcess(Process p)
    {
        var count = 0;
        foreach (var w in EnumerateTopLevel(includeHidden: true).Where(w => w.ProcessId == (uint)p.Id))
        {
            Close(w.Handle);
            count++;
        }
        return count;
    }
}
