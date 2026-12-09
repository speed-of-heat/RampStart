namespace RampStart.App;

/// <summary>
/// Colours the UI uses for meaning (hints, success, problems). Light only for now;
/// dark and follow-Windows come with the theme setting.
/// </summary>
internal static class Theme
{
    public static Color Text => SystemColors.ControlText;
    public static Color Hint => SystemColors.GrayText;
    public static Color Success => Color.ForestGreen;
    public static Color Danger => Color.Firebrick;
}

/// <summary>Grey explanatory text next to or under a control.</summary>
internal sealed class HintLabel : Label
{
    public HintLabel()
    {
        AutoSize = true;
        ForeColor = Theme.Hint;
    }
}
