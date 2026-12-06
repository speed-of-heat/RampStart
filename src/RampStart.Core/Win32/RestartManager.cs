using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RampStart.Core.Win32;

/// <summary>
/// Close apps the way Windows does at sign-out or before an update: the Restart Manager sends each
/// app's windows the "session is ending, close now" request (WM_QUERYENDSESSION / WM_ENDSESSION with
/// ENDSESSION_CLOSEAPP). Apps then save their state through their own shutdown path – Chromium browsers
/// (Edge, Chrome) save every window and tab and record a clean exit – instead of having their windows
/// closed one by one.
/// </summary>
public static class RestartManager
{
    /// <summary>
    /// Ask the app's windowed processes to close as at session end. Returns how many processes were
    /// asked (0 = none had a top-level window, so nothing was sent).
    /// </summary>
    public static int RequestSessionEndClose(string processName)
    {
        var procs = ProcessHelper.Find(processName);
        try
        {
            // Only processes with top-level windows: they're the ones that handle the request. Helpers
            // without windows (browser renderers…) exit with them; registering those would make the
            // Restart Manager report a failure because it can't ask them politely.
            var windowed = WindowHelper.EnumerateTopLevel(includeHidden: true)
                .Select(w => (int)w.ProcessId).ToHashSet();
            var apps = new List<RM_UNIQUE_PROCESS>();
            foreach (var p in procs.Where(p => windowed.Contains(p.Id)))
            {
                try
                {
                    var ft = p.StartTime.ToFileTime();
                    apps.Add(new RM_UNIQUE_PROCESS
                    {
                        dwProcessId = p.Id,
                        ProcessStartTime = new System.Runtime.InteropServices.ComTypes.FILETIME
                        {
                            dwLowDateTime = (int)(ft & 0xFFFFFFFF),
                            dwHighDateTime = (int)(ft >> 32),
                        },
                    });
                }
                catch (Exception ex) { Log.Debug($"    {processName} ({p.Id}): can't read its start time: {ex.Message}"); }
            }
            if (apps.Count == 0) return 0;

            var key = new StringBuilder(CCH_RM_SESSION_KEY + 1);
            Check(RmStartSession(out var session, 0, key), "RmStartSession");
            try
            {
                Check(RmRegisterResources(session, 0, null, (uint)apps.Count, apps.ToArray(), 0, null), "RmRegisterResources");
                // No force flag: apps that don't agree to close are left running (the caller decides what next).
                var hr = RmShutdown(session, 0, IntPtr.Zero);
                if (hr == ERROR_FAIL_SHUTDOWN)
                    Log.Info($"    {processName}: some windows didn't agree to close");
                else Check(hr, "RmShutdown");
            }
            finally { RmEndSession(session); }
            return apps.Count;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    private static void Check(int result, string call)
    {
        if (result != 0) throw new InvalidOperationException($"{call} failed ({result}: {new System.ComponentModel.Win32Exception(result).Message})");
    }

    private const int CCH_RM_SESSION_KEY = 32;
    private const int ERROR_FAIL_SHUTDOWN = 351;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint sessionHandle, uint nFiles, string[]? files,
        uint nApplications, RM_UNIQUE_PROCESS[] applications, uint nServices, string[]? services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint sessionHandle, uint actionFlags, IntPtr statusCallback);
}
