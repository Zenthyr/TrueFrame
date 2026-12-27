using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>Chooses which logical processors a game should use (processor group 0 only).</summary>
public static class CpuTopology
{
    public readonly record struct Core(byte EfficiencyClass, long Mask);
    public readonly record struct L3(uint Bytes, long Mask);

    /// <summary>Returns 0 when the affinity should be left alone.</summary>
    public static long ChooseGameMask(IReadOnlyList<Core> cores, IReadOnlyList<L3> caches)
    {
        if (cores.Count == 0) return 0;
        // Asymmetric X3D: several L3s, one much larger. Keep that whole CCD, core 0 included.
        if (caches.Count > 1)
        {
            var big = caches.MaxBy(c => c.Bytes);
            if (big.Bytes >= 64 << 20 && caches.Any(c => c.Bytes < big.Bytes)) return big.Mask;
        }
        byte fastest = cores.Max(c => c.EfficiencyClass);
        long all = cores.Where(c => c.EfficiencyClass == fastest).Aggregate(0L, (m, c) => m | c.Mask);
        long withoutCore0 = cores.Where(c => c.EfficiencyClass == fastest && (c.Mask & 1) == 0)
            .Aggregate(0L, (m, c) => m | c.Mask);
        // On small CPUs, giving up a core costs more than avoiding its interrupts.
        return BitOperations.PopCount((ulong)withoutCore0) >= 8 ? withoutCore0 : all;
    }

    /// <summary>Physical cores of processor group 0.</summary>
    public static IReadOnlyList<Core> Cores()
    {
        var cores = new List<Core>();
        Walk(0, (p, o) =>
        {
            if (Marshal.ReadInt16(p, o + 40) == 0)
                cores.Add(new(Marshal.ReadByte(p, o + 9), Marshal.ReadInt64(p, o + 32)));
        });
        return cores;
    }

    public static long GameMask()
    {
        var cores = Cores();
        var caches = new List<L3>();
        Walk(2, (p, o) =>
        {
            if (Marshal.ReadByte(p, o + 8) == 3 && Marshal.ReadInt16(p, o + 48) == 0)
                caches.Add(new((uint)Marshal.ReadInt32(p, o + 12), Marshal.ReadInt64(p, o + 40)));
        });
        return ChooseGameMask(cores, caches);
    }

    private static void Walk(int relation, Action<IntPtr, int> read)
    {
        int length = 0;
        GetLogicalProcessorInformationEx(relation, IntPtr.Zero, ref length);
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformationEx(relation, buffer, ref length)) throw new Win32Exception();
            for (int offset = 0; offset < length; offset += Marshal.ReadInt32(buffer, offset + 4))
                read(buffer, offset);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relation, IntPtr buffer, ref int length);
}
