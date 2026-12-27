using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

[Flags]
public enum UsbKind { Other = 0, Mouse = 1, Keyboard = 2, Audio = 4, Camera = 8, Storage = 16, Hub = 32 }

/// <summary>One physical USB device. SuperSpeed is null when the hub could not be queried.</summary>
public sealed record UsbDevice(string Id, string Name, UsbKind Kind, string ControllerId, string ControllerName,
    string HubId, uint? Port, bool BehindExternalHub, bool? SuperSpeed, bool? BusPoweredHub = null);

public sealed record UsbFinding(string Code, string Message, IReadOnlyList<string> DeviceIds);

/// <summary>Read-only USB topology and checks. Needs no admin rights and changes nothing.</summary>
public sealed class UsbDiagnosticsService
{
    private static readonly Guid DeviceProperties = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid BusProperties = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2");
    private static readonly Guid HubInterface = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");
    private const uint IoctlNodeInformation = 0x220408, IoctlConnectionInformationExV2 = 0x22045C;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey { public Guid FormatId; public uint PropertyId; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string? deviceId, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Child(out uint child, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Sibling(out uint sibling, uint devInst, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint devInst, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key,
        out uint type, [Out] byte[] buffer, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid classGuid, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid classGuid, string deviceId, [Out] char[] buffer, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        byte[] output, int outputSize, out int returned, IntPtr overlapped);

    private sealed record Node(string Id, uint Instance, List<Node> Children);

    public IReadOnlyList<UsbDevice> Scan()
    {
        if (CM_Locate_DevNodeW(out uint root, null, 0) != 0)
            throw new InvalidOperationException("Windows did not return the device tree.");
        var devices = new List<UsbDevice>();
        Walk(Build(root), devices);
        return devices;
    }

    private static Node Build(uint instance)
    {
        var buffer = new char[512];
        string id = CM_Get_Device_IDW(instance, buffer, (uint)buffer.Length, 0) == 0
            ? new string(buffer).TrimEnd('\0') : "";
        var children = new List<Node>();
        for (bool more = CM_Get_Child(out uint child, instance, 0) == 0; more;
             more = CM_Get_Sibling(out child, child, 0) == 0)
            children.Add(Build(child));
        return new(id, instance, children);
    }

    /// <summary>A root hub marks a host controller: its parent is the controller.</summary>
    private static void Walk(Node node, List<UsbDevice> into)
    {
        foreach (var child in node.Children)
        {
            if (child.Id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase))
                AddHubChildren(child, node.Id, Name(node.Instance, node.Id), false, null, into);
            else Walk(child, into);
        }
    }

    private static void AddHubChildren(Node hub, string controllerId, string controllerName, bool external,
        bool? busPowered, List<UsbDevice> into)
    {
        foreach (var child in hub.Children)
        {
            uint? port = UInt(child.Instance, DeviceProperties, 30); // DEVPKEY_Device_Address
            var service = Text(child.Instance, DeviceProperties, 6) ?? "";
            bool isHub = service.Equals("USBHUB3", StringComparison.OrdinalIgnoreCase)
                || service.Equals("usbhub", StringComparison.OrdinalIgnoreCase);
            var kind = isHub ? UsbKind.Hub : KindOf(child);
            into.Add(new(child.Id, Name(child.Instance, child.Id), kind, controllerId, controllerName, hub.Id, port,
                external, port is { } number ? IsSuperSpeed(hub.Id, number) : null, busPowered));
            if (isHub) AddHubChildren(child, controllerId, controllerName, true, IsBusPowered(child.Id), into);
        }
    }

    private static UsbKind KindOf(Node node)
    {
        var kind = (Text(node.Instance, DeviceProperties, 9) ?? "").ToLowerInvariant() switch
        {
            "mouse" => UsbKind.Mouse,
            "keyboard" => UsbKind.Keyboard,
            "media" or "audioendpoint" => UsbKind.Audio,
            "camera" or "image" => UsbKind.Camera,
            _ => UsbKind.Other
        };
        var service = Text(node.Instance, DeviceProperties, 6) ?? "";
        if (service.Equals("USBSTOR", StringComparison.OrdinalIgnoreCase) ||
            service.Equals("UASPStor", StringComparison.OrdinalIgnoreCase)) kind |= UsbKind.Storage;
        return node.Children.Aggregate(kind, (all, child) => all | KindOf(child));
    }

    // Bus-reported description (usually the product name), then friendly name, then driver description.
    private static string Name(uint instance, string id) =>
        Text(instance, BusProperties, 4) ?? Text(instance, DeviceProperties, 14)
        ?? Text(instance, DeviceProperties, 2) ?? id;

    private static byte[]? Property(uint instance, Guid format, uint property, uint expectedType)
    {
        var key = new DevPropKey { FormatId = format, PropertyId = property };
        var buffer = new byte[1024];
        uint size = (uint)buffer.Length;
        return CM_Get_DevNode_PropertyW(instance, ref key, out uint type, buffer, ref size, 0) == 0
            && type == expectedType ? buffer[..(int)size] : null;
    }

    private static string? Text(uint instance, Guid format, uint property) =>
        Property(instance, format, property, 0x12) is { } bytes // DEVPROP_TYPE_STRING
            ? Encoding.Unicode.GetString(bytes).TrimEnd('\0') : null;

    private static uint? UInt(uint instance, Guid format, uint property) =>
        Property(instance, format, property, 7) is { Length: 4 } bytes ? BitConverter.ToUInt32(bytes) : null;

    private static SafeFileHandle? OpenHub(string hubId)
    {
        var guid = HubInterface;
        if (CM_Get_Device_Interface_List_SizeW(out uint length, ref guid, hubId, 0) != 0 || length <= 1) return null;
        var buffer = new char[length];
        if (CM_Get_Device_Interface_ListW(ref guid, hubId, buffer, length, 0) != 0) return null;
        var path = new string(buffer).Split('\0')[0];
        // GENERIC_WRITE, FILE_SHARE_WRITE, OPEN_EXISTING: what the hub IOCTLs require.
        var handle = CreateFileW(path, 0x40000000, 2, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        return null;
    }

    private static bool? IsSuperSpeed(string hubId, uint port)
    {
        using var hub = OpenHub(hubId);
        if (hub is null) return null;
        // USB_NODE_CONNECTION_INFORMATION_EX_V2: port, length, supported protocols (USB 3), flags.
        var data = new byte[16];
        BitConverter.GetBytes(port).CopyTo(data, 0);
        BitConverter.GetBytes(data.Length).CopyTo(data, 4);
        BitConverter.GetBytes(4).CopyTo(data, 8);
        return DeviceIoControl(hub, IoctlConnectionInformationExV2, data, data.Length, data, data.Length, out _, IntPtr.Zero)
            ? (BitConverter.ToUInt32(data, 12) & 1) != 0 : null;
    }

    private static bool? IsBusPowered(string hubId)
    {
        using var hub = OpenHub(hubId);
        if (hub is null) return null;
        // USB_NODE_INFORMATION (packed): 4-byte node type, 71-byte hub descriptor, HubIsBusPowered.
        var data = new byte[76];
        return DeviceIoControl(hub, IoctlNodeInformation, data, data.Length, data, data.Length, out _, IntPtr.Zero)
            ? data[75] != 0 : null;
    }

    /// <summary>Name-based guess; Windows does not report whether a device is a radio receiver.</summary>
    public static bool LooksWireless(string name) =>
        new[] { "receiver", "wireless", "dongle", "2.4g", "lightspeed", "hyperspeed", "slipstream" }
            .Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<UsbFinding> Analyze(IReadOnlyList<UsbDevice> devices)
    {
        var findings = new List<UsbFinding>();
        foreach (var d in devices)
        {
            bool input = (d.Kind & (UsbKind.Mouse | UsbKind.Audio)) != 0;
            if ((d.Kind & (UsbKind.Mouse | UsbKind.Keyboard)) != 0 && LooksWireless(d.Name))
            {
                var noisy = devices.Where(o => o.Id != d.Id && o.HubId == d.HubId && o.SuperSpeed == true).ToList();
                if (noisy.Count > 0)
                    findings.Add(new("usb.rf", $"{d.Name} looks like a wireless receiver and shares a hub with USB 3 device(s): "
                        + $"{string.Join(", ", noisy.Select(n => n.Name))}. If the sockets are close, move the receiver "
                        + "to a USB 2 port or an extension cable near the mouse.", noisy.Select(n => n.Id).Prepend(d.Id).ToList()));
            }
            if (!input) continue;
            var cameras = devices.Where(o => o.Id != d.Id && o.ControllerId == d.ControllerId
                && o.Kind.HasFlag(UsbKind.Camera)).ToList();
            if (cameras.Count > 0)
                findings.Add(new("usb.shared", $"{d.Name} shares {d.ControllerName} with "
                    + $"{string.Join(", ", cameras.Select(c => c.Name))}. If you see stutter while it records, "
                    + "try a port on another controller.", cameras.Select(c => c.Id).Prepend(d.Id).ToList()));
            if (d.BehindExternalHub)
                findings.Add(new("usb.hub", $"{d.Name} is connected through a hub. A direct motherboard port removes one hop.",
                    new[] { d.Id }));
        }
        foreach (var group in devices.Where(d => d.BusPoweredHub == true).GroupBy(d => d.HubId).Where(g => g.Count() > 1))
            findings.Add(new("usb.power", $"{group.Count()} devices share a bus-powered hub and the power of one port: "
                + $"{string.Join(", ", group.Select(d => d.Name))}. Use a powered hub if any of them disconnects.",
                group.Select(d => d.Id).ToList()));
        return findings;
    }
}
