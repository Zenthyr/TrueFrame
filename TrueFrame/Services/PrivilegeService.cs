using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace TrueFrame.Services;

/// <summary>Whether the account running this process is the one signed in to the desktop session.</summary>
public enum DesktopUserMatch { Same, Different, Unknown }

public enum RelaunchResult { Started, Cancelled, Failed }

/// <summary>Result of a capability check. <see cref="Reason"/> is null when allowed.</summary>
public readonly record struct CapabilityGate(bool Allowed, string? Reason);

/// <summary>
/// Detects elevation and the over-the-shoulder case (elevated with another account), then gates
/// machine-wide and per-user work. Both facts are fixed for the life of the process.
/// </summary>
public sealed class PrivilegeService
{
    public const string AdminRequired = "Admin Required";
    public const string DifferentUser =
        "Per-user settings are disabled because this window runs as a different account than the signed-in desktop user.";
    public const string UnverifiedUser =
        "Per-user settings are disabled because the signed-in desktop user could not be verified.";

    private const int CurrentSession = -1;
    private const int ErrorCancelled = 1223; // the UAC prompt was declined
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    public bool IsElevated { get; }
    public DesktopUserMatch DesktopUser { get; }

    public bool CanWriteMachine => Check(writesMachine: true, writesPerUser: false).Allowed;
    public bool CanWritePerUser => Check(writesMachine: false, writesPerUser: true).Allowed;

    public PrivilegeService()
    {
        using var identity = WindowsIdentity.GetCurrent();
        IsElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        DesktopUser = MatchDesktopUser(identity.User);
    }

    /// <summary>Gates an operation by what it writes. An operation writing both must pass both rules.</summary>
    public CapabilityGate Check(bool writesMachine, bool writesPerUser) =>
        Evaluate(IsElevated, DesktopUser, writesMachine, writesPerUser);

    /// <summary>
    /// Starts an elevated copy of this program. The caller must release its single-instance mutex first
    /// and exit when the result is <see cref="RelaunchResult.Started"/>.
    /// </summary>
    public static RelaunchResult RelaunchAsAdministrator(IEnumerable<string> arguments, out string? error)
    {
        error = null;
        var path = Environment.ProcessPath;
        if (path is null)
        {
            error = "The program path could not be determined.";
            return RelaunchResult.Failed;
        }
        var info = new ProcessStartInfo(path) { UseShellExecute = true, Verb = "runas" };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            return RelaunchResult.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return RelaunchResult.Cancelled;
        }
        catch (Win32Exception ex)
        {
            error = ex.Message;
            return RelaunchResult.Failed;
        }
    }

    internal static CapabilityGate Evaluate(
        bool elevated, DesktopUserMatch user, bool writesMachine, bool writesPerUser)
    {
        if (writesPerUser && user == DesktopUserMatch.Different)
            return new(false, DifferentUser);
        // Fail closed only when elevated: that is where another account's hive is a realistic target.
        if (writesPerUser && elevated && user == DesktopUserMatch.Unknown)
            return new(false, UnverifiedUser);
        if (writesMachine && !elevated)
            return new(false, AdminRequired);
        return new(true, null);
    }

    private static DesktopUserMatch MatchDesktopUser(SecurityIdentifier? processUser)
    {
        if (processUser is null) return DesktopUserMatch.Unknown;
        string? name = QuerySession(WtsUserName);
        string? domain = QuerySession(WtsDomainName);
        if (string.IsNullOrEmpty(name)) return DesktopUserMatch.Unknown;
        try
        {
            var account = string.IsNullOrEmpty(domain) ? new NTAccount(name) : new NTAccount(domain, name);
            var sessionUser = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
            return sessionUser.Equals(processUser) ? DesktopUserMatch.Same : DesktopUserMatch.Different;
        }
        catch (SystemException ex) // IdentityNotMappedException, access denied, unreachable domain
        {
            System.Diagnostics.Debug.WriteLine("Desktop user lookup failed: " + ex.Message);
            return DesktopUserMatch.Unknown;
        }
    }

    private static string? QuerySession(int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, infoClass, out var buffer, out _))
        {
            System.Diagnostics.Debug.WriteLine("WTSQuerySessionInformation error " + Marshal.GetLastWin32Error());
            return null;
        }
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }
}
