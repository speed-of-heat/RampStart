using System.Management;
using System.Text.RegularExpressions;

namespace RampStart.Core.Win32;

/// <summary>A USB/HID device model that's plugged in: its VID_xxxx&amp;PID_yyyy and the best name Windows has for it.</summary>
public sealed record UsbDevice(string VidPid, string Name, IReadOnlyList<string> AllNames)
{
    /// <summary>The "when" pattern that matches it: *VID_xxxx&amp;PID_yyyy*.</summary>
    public string Pattern => $"*{VidPid}*";
}

public static class DeviceHelper
{
    private static readonly Regex VidPidRx = new(@"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Present USB/HID devices grouped by vendor + product ID (one physical device usually shows up as
    /// several PnP entries). Names like "USB Composite Device" are passed over for a more specific one.
    /// </summary>
    public static IReadOnlyList<UsbDevice> ListUsbDevices()
    {
        var entries = new List<(string VidPid, string Name)>();
        using var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT DeviceID, Name FROM Win32_PnPEntity WHERE Present = TRUE");
        using var results = searcher.Get();
        foreach (var o in results)
        {
            using (o)
            {
                var id = o["DeviceID"] as string ?? "";
                var m = VidPidRx.Match(id);
                if (!m.Success) continue;
                entries.Add((m.Value.ToUpperInvariant(), (o["Name"] as string ?? "").Trim()));
            }
        }
        return entries
            .GroupBy(e => e.VidPid)
            .Select(g =>
            {
                var names = g.Select(e => e.Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var best = names.FirstOrDefault(n => !IsGeneric(n)) ?? names.FirstOrDefault() ?? g.Key;
                return new UsbDevice(g.Key, best, names);
            })
            .OrderBy(d => IsGeneric(d.Name)).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsGeneric(string name) =>
        name.StartsWith("USB ", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("HID", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Generic ", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Root Hub", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Instance IDs of all currently present PnP devices (the same set
    /// <c>Get-PnpDevice -PresentOnly</c> returns), via cfgmgr32.
    /// </summary>
    public static IReadOnlyList<string> GetPresentDeviceIds()
    {
        const uint flags = NativeMethods.CM_GETIDLIST_FILTER_PRESENT;
        // The list can change between the size call and the fetch; retry a few times.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (NativeMethods.CM_Get_Device_ID_List_Size(out var len, null, flags) != NativeMethods.CR_SUCCESS)
                break;
            var buffer = new char[len];
            var cr = NativeMethods.CM_Get_Device_ID_List(null, buffer, len, flags);
            if (cr == NativeMethods.CR_SUCCESS)
                return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        Log.Warn("Could not enumerate present devices via cfgmgr32.");
        return Array.Empty<string>();
    }
}
