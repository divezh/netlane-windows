using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Netlane {
    // The engine binds its outbound socket to the physical adapter, so that the tunnel never
    // captures its own connection. When another VPN (L2TP, WireGuard, another client) owns the
    // default route, that binding has no path to the endpoint and the connection dies with
    // "Failed to ping location" and then "Number of connection attempts exceeded".
    //
    // A /32 route to the endpoint through the physical gateway gives the engine the path it
    // assumes exists. It lives only for the session, so the other VPN keeps the default route
    // and both work together: Netlane only takes the destinations its rules select.
    //
    // The route is added with route.exe rather than CreateIpForwardEntry: the deprecated IP
    // helper call rejected the same arguments with ERROR_BAD_ARGUMENTS (160), and route.exe is
    // both the documented tool and the command a user would type by hand.
    internal static class RouteException {
        const string HostMask = "255.255.255.255";

        static readonly List<string> Installed = new List<string>();
        static readonly object Gate = new object();

        // IPv4 addresses of the endpoint, without duplicates and without loopback.
        internal static List<IPAddress> Resolve(string hostname) {
            List<IPAddress> addresses = new List<IPAddress>();
            if (String.IsNullOrEmpty(hostname)) return addresses;
            try {
                foreach (IPAddress address in Dns.GetHostAddresses(hostname)) {
                    if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)) continue;
                    bool seen = false;
                    foreach (IPAddress known in addresses) if (known.Equals(address)) seen = true;
                    if (!seen) addresses.Add(address);
                }
            } catch (SocketException error) {
                EngineLog.Write("route: cannot resolve " + hostname + ": " + error.Message);
            }
            return addresses;
        }

        // The addresses the engine really dials: the profile's "addresses" entry (host:port), not the
        // hostname, which only names the TLS certificate. An IP needs no lookup; a name is resolved by
        // the system, which another VPN or the provider may answer differently.
        internal static List<IPAddress> EndpointAddresses(Profile profile) {
            if (profile == null || String.IsNullOrEmpty(profile.Address)) return new List<IPAddress>();
            string host = profile.Address;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon) host = host.Substring(0, colon);
            IPAddress literal;
            if (IPAddress.TryParse(host, out literal)) {
                List<IPAddress> single = new List<IPAddress>();
                if (literal.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(literal) && !literal.Equals(IPAddress.Any)) single.Add(literal);
                return single;
            }
            return Resolve(host);
        }

        // Links that look like the real internet: Ethernet or Wi-Fi, up, with an IPv4 default gateway.
        // Overlay networks such as Radmin VPN or Hamachi also present themselves as Ethernet with a
        // gateway, so this list alone does not say which one carries the internet.
        internal static Dictionary<int, NetworkInterface> Candidates() {
            Dictionary<int, NetworkInterface> found = new Dictionary<int, NetworkInterface>();
            foreach (NetworkInterface candidate in NetworkInterface.GetAllNetworkInterfaces()) {
                if (candidate.OperationalStatus != OperationalStatus.Up) continue;
                NetworkInterfaceType type = candidate.NetworkInterfaceType;
                if (type != NetworkInterfaceType.Ethernet && type != NetworkInterfaceType.Wireless80211 && type != NetworkInterfaceType.GigabitEthernet) continue;
                if (IPv4Gateway(candidate) == null) continue;
                IPv4InterfaceProperties properties;
                try { properties = candidate.GetIPProperties().GetIPv4Properties(); } catch (NetworkInformationException) { continue; }
                if (properties == null) continue;
                found[properties.Index] = candidate;
            }
            return found;
        }

        // The physical adapter that carries the real internet: of the candidates, the one whose default
        // route Windows itself prefers (the lowest metric). Radmin VPN's default route has a high metric,
        // so it never wins over the real network card, whatever its interface index.
        internal static NetworkInterface PhysicalAdapter() {
            Dictionary<int, NetworkInterface> candidates = Candidates();
            if (candidates.Count == 0) return null;
            Dictionary<int, int> metrics = new Dictionary<int, int>();
            try {
                foreach (Coexistence.RouteRow row in Coexistence.RouteTable())
                    if (row.Destination == "0.0.0.0/0" && candidates.ContainsKey(row.Index) && (!metrics.ContainsKey(row.Index) || row.Metric < metrics[row.Index])) metrics[row.Index] = row.Metric;
            } catch (Exception error) {
                EngineLog.Write("route: cannot read the route table: " + error.Message);
            }
            return candidates[ChooseIndex(candidates.Keys, metrics)];
        }

        // Lowest default-route metric first; an adapter without one comes last; then the lower index.
        internal static int ChooseIndex(IEnumerable<int> indexes, IDictionary<int, int> metrics) {
            return indexes.OrderBy(i => metrics.ContainsKey(i) ? (long)metrics[i] : Int64.MaxValue).ThenBy(i => i).First();
        }

        // A host route is needed only when Windows would send the endpoint into another VPN (a PPP or
        // tunnel adapter). When the best route already leaves through an Ethernet or Wi-Fi link, the
        // system knows the way: pinning it through «our» pick could only be worse.
        internal static bool NeedsRoute(uint bestIndex, ICollection<int> candidates) {
            return !candidates.Contains((int)bestIndex);
        }

        // A global IPv6 address Windows would use for the internet: 2000::/3 except Teredo (2001::/32).
        internal static bool IsGlobalIPv6(IPAddress address) {
            if (address == null || address.AddressFamily != AddressFamily.InterNetworkV6) return false;
            byte[] b = address.GetAddressBytes();
            if ((b[0] & 0xE0) != 0x20) return false;
            return !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
        }

        // An adapter reaches the IPv6 internet by itself when it has an IPv6 gateway and a global address.
        internal static bool DirectIPv6(IEnumerable<IPAddress> gateways, IEnumerable<IPAddress> addresses) {
            return gateways.Any(g => g != null && g.AddressFamily == AddressFamily.InterNetworkV6 && !g.Equals(IPAddress.IPv6Any))
                && addresses.Any(IsGlobalIPv6);
        }

        // Whether the computer has IPv6 of its own, outside Netlane's adapter. Any adapter counts, other
        // VPNs included: a false «no» would let IPv6 of the rule set's sites leave past the tunnel.
        // When the adapters cannot be read, the answer is «yes» and the tunnel keeps IPv6 as before.
        internal static bool HasDirectIPv6() {
            try {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces()) {
                    if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (String.Equals(adapter.Name, "Netlane", StringComparison.OrdinalIgnoreCase)) continue;
                    IPInterfaceProperties properties = adapter.GetIPProperties();
                    if (DirectIPv6(properties.GatewayAddresses.Select(g => g.Address), properties.UnicastAddresses.Select(u => u.Address))) return true;
                }
                return false;
            } catch (Exception error) {
                EngineLog.Write("ipv6: cannot read the adapters: " + error.Message);
                return true;
            }
        }

        internal static IPAddress IPv4Gateway(NetworkInterface adapter) {
            foreach (GatewayIPAddressInformation gateway in adapter.GetIPProperties().GatewayAddresses) {
                IPAddress address = gateway.Address;
                if (address != null && address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any)) return address;
            }
            return null;
        }

        // Little-endian DWORD whose bytes are the address, which is what the IP helper API expects.
        internal static uint ToUInt(IPAddress address) {
            return BitConverter.ToUInt32(address.GetAddressBytes(), 0);
        }

        internal static string AddArguments(IPAddress endpoint, IPAddress gateway, int interfaceIndex) {
            return "add " + endpoint + " mask " + HostMask + " " + gateway + " metric 1 if " + interfaceIndex;
        }

        internal static string DeleteArguments(IPAddress endpoint) {
            return "delete " + endpoint;
        }

        static bool Run(string arguments) {
            try {
                ProcessStartInfo start = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "route.exe"), arguments) {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process route = Process.Start(start)) {
                    if (route == null) return false;
                    route.StandardOutput.ReadToEnd();
                    route.StandardError.ReadToEnd();
                    if (!route.WaitForExit(10000)) { try { route.Kill(); } catch (InvalidOperationException) { } return false; }
                    return route.ExitCode == 0;
                }
            } catch (Exception error) {
                EngineLog.Write("route: route.exe failed: " + error.Message);
                return false;
            }
        }

        // Returns the addresses that received a route. An empty list means nothing was needed
        // or nothing could be done, and the session simply runs the way it did before.
        // The main endpoint and the route servers' endpoints (panel server routes) alike.
        internal static List<string> Add(params Profile[] profiles) {
            lock (Gate) return AddLocked(profiles);
        }

        // Wi-Fi changed or the other VPN came up or went down: the gateway or the need for the
        // route may have changed, so it is rebuilt.
        // Routes that are still right stay untouched: deleting one, even for a moment, would send
        // the engine's packets into the other VPN.
        internal static void Refresh(params Profile[] profiles) {
            lock (Gate) {
                NetworkInterface adapter = PhysicalAdapter();
                IPAddress gateway = adapter == null ? null : IPv4Gateway(adapter);
                string current = adapter == null || gateway == null ? null : gateway + "|" + adapter.GetIPProperties().GetIPv4Properties().Index;
                if (Installed.Count > 0 && current == installedVia) return;
                ClearLocked();
                AddLocked(profiles);
            }
        }

        static string installedVia;

        static List<string> AddLocked(Profile[] profiles) {
            List<string> routed = new List<string>();
            if (profiles == null || profiles.All(p => p == null)) return routed;
            NetworkInterface adapter = PhysicalAdapter();
            if (adapter == null) {
                EngineLog.Write("route: no physical adapter with an IPv4 gateway; leaving routes alone");
                return routed;
            }
            IPAddress gateway = IPv4Gateway(adapter);
            IPv4InterfaceProperties properties = adapter.GetIPProperties().GetIPv4Properties();
            if (gateway == null || properties == null) return routed;
            int index = properties.Index;
            installedVia = gateway + "|" + index;
            ICollection<int> candidates = Candidates().Keys;
            foreach (IPAddress endpoint in profiles.Where(p => p != null).SelectMany(EndpointAddresses).Distinct()) {
                if (Installed.Contains(endpoint.ToString())) continue;
                uint best;
                if (Native.GetBestInterface(ToUInt(endpoint), out best) == 0 && !NeedsRoute(best, candidates)) continue;
                string arguments = AddArguments(endpoint, gateway, index);
                if (Run(arguments)) {
                    Installed.Add(endpoint.ToString());
                    routed.Add(endpoint.ToString());
                    EngineLog.Write("route: " + endpoint + " via " + gateway + " on " + adapter.Name + " (another VPN owns the default route)");
                } else {
                    EngineLog.Write("route: could not route " + endpoint + " with: route " + arguments);
                }
            }
            return routed;
        }

        internal static void Clear() {
            lock (Gate) ClearLocked();
        }

        static void ClearLocked() {
            foreach (string address in Installed.ToArray()) {
                IPAddress parsed;
                if (!IPAddress.TryParse(address, out parsed)) continue;
                if (!Run(DeleteArguments(parsed))) EngineLog.Write("route: could not remove route to " + address);
            }
            Installed.Clear();
        }
    }
}
