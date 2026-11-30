namespace RampStart.Core.Engine;

/// <summary>
/// Lets actions talk to the user without Core depending on WinForms. The tray app sets the handlers;
/// with no UI attached, AskAsync returns -1 and Notify only logs.
/// </summary>
public static class UserPrompt
{
    /// <summary>(heading, text, buttons) → index of the button chosen.</summary>
    public static Func<string, string, string[], Task<int>>? AskHandler { get; set; }
    /// <summary>(title, text) → show a non-blocking notification.</summary>
    public static Action<string, string>? NotifyHandler { get; set; }

    public static Task<int> AskAsync(string heading, string text, params string[] buttons) =>
        AskHandler?.Invoke(heading, text, buttons) ?? Task.FromResult(-1);

    public static void Notify(string title, string text)
    {
        Log.Info($"{title}: {text}");
        try { NotifyHandler?.Invoke(title, text); } catch { }
    }
}

/// <summary>Thrown by an action to end the session on purpose (teardown still runs).</summary>
public sealed class AbortSessionException(string reason) : Exception(reason);
