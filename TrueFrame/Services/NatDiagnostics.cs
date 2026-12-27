using System.Net;
using System.Net.Sockets;

namespace TrueFrame.Services;

/// <summary>Double-NAT and CGNAT hints from a trace and, if the user types it, the router's WAN address.</summary>
public static class NatDiagnostics
{
    public static IReadOnlyList<string> Analyze(IReadOnlyList<Hop> hops, IPAddress? routerWan = null)
    {
        var findings = new List<string>();
        if (routerWan is not null)
        {
            if (IsCarrierGrade(routerWan)) findings.Add("CGNAT: the router's WAN address is in 100.64.0.0/10. Port forwarding will not work; ask the ISP for a public address.");
            else if (!RouteHistoryService.IsPublic(routerWan)) findings.Add("The router's WAN address is private: double NAT, or NAT at the ISP. Bridge the ISP modem if you control it.");
            else findings.Add("The router's WAN address is public: no NAT upstream of the router is indicated.");
            return findings;
        }
        if (hops.All(h => h.Address is null))
        {
            findings.Add("No hop answered, so NAT cannot be judged. Enter the router's WAN address.");
            return findings;
        }
        var leading = hops.Select(h => h.Address).Where(a => a is not null)
            .TakeWhile(a => !RouteHistoryService.IsPublic(a!)).Select(a => a!).ToList();
        if (leading.Any(IsCarrierGrade)) findings.Add("Possible CGNAT: a 100.64.0.0/10 hop appears before the public internet.");
        if (leading.Count(a => !IsCarrierGrade(a)) >= 2)
            findings.Add("Possible double NAT: two or more private hops. ISP internal routers can also look like this.");
        if (findings.Count == 0) findings.Add("No NAT problem visible in the trace. Enter the router's WAN address for a firm answer.");
        return findings;
    }

    public static bool IsCarrierGrade(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork && b[0] == 100 && b[1] is >= 64 and <= 127;
    }
}
