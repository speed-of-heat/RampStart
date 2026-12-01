namespace RampStart.Core.Win32;

/// <summary>
/// Full paths for the Windows programs RampStart starts itself. Given a bare name, Windows searches other
/// folders before the Windows folder (RampStart's own install folder first) and would run a program of
/// the same name that it found there.
/// </summary>
public static class SystemPrograms
{
    private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static string Explorer { get; } = Path.Combine(WindowsDir, "explorer.exe");
    public static string Notepad { get; } = Path.Combine(Environment.SystemDirectory, "notepad.exe");
    public static string Schtasks { get; } = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
}
