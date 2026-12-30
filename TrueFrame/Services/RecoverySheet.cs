using System.IO;
using System.Text;

namespace TrueFrame.Services;

/// <summary>TrueFrame_Recovery.txt: how to undo TrueFrame's changes when Windows misbehaves.</summary>
public static class RecoverySheet
{
    public const string FileName = "TrueFrame_Recovery.txt";

    /// <summary>Pure: builds the text. The user's SID is shown as HKCU.</summary>
    public static string Build(string exePath, bool portable, bool elevated,
        IReadOnlyList<SnapshotEntry> entries, DateTimeOffset now)
    {
        var folder = Path.GetDirectoryName(exePath) ?? "";
        var restore = $"start /wait \"\" \"{Path.GetFileName(exePath)}\" --restore-all" + (portable ? " --portable" : "");
        var sheet = new StringBuilder();
        void Line(string text = "") => sheet.Append(text).Append("\r\n");

        Line($"TrueFrame recovery sheet, written {now:yyyy-MM-dd HH:mm}");
        Line("Print this or take a photo: you may need it when this PC does not start normally.");
        Line();
        Line("A. WINDOWS STARTS (normal or Safe Mode)");
        Line("  1. Exit TrueFrame, including its tray icon.");
        Line("  2. Sign in with the same account, then open Command Prompt as Administrator.");
        Line("  3. Run these two lines:");
        Line($"       cd /d \"{folder}\"");
        Line($"       {restore}");
        Line("  4. Restart. In Safe Mode some items may fail: run the same lines again after a normal start.");
        Line();
        Line("B. WINDOWS DOES NOT START: force Safe Mode from the recovery environment (WinRE)");
        Line("  1. Turn the PC off during the Windows logo two times; on the third start choose");
        Line("     Troubleshoot > Advanced options > Command Prompt. BitLocker may ask for its recovery key.");
        Line("  2. Run:  bcdedit /set {default} safeboot minimal");
        Line("  3. Close the window, continue to Windows, then follow section A.");
        Line("  4. Before restarting, leave Safe Mode in the same Administrator prompt:");
        Line("       bcdedit /deletevalue {default} safeboot");
        Line("     Without this step the PC keeps starting in Safe Mode.");
        Line();
        Line("C. STILL BROKEN");
        Line("  In WinRE choose Troubleshoot > Advanced options > System Restore and pick a point.");
        Line("  TrueFrame itself cannot run inside WinRE.");
        Line();
        Line($"SAVED CHANGES ({entries.Count}): the state each item had before TrueFrame changed it");
        if (!elevated) Line("  Written without Administrator rights: machine-wide changes may be missing here.");
        foreach (var entry in entries)
        {
            var name = entry.Name.Length == 0 ? "" : " : " + entry.Name;
            var before = entry.ExistedBefore ? entry.Value?.GetRawText() ?? "unknown" : "did not exist";
            Line($"  [{entry.Type}] {CurrentUser(entry.Path)}{name}");
            Line($"       before: {before}   (tweak: {string.Join(", ", entry.Owners)})");
        }
        return sheet.ToString();
    }

    private static string CurrentUser(string path)
    {
        if (!path.StartsWith(@"HKU\", StringComparison.OrdinalIgnoreCase)) return path;
        int end = path.IndexOf('\\', 4);
        return end < 0 ? "HKCU" : "HKCU" + path[end..];
    }

    /// <summary>
    /// Writes to the folder and returns the file path. The old file is removed and a new one created, so an
    /// elevated process never writes through a link someone placed there.
    /// </summary>
    public static string Save(string directory, string content)
    {
        var file = Path.Combine(directory, FileName);
        File.Delete(file);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.Write(content);
        return file;
    }
}
