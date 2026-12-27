using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace TrueFrame.Services;

/// <summary>Backs OperationType.GroupMember: a user SID's membership in a local group SID.</summary>
internal static class GroupMemberNative
{
    public static bool IsMember(string userSid, string groupSid)
    {
        var status = NetLocalGroupGetMembers(null, GroupName(groupSid), 0, out var buffer, -1,
            out var read, out _, IntPtr.Zero);
        try
        {
            if (status != 0) throw new Win32Exception(status);
            var user = new SecurityIdentifier(userSid);
            for (var i = 0; i < read; i++)
                if (user.Equals(new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size))))
                    return true;
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) _ = NetApiBufferFree(buffer);
        }
    }

    public static void Set(string userSid, string groupSid, bool member)
    {
        var sid = new SecurityIdentifier(userSid);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var entry = pinned.AddrOfPinnedObject(); // LOCALGROUP_MEMBERS_INFO_0
            var status = member
                ? NetLocalGroupAddMembers(null, GroupName(groupSid), 0, ref entry, 1)
                : NetLocalGroupDelMembers(null, GroupName(groupSid), 0, ref entry, 1);
            // 1378: already a member. 1377: not a member. Both are the wanted state.
            if (status != 0 && status != (member ? 1378 : 1377)) throw new Win32Exception(status);
        }
        finally { pinned.Free(); }
    }

    // The group name is localized, so it is looked up from the SID.
    private static string GroupName(string sid) =>
        new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value.Split('\\')[^1];

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buffer,
        int maxLength, out int read, out int total, IntPtr resume);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref IntPtr entry, int count);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupDelMembers(string? server, string group, int level, ref IntPtr entry, int count);
    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
