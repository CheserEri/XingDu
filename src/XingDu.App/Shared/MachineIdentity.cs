using Microsoft.Win32;

namespace XingDu.Shared;

/// <summary>
/// Stable hardware/machine identifier used to recognize the same physical computer
/// even when different app data directories or reinstalls generate different device ids.
/// </summary>
public static class MachineIdentity
{
    private static readonly Lazy<string> Cached = new(Load);

    public static string MachineId => Cached.Value;

    private static string Load()
    {
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string guid && !string.IsNullOrWhiteSpace(guid))
                return guid.Trim().ToLowerInvariant();
        }
        catch
        {
        }
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string guid && !string.IsNullOrWhiteSpace(guid))
                return guid.Trim().ToLowerInvariant();
        }
        catch
        {
        }
        return "";
    }
}
