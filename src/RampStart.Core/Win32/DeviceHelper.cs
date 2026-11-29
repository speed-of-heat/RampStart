namespace RampStart.Core.Win32;

public static class DeviceHelper
{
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
