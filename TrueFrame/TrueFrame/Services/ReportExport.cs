using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrueFrame.Services;

public sealed record ReportRow(string Check, string Status, string Detail);
public sealed record SupportReport(string AppVersion, string Windows, string Score, DateTimeOffset Taken,
    IReadOnlyList<ReportRow> Rows);

/// <summary>
/// Offline exports. Every text field is redacted first. Redaction is pattern based, so device names that
/// contain a person's name can remain: review before sharing.
/// </summary>
public static partial class ReportExport
{
    public static string Redact(string text, string? user = null, string? machine = null)
    {
        text = ProfilePath().Replace(text, "${root}<user>");
        text = Email().Replace(text, "<email>");
        text = Sid().Replace(text, "<sid>");
        text = DeviceInstance().Replace(text, "${id}\\<serial>");
        text = Serial().Replace(text, "${label}<serial>");
        text = Mac().Replace(text, "<mac>");
        text = Ipv4().Replace(text, "<ip>");
        text = Ipv6Candidate().Replace(text, m =>
            IPAddress.TryParse(m.Value, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? "<ip>" : m.Value);
        foreach (var (name, label) in new[]
                 { (user ?? Environment.UserName, "<user>"), (machine ?? Environment.MachineName, "<pc>") })
            if (name.Length > 1)
                text = Regex.Replace(text, $@"(?<![\w<]){Regex.Escape(name)}(?![\w>])", label, RegexOptions.IgnoreCase);
        return text;
    }

    public static SupportReport Redacted(SupportReport report) => report with
    {
        Rows = report.Rows.Select(r => new ReportRow(Redact(r.Check), r.Status, Redact(r.Detail))).ToList()
    };

    public static string ToMarkdown(SupportReport report)
    {
        static string Cell(string s) => s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ")
            .Replace("@", "@\u200B"); // no accidental Discord mentions
        var r = Redacted(report);
        var text = new StringBuilder()
            .AppendLine($"**TrueFrame {r.AppVersion}** · {r.Windows} · score {r.Score} · {r.Taken:yyyy-MM-dd HH:mm}")
            .AppendLine()
            .AppendLine("| Check | Status | Detail |")
            .AppendLine("|---|---|---|");
        foreach (var row in r.Rows) text.AppendLine($"| {Cell(row.Check)} | {Cell(row.Status)} | {Cell(row.Detail)} |");
        return text.ToString();
    }

    public static string ToJson(SupportReport report) =>
        JsonSerializer.Serialize(Redacted(report), new JsonSerializerOptions { WriteIndented = true });

    public static string ToCsv(SupportReport report)
    {
        static string Cell(string s)
        {
            if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; // spreadsheet formula injection
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        var text = new StringBuilder("Check,Status,Detail\r\n");
        foreach (var row in Redacted(report).Rows)
            text.Append($"{Cell(row.Check)},{Cell(row.Status)},{Cell(row.Detail)}\r\n");
        return text.ToString();
    }

    public static string ToHtml(SupportReport report)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var r = Redacted(report);
        var text = new StringBuilder("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<title>TrueFrame report</title><style>body{font-family:Segoe UI,sans-serif;margin:24px}")
            .Append("table{border-collapse:collapse}td,th{border:1px solid #999;padding:6px 10px;text-align:left}</style></head><body>")
            .Append($"<h1>TrueFrame {E(r.AppVersion)}</h1><p>{E(r.Windows)} · score {E(r.Score)} · {r.Taken:yyyy-MM-dd HH:mm}</p>")
            .Append("<table><tr><th>Check</th><th>Status</th><th>Detail</th></tr>");
        foreach (var row in r.Rows)
            text.Append($"<tr><td>{E(row.Check)}</td><td>{E(row.Status)}</td><td>{E(row.Detail)}</td></tr>");
        return text.Append("</table></body></html>").ToString();
    }

    [GeneratedRegex(@"(?<root>[A-Za-z]:\\Users\\)[^\\/:*?""<>|\r\n]+")] private static partial Regex ProfilePath();
    [GeneratedRegex(@"[\w.+-]+@[\w-]+\.[\w.-]+")] private static partial Regex Email();
    [GeneratedRegex(@"\bS-1-\d+(-\d+)+\b")] private static partial Regex Sid();
    [GeneratedRegex(@"(?<id>\b(USB|HID|PCI|SCSI|USBSTOR|BTHENUM)\\[^\\\s]+)\\[^\s,;""']+", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceInstance();
    [GeneratedRegex(@"(?<label>\b(serial( number)?|s/n)\s*[:=#]\s*)[\w-]+", RegexOptions.IgnoreCase)]
    private static partial Regex Serial();
    [GeneratedRegex(@"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b")] private static partial Regex Mac();
    [GeneratedRegex(@"(?<![\d.])((25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(25[0-5]|2[0-4]\d|1?\d?\d)(?!\.?\d)")]
    private static partial Regex Ipv4();
    [GeneratedRegex(@"[0-9A-Fa-f]{0,4}:[0-9A-Fa-f:]*:[0-9A-Fa-f]{0,4}(%\w+)?")] private static partial Regex Ipv6Candidate();
}
