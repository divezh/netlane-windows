using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Netlane {
    // Another VPN that is up while Netlane connects: L2TP/PPTP/SSTP (PPP), WireGuard, AmneziaWG,
    // Tailscale, sing-box/Throne (Wintun), OpenVPN (TAP).
    public sealed class ForeignTunnel {
        public string Name { get; set; }
        public int Index { get; set; }
        public List<string> Routes { get; set; }
        public List<string> DnsServers { get; set; }
        public ForeignTunnel() { Routes = new List<string>(); DnsServers = new List<string>(); }
    }

    // What the session must leave to the other VPNs: their networks stay out of the Netlane tunnel,
    // their DNS servers stay reachable, and Kill Switch is not applied (it would cut them off).
    public sealed class Coexistence {
        public const int MaxExcluded = 64;
        public List<ForeignTunnel> Tunnels { get; set; }
        public List<string> Excluded { get; set; }
        public List<string> DnsServers { get; set; }
        public Coexistence() { Tunnels = new List<ForeignTunnel>(); Excluded = new List<string>(); DnsServers = new List<string>(); }
        public bool Active { get { return Tunnels.Count > 0; } }
        public string Names { get { return String.Join(", ", Tunnels.Select(t => t.Name)); } }

        public static Coexistence From(IEnumerable<ForeignTunnel> tunnels) {
            Coexistence result = new Coexistence();
            result.Tunnels = tunnels.ToList();
            result.Excluded = ExcludedRoutes(result.Tunnels.SelectMany(t => t.Routes));
            result.DnsServers = result.Tunnels.SelectMany(t => t.DnsServers).Distinct().ToList();
            return result;
        }

        // Networks the panel keeps out of every tunnel ("Сети мимо Netlane"): IPv4 of /8 and longer,
        // in network form. Shorter ones would take most of the internet out of the VPN.
        public const int MaxBypassNetworks = 64;
        public static List<string> NormalizeBypass(IEnumerable<string> networks) {
            List<string> result = new List<string>();
            if (networks == null) return result;
            foreach (string text in networks) {
                Cidr network;
                if (!Cidr.TryParse(text == null ? null : text.Trim(), out network) || network.Prefix < 8) throw new FormatException("Сеть мимо Netlane: IPv4-адрес или подсеть от /8 — " + text);
                string value = network.ToString();
                if (!result.Contains(value)) result.Add(value);
            }
            if (result.Count > MaxBypassNetworks) throw new FormatException("Не больше 64 сетей мимо Netlane.");
            return result;
        }

        // Ranges the Netlane tunnel never takes, whatever the other VPNs route.
        internal static readonly string[] BaseExcluded = { "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/3" };

        // Networks another VPN routes through itself, minus what Netlane leaves alone anyway.
        // Routes shorter than /8 are a full tunnel (0/0 or the 0/1 + 128/1 pair): excluding them
        // would leave Netlane nothing, so that traffic stays with the rules as before.
        internal static List<string> ExcludedRoutes(IEnumerable<string> routes) {
            List<Cidr> chosen = new List<Cidr>();
            List<Cidr> baseRanges = BaseExcluded.Select(Cidr.Parse).ToList();
            foreach (string text in routes) {
                Cidr route;
                if (!Cidr.TryParse(text, out route) || route.Prefix < 8) continue;
                if (route.First == 0xFFFFFFFF || (route.First >> 24) == 127) continue;
                if (baseRanges.Any(b => b.Contains(route))) continue;
                chosen.Add(route);
            }
            List<Cidr> result = new List<Cidr>();
            foreach (Cidr route in chosen.OrderBy(r => r.Prefix).ThenBy(r => r.First)) {
                if (result.Any(r => r.Contains(route))) continue;
                result.Add(route);
            }
            return result.Take(MaxExcluded).OrderBy(r => r.First).Select(r => r.ToString()).ToList();
        }

        // PPP is L2TP/PPTP/SSTP, 131 a tunnel, 53 a virtual adapter (Wintun, WireGuard NT); TAP
        // presents itself as Ethernet. Our own adapter is "Netlane"; it may survive a crashed session.
        internal static bool IsForeignTunnel(int type, string name, string description) {
            if (String.Equals(name, "Netlane", StringComparison.OrdinalIgnoreCase)) return false;
            if (type == (int)NetworkInterfaceType.Ppp || type == (int)NetworkInterfaceType.Tunnel || type == 53) return true;
            return description != null && Regex.IsMatch(description, @"\b(TAP-Windows|OpenVPN|WireGuard|Wintun|AmneziaWG)\b", RegexOptions.IgnoreCase);
        }

        public static Coexistence Detect() {
            Dictionary<int, ForeignTunnel> byIndex = new Dictionary<int, ForeignTunnel>();
            try {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces()) {
                    if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (!IsForeignTunnel((int)adapter.NetworkInterfaceType, adapter.Name, adapter.Description)) continue;
                    IPInterfaceProperties properties = adapter.GetIPProperties();
                    IPv4InterfaceProperties v4;
                    try { v4 = properties.GetIPv4Properties(); } catch (NetworkInformationException) { continue; }
                    if (v4 == null) continue;
                    ForeignTunnel tunnel = new ForeignTunnel { Name = adapter.Name, Index = v4.Index };
                    foreach (IPAddress dns in properties.DnsAddresses) if (dns.AddressFamily == AddressFamily.InterNetwork) tunnel.DnsServers.Add(dns.ToString());
                    byIndex[v4.Index] = tunnel;
                }
                if (byIndex.Count > 0) foreach (RouteRow row in RouteTable()) {
                    ForeignTunnel tunnel;
                    if (byIndex.TryGetValue(row.Index, out tunnel)) tunnel.Routes.Add(row.Destination);
                }
            } catch (Exception error) {
                EngineLog.Write("coexist: cannot inspect other VPNs: " + error.Message);
            }
            return From(byIndex.Values);
        }

        internal struct RouteRow { public string Destination; public int Index; public int Metric; }

        [DllImport("iphlpapi.dll")] static extern int GetIpForwardTable(IntPtr table, ref int size, bool order);

        // MIB_IPFORWARDTABLE: a count, then rows of 14 DWORDs (destination, mask, policy, next hop,
        // interface index, ...). Addresses are in network order.
        internal static List<RouteRow> RouteTable() {
            List<RouteRow> rows = new List<RouteRow>();
            int size = 0;
            GetIpForwardTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return rows;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try {
                if (GetIpForwardTable(buffer, ref size, false) != 0) return rows;
                int count = Marshal.ReadInt32(buffer);
                for (int i = 0; i < count; i++) {
                    IntPtr row = buffer + 4 + i * 56;
                    uint destination = (uint)Marshal.ReadInt32(row), mask = (uint)Marshal.ReadInt32(row + 4);
                    int index = Marshal.ReadInt32(row + 16), metric = Marshal.ReadInt32(row + 36);
                    rows.Add(new RouteRow { Destination = new IPAddress(destination) + "/" + Cidr.PrefixOf(mask), Index = index, Metric = metric });
                }
            } finally { Marshal.FreeHGlobal(buffer); }
            return rows;
        }
    }

    // An IPv4 network: enough arithmetic to compare routes.
    internal struct Cidr {
        public uint First; public int Prefix;
        public uint Mask { get { return Prefix == 0 ? 0 : 0xFFFFFFFFu << (32 - Prefix); } }
        public bool Contains(Cidr other) { return other.Prefix >= Prefix && (other.First & Mask) == First; }
        public override string ToString() { return new IPAddress(BitConverter.GetBytes(First).Reverse().ToArray()) + "/" + Prefix; }
        public static Cidr Parse(string text) { Cidr value; if (!TryParse(text, out value)) throw new FormatException("Неверная подсеть: " + text); return value; }
        public static bool TryParse(string text, out Cidr value) {
            value = default(Cidr);
            if (text == null) return false;
            string[] parts = text.Split('/');
            IPAddress address; int prefix = 32;
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out address) || address.AddressFamily != AddressFamily.InterNetwork) return false;
            if (parts.Length == 2 && (!Int32.TryParse(parts[1], out prefix) || prefix < 0 || prefix > 32)) return false;
            byte[] b = address.GetAddressBytes();
            uint first = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
            value = new Cidr { Prefix = prefix };
            value.First = first & value.Mask;
            return true;
        }
        // The mask as the route table stores it (network order in a little-endian DWORD).
        public static int PrefixOf(uint networkOrderMask) {
            uint mask = (uint)IPAddress.NetworkToHostOrder((int)networkOrderMask);
            int prefix = 0;
            while (prefix < 32 && (mask & (0x80000000u >> prefix)) != 0) prefix++;
            return prefix;
        }
    }

    // Domains that belong to another VPN (an office behind L2TP): Windows asks that VPN's DNS for them
    // through a Name Resolution Policy rule kept only for the session. "corp.local" uses the DNS
    // servers of the other VPN adapters; "corp.local=10.0.0.53" names the server.
    public static class LocalDomains {
        public const int Maximum = 32;
        internal const string Comment = "Netlane session";

        public static List<string> Parse(string text) {
            return Normalize((text ?? "").Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0));
        }

        public static List<string> Normalize(IEnumerable<string> entries) {
            List<string> result = new List<string>();
            if (entries == null) return result;
            foreach (string entry in entries) {
                if (result.Count >= Maximum) throw new FormatException("Не больше 32 доменов других сетей.");
                string value = NormalizeEntry(entry);
                if (result.Any(r => Domain(r) == Domain(value))) throw new FormatException("Домен указан повторно: " + Domain(value));
                result.Add(value);
            }
            return result;
        }

        static FormatException Invalid() { return new FormatException("Домен другой сети: corp.local или corp.local=10.0.0.53 (несколько DNS через запятую)."); }

        internal static string NormalizeEntry(string input) {
            if (input == null || input.Length > 300 || input.Any(Char.IsWhiteSpace)) throw Invalid();
            string[] parts = input.ToLowerInvariant().Split('=');
            if (parts.Length > 2) throw Invalid();
            string domain = parts[0].StartsWith("*.") ? parts[0].Substring(2) : parts[0].TrimStart('.');
            if (domain.Length == 0 || domain.Length > 253 || !Regex.IsMatch(domain, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z")) throw Invalid();
            if (parts.Length == 1) return domain;
            List<string> servers = new List<string>();
            foreach (string server in parts[1].Split(',')) {
                IPAddress address;
                if (!IPAddress.TryParse(server, out address) || address.AddressFamily != AddressFamily.InterNetwork || !Regex.IsMatch(server, @"\A(?:0|[1-9]\d{0,2})(?:\.(?:0|[1-9]\d{0,2})){3}\z")) throw Invalid();
                if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(address)) throw Invalid();
                if (!servers.Contains(address.ToString())) servers.Add(address.ToString());
            }
            if (servers.Count == 0 || servers.Count > 4) throw Invalid();
            return domain + "=" + String.Join(",", servers);
        }

        internal static string Domain(string entry) { int split = entry.IndexOf('='); return split < 0 ? entry : entry.Substring(0, split); }

        internal static List<string> Servers(string entry, IEnumerable<string> fallback) {
            int split = entry.IndexOf('=');
            return split < 0 ? fallback.ToList() : entry.Substring(split + 1).Split(',').ToList();
        }

        // DNS servers the engine must let through its DNS restriction during the session.
        internal static List<string> AllServers(IEnumerable<string> entries, IEnumerable<string> fallback) {
            List<string> fallbackList = fallback.ToList();
            return entries.SelectMany(e => Servers(e, fallbackList)).Distinct().ToList();
        }

        // PowerShell that replaces the session rules. Every value is validated above, so the
        // quoted literals cannot break out of their strings.
        internal static string Script(IEnumerable<string> entries, IEnumerable<string> fallback, out List<string> skipped) {
            List<string> fallbackList = fallback.ToList();
            skipped = new List<string>();
            StringBuilder script = new StringBuilder();
            script.Append("$ErrorActionPreference='Stop';");
            script.Append("Get-DnsClientNrptRule | Where-Object { $_.Comment -eq '" + Comment + "' } | Remove-DnsClientNrptRule -Force;");
            foreach (string entry in entries) {
                string domain = Domain(entry);
                List<string> servers = Servers(entry, fallbackList);
                if (servers.Count == 0) { skipped.Add(domain); continue; }
                script.Append("Add-DnsClientNrptRule -Namespace '." + domain + "','" + domain + "' -NameServers " + String.Join(",", servers.Select(s => "'" + s + "'")) + " -Comment '" + Comment + "' | Out-Null;");
            }
            script.Append("Clear-DnsClientCache");
            return script.ToString();
        }

        static bool Run(string script) {
            try {
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                ProcessStartInfo start = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (Process shell = Process.Start(start)) {
                    if (shell == null) return false;
                    System.Threading.Tasks.Task<string> errors = shell.StandardError.ReadToEndAsync();
                    shell.StandardOutput.ReadToEnd();
                    if (!shell.WaitForExit(30000)) { try { shell.Kill(); } catch (InvalidOperationException) { } return false; }
                    if (shell.ExitCode != 0) EngineLog.Write("dns: NRPT update failed: " + errors.Result.Trim());
                    return shell.ExitCode == 0;
                }
            } catch (Exception error) {
                EngineLog.Write("dns: powershell failed: " + error.Message);
                return false;
            }
        }

        static bool applied;

        public static void Apply(IEnumerable<string> entries, IEnumerable<string> fallback) {
            List<string> list = (entries ?? Enumerable.Empty<string>()).ToList();
            if (list.Count == 0) return;
            List<string> skipped;
            string script = Script(list, fallback, out skipped);
            foreach (string domain in skipped) EngineLog.Write("dns: no DNS server for " + domain + ": the other VPN has none; write " + domain + "=<IP DNS>");
            applied = true;
            if (Run(script)) EngineLog.Write("dns: " + (list.Count - skipped.Count) + " domain(s) resolved through the other VPN");
        }

        public static void Clear() {
            if (!applied) return;
            applied = false;
            Run("Get-DnsClientNrptRule | Where-Object { $_.Comment -eq '" + Comment + "' } | Remove-DnsClientNrptRule -Force; Clear-DnsClientCache");
        }
    }
}
