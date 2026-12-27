using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

/// <summary>
/// Refuses user-hive paths that pass through a registry symbolic link, which a user can create
/// to redirect an elevated write into HKLM.
/// </summary>
internal static class RegistryLinkGuard
{
    private const uint OpenLink = 0x8;                  // REG_OPTION_OPEN_LINK
    private const int QueryValue64 = 0x0001 | 0x0100;   // KEY_QUERY_VALUE | KEY_WOW64_64KEY
    private const uint RegLink = 6;
    private const int Success = 0;
    private const int FileNotFound = 2;

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyEx(
        SafeRegistryHandle key, string subKey, uint options, int access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueEx(
        SafeRegistryHandle key, string valueName, IntPtr reserved, out uint type, IntPtr data, ref uint size);

    /// <param name="subKey">Path under HKEY_USERS, starting with the user's SID.</param>
    public static void EnsureNoLinks(string subKey)
    {
        using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
        var parts = subKey.Split('\\');
        for (int count = 1; count <= parts.Length; count++)
        {
            // Windows itself links <SID>\Software\Classes to <SID>_Classes.
            if (count == 3 && parts[1].Equals("Software", StringComparison.OrdinalIgnoreCase) &&
                parts[2].Equals("Classes", StringComparison.OrdinalIgnoreCase)) continue;

            var path = string.Join('\\', parts, 0, count);
            int code = RegOpenKeyEx(users.Handle, path, OpenLink, QueryValue64, out var handle);
            using (handle)
            {
                if (code == FileNotFound) return; // nothing below a missing key can be a link
                if (code != Success) throw new Win32Exception(code);
                uint size = 0;
                int query = RegQueryValueEx(handle, "SymbolicLinkValue", IntPtr.Zero, out uint type, IntPtr.Zero, ref size);
                if (query == Success && type == RegLink)
                    throw new InvalidOperationException($@"HKU\{path} is a registry link; refusing to write.");
                if (query != Success && query != FileNotFound) throw new Win32Exception(query);
            }
        }
    }
}
