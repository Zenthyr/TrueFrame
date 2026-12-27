using System.IO;
using System.Text;

namespace TrueFrame.Services;

public sealed record PlaybookStep(string Section, string Title, string Action, string TradeOff);

/// <summary>Turns an audit into a manual BIOS checklist. Firmware is never written from Windows.</summary>
public static class BiosPlaybook
{
    public static IReadOnlyList<PlaybookStep> Generate(BiosAudit a)
    {
        var steps = new List<PlaybookStep>();
        void Add(string section, string title, string action, string tradeOff) => steps.Add(new(section, title, action, tradeOff));

        Add("Before you start", "Record and recover", "Photograph every value before changing it. Change one thing at a time. To revert, restore the value or load Optimized Defaults.",
            "Defaults also reset boot order and fan curves.");
        Add("Before you start", "BitLocker", "Save the recovery key and suspend BitLocker before a BIOS update or firmware change.",
            "Without the key you can be locked out of the drive.");
        Add("Before you start", "Security settings", "Leave Secure Boot and TPM as they are." +
            (a.AntiCheatSafeMode ? " An anti-cheat that needs them is present; leave virtualization-based security alone too." : ""),
            "Changing them can stop games or Windows from starting.");

        if (a.Modules.Count == 0) Add("Memory", "Memory not reported", "Windows returned no module data. Check slots and speed in the BIOS.", "None.");
        else
        {
            if (a.Modules.Count == 1)
                Add("Memory", "Single module", $"1 of {a.Slots?.ToString() ?? "?"} slots reported in use. Add a matching module for dual channel.",
                    "Soldered or unusual boards can report this wrongly.");
            else
                Add("Memory", "Channel placement", $"{a.Modules.Count} of {a.Slots?.ToString() ?? "?"} slots in use. Confirm in the manual that they are on different channels (often A2 and B2).",
                    "Windows cannot verify channel placement reliably.");

            uint now = a.Modules.Min(m => m.ConfiguredMts), rated = a.Modules.Max(m => m.RatedMts);
            bool ddr5 = a.Modules.Any(m => m.SmbiosType is 34 or 35);
            bool ddr4 = a.Modules.Any(m => m.SmbiosType is 26 or 30);
            if (now > 0 && now < rated)
                Add("Memory", "Below reported speed", $"Running {now} MT/s, modules report {rated} MT/s. Enable XMP/EXPO if the BIOS offers it.",
                    "XMP/EXPO is overclocking and can be unstable.");
            else if ((ddr4 && now is 2133 or 2400 or 2666) || (ddr5 && now == 4800))
                Add("Memory", "Possibly at JEDEC default", $"Running {now} MT/s. Compare with the speed on the kit label; SMBIOS may hide the XMP/EXPO rating.",
                    "Laptop and prebuilt boards often have no XMP/EXPO.");

            if (a.Laptop)
                Add("Memory", "Sub-timings", "Most laptop firmware locks timings. Do not use unlock tools or modified firmware.", "A bad flash can brick the laptop.");
            else if (now > 0 && (ddr4 || ddr5))
            {
                long Clocks(int ns) => (long)Math.Ceiling(ns * (double)now / 2000);
                const string risk = "Die-dependent (verify). Errors can corrupt files; run a memory test after each change.";
                Add("Sub-timings", "tREFI", "Conservative 32768, tight 65535.", "Needs cool DIMMs. " + risk);
                Add("Sub-timings", "tRFC", ddr5 ? $"Conservative {Clocks(260)} clocks (260 ns), tight {Clocks(160)} (160 ns, typically Hynix only)."
                    : $"Conservative {Clocks(350)} clocks (350 ns), tight {Clocks(280)} (280 ns).", risk);
                Add("Sub-timings", "tRRD_S / tRRD_L / tFAW", ddr5 ? "Conservative 8 / 16 / 40, tight 8 / 8 / 32." : "Conservative 6 / 8 / 24, tight 4 / 6 / 16.", risk);
            }
        }

        if (a.CpuVendor == "AuthenticAMD")
        {
            if (!a.Laptop)
            {
                Add("AMD", "Memory clock ratio", "Keep UCLK = MEMCLK (1:1). On AM4 also match FCLK to MEMCLK; on AM5 leave FCLK on Auto or about 2000 MHz (verify).",
                    "Above the chip's limit, errors or a forced 1:2 ratio cost performance.");
                Add("AMD", "PBO and Curve Optimizer", "If offered, start at -10 all cores, then tune per core in steps of 5. Test idle, light load and full load; watch WHEA event 19." +
                    (a.Cpu.Contains("X3D", StringComparison.OrdinalIgnoreCase) ? " X3D parts have lower voltage and thermal limits: add no manual voltage." : ""),
                    "Unstable offsets often crash at idle. May affect warranty.");
            }
        }
        else if (a.CpuVendor == "GenuineIntel")
        {
            Add("Intel", "BIOS and microcode", "Update the BIOS from the board or laptop vendor, especially on 13th and 14th gen desktop chips, then use Intel default power settings.",
                "A failed update can brick the board; use AC power.");
            if (!a.Laptop)
                Add("Intel", "AC/DC loadline and TVB", "Keep AC and DC loadline at the vendor's matched values and leave TVB enabled. Tune only with a stress test ready.",
                    "Lowering AC loadline undervolts and can crash.");
        }

        Add("Power", "C-States", "Leave enabled. Test with them off only if latency traces point to them.", "Off raises idle heat and can reduce boost clocks.");
        Add("Power", "Spread Spectrum", "Leave on Auto. Disabling it rarely gives a measurable gain.", "Off can increase electromagnetic interference.");

        var discrete = a.Gpus.Where(g => g.Vendor is "NVIDIA" or "AMD").ToList();
        foreach (var gpu in discrete)
        {
            if (gpu.LargestBarBytes is not { } bar)
                Add("PCIe", $"ReBAR: {gpu.Name}", "Could not read the BAR size. Check GPU-Z or the vendor control panel.", "None.");
            else if (bar > 256UL << 20)
                Add("PCIe", $"ReBAR: {gpu.Name}", $"Looks active ({bar >> 20} MiB BAR). No change.", "Some games run slower with it.");
            else
                Add("PCIe", $"ReBAR: {gpu.Name}", $"Looks off ({bar >> 20} MiB BAR). If GPU and board support it, enable Above 4G Decoding and Resizable BAR; CSM must be off.",
                    "Turning CSM off can stop an MBR (legacy) Windows install from booting.");
        }

        if (a.Laptop && discrete.Count > 0)
            Add("Graphics", "MUX / Optimus", a.Gpus.Any(g => g.Vendor == "Intel") || a.Gpus.Count > discrete.Count
                ? "Hybrid graphics is visible. If the laptop has a MUX switch, discrete mode may lower latency."
                : "Only the discrete GPU is visible. No change for gaming.", "Discrete mode uses more battery.");

        Add("Windows security", "VBS / HVCI", $"VBS: {State(a.VbsRunning)}. HVCI: {State(a.HvciRunning)}. Reported only; no change suggested.",
            "Turning them off weakens security and can break anti-cheat.");
        return steps;

        static string State(bool? v) => v switch { true => "running", false => "off", null => "unknown" };
    }

    public static string ToMarkdown(BiosAudit a)
    {
        var text = new StringBuilder($"# TrueFrame BIOS Playbook\n\n{a.Board} | BIOS {a.BiosVersion} | {a.Cpu}\n");
        foreach (var section in Generate(a).GroupBy(s => s.Section))
        {
            text.Append($"\n## {section.Key}\n\n");
            foreach (var s in section) text.Append($"- [ ] **{s.Title}**: {s.Action} *Trade-off: {s.TradeOff}*\n");
        }
        return text.ToString();
    }

    /// <summary>Creates a new file only; an existing file is never overwritten.</summary>
    public static void Export(BiosAudit audit, string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(ToMarkdown(audit));
    }
}
