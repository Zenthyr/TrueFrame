using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>LSA account rights. Only "Lock pages in memory" is ever read or written.</summary>
internal static class UserRightNative
{
    public const string LockMemory = "SeLockMemoryPrivilege";
    private const uint ObjectNameNotFound = 0xC0000034;
    // VIEW_LOCAL_INFORMATION | CREATE_ACCOUNT | LOOKUP_NAMES
    private const uint Access = 0x1 | 0x10 | 0x800;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [DllImport("advapi32.dll")]
    private static extern uint LsaOpenPolicy(IntPtr system, ref ObjectAttributes attributes, uint access, out IntPtr policy);
    [DllImport("advapi32.dll")]
    private static extern uint LsaEnumerateAccountRights(IntPtr policy, byte[] sid, out IntPtr rights, out uint count);
    [DllImport("advapi32.dll")]
    private static extern uint LsaAddAccountRights(IntPtr policy, byte[] sid, UnicodeString[] rights, uint count);
    [DllImport("advapi32.dll")]
    private static extern uint LsaRemoveAccountRights(IntPtr policy, byte[] sid,
        [MarshalAs(UnmanagedType.U1)] bool allRights, UnicodeString[] rights, uint count);
    [DllImport("advapi32.dll")] private static extern uint LsaFreeMemory(IntPtr buffer);
    [DllImport("advapi32.dll")] private static extern uint LsaClose(IntPtr policy);
    [DllImport("advapi32.dll")] private static extern int LsaNtStatusToWinError(uint status);

    /// <summary>True if the right is assigned to the account itself (not through a group).</summary>
    public static bool Has(string sid) => WithPolicy(policy =>
    {
        uint status = LsaEnumerateAccountRights(policy, Binary(sid), out var rights, out uint count);
        if (status == ObjectNameNotFound) return false; // the account holds no rights at all
        Check(status);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<UnicodeString>(rights + i * Marshal.SizeOf<UnicodeString>());
                if (Marshal.PtrToStringUni(item.Buffer, item.Length / 2) == LockMemory) return true;
            }
            return false;
        }
        finally { LsaFreeMemory(rights); }
    });

    public static void Set(string sid, bool granted)
    {
        if (Has(sid) == granted) return;
        WithPolicy(policy =>
        {
            var name = Marshal.StringToHGlobalUni(LockMemory);
            try
            {
                var rights = new[] { new UnicodeString {
                    Buffer = name, Length = (ushort)(LockMemory.Length * 2),
                    MaximumLength = (ushort)((LockMemory.Length + 1) * 2) } };
                Check(granted ? LsaAddAccountRights(policy, Binary(sid), rights, 1)
                    : LsaRemoveAccountRights(policy, Binary(sid), false, rights, 1));
                return true;
            }
            finally { Marshal.FreeHGlobal(name); }
        });
    }

    private static bool WithPolicy(Func<IntPtr, bool> action)
    {
        var attributes = new ObjectAttributes();
        Check(LsaOpenPolicy(IntPtr.Zero, ref attributes, Access, out var policy));
        try { return action(policy); }
        finally { LsaClose(policy); }
    }

    private static byte[] Binary(string sid)
    {
        var identifier = new SecurityIdentifier(sid);
        var bytes = new byte[identifier.BinaryLength];
        identifier.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
    }
}

/// <summary>Grants the signed-in user "Lock pages in memory" so programs can ask for large pages.</summary>
public sealed class LockPagesService(RegistryBackupService backup, PrivilegeService privileges)
{
    public const string TweakId = "memory:lock-pages";

    /// <summary>Needs admin to read the policy.</summary>
    public bool IsGranted() => UserRightNative.Has(CurrentSid());

    public void Grant(bool safeMode)
    {
        // The elevated account must be the desktop user, or the right goes to the wrong account.
        var gate = privileges.Check(writesMachine: true, writesPerUser: true);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
        backup.Apply(new TweakDefinition
        {
            Id = TweakId,
            NameKey = TweakId,
            Risk = RiskLevel.Advanced,
            AntiCheatSafe = true,
            RequiresAdmin = true,
            RequiresReboot = true,
            Domain = TweakDomain.Memory,
            Evidence = EvidenceTier.Anecdotal,
            ImprovesText = "Lets programs that support large pages request them. Most games do not, so expect no FPS change.",
            TradeOffText = "Programs running as you can lock RAM that Windows cannot page out. Sign out to take effect.",
            Operations = new[]
            {
                new TweakOperation
                {
                    Type = OperationType.UserRight, Path = CurrentSid(), Name = UserRightNative.LockMemory,
                    Value = JsonSerializer.SerializeToElement(true)
                }
            }
        }, safeMode);
    }

    public List<string> Revert() => backup.Revert(TweakId);

    private static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }
}
