using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace Netlane {
    // Clash/mihomo, sing-box, v2rayN, Hiddify and similar clients in fake-IP mode answer every DNS
    // query with an address from 198.18.0.0/15 and map it back to the name inside their own tunnel.
    // The engine dials its endpoint past that tunnel (a host route through the physical gateway),
    // so a fake address leads nowhere: "Failed to ping location", then "Number of connection
    // attempts exceeded". The real address is asked over DNS-over-HTTPS instead, and the session
    // dials it directly; the hostname stays in the profile for the TLS name.
    internal enum PinOutcome { None, Pinned, Failed }

    internal static class FakeDns {
        // By IP first: their names would be answered by the same fake DNS. The named ones still work
        // through the other VPN's own tunnel, which maps its fake IPs back to the names.
        internal static readonly string[] Resolvers = {
            "https://1.1.1.1/dns-query?type=A&name=",
            "https://8.8.8.8/resolve?type=A&name=",
            "https://cloudflare-dns.com/dns-query?type=A&name=",
            "https://dns.google/resolve?type=A&name="
        };

        // 198.18.0.0/15 (RFC 2544): no real host lives there.
        internal static bool IsFake(IPAddress address) {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 198 && (b[1] & 0xFE) == 18;
        }

        // "host:port" or "host" → host and port ("" without one); an IPv6 literal is left whole.
        internal static void Split(string address, out string host, out string port) {
            host = address ?? ""; port = "";
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon) { port = host.Substring(colon + 1); host = host.Substring(0, colon); }
        }

        // When the system resolves the endpoint into fake IPs only, the profile's address becomes the
        // real IP from DNS-over-HTTPS. None: nothing to do (an IP, a real answer, no answer at all).
        internal static PinOutcome Pin(Profile profile, Func<string, List<IPAddress>> system, Func<string, List<IPAddress>> doh) {
            if (profile == null || String.IsNullOrEmpty(profile.Address)) return PinOutcome.None;
            string host, port;
            Split(profile.Address, out host, out port);
            IPAddress literal;
            if (host.Length == 0 || IPAddress.TryParse(host, out literal)) return PinOutcome.None;
            List<IPAddress> answered = system(host) ?? new List<IPAddress>();
            if (answered.Count == 0 || !answered.All(IsFake)) return PinOutcome.None;
            List<IPAddress> real = (doh(host) ?? new List<IPAddress>())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IsFake(a) && !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any)).ToList();
            if (real.Count == 0) {
                EngineLog.Write("dns: " + host + " resolves to " + String.Join(" ", answered) + ", a fake IP of another VPN or proxy; DNS-over-HTTPS gave no address");
                return PinOutcome.Failed;
            }
            profile.Address = real[0] + (port.Length > 0 ? ":" + port : "");
            EngineLog.Write("dns: " + host + " resolves to " + String.Join(" ", answered) + ", a fake IP of another VPN or proxy; dialing " + real[0] + " from DNS-over-HTTPS");
            return PinOutcome.Pinned;
        }

        // The A records of a JSON DNS answer (Cloudflare and Google share the format).
        internal static List<IPAddress> ParseAnswer(string json) {
            List<IPAddress> result = new List<IPAddress>();
            if (String.IsNullOrEmpty(json)) return result;
            Match answer = Regex.Match(json, "\"Answer\"\\s*:\\s*\\[(.*?)\\]", RegexOptions.Singleline);
            if (!answer.Success) return result;
            foreach (Match record in Regex.Matches(answer.Groups[1].Value, "\\{[^{}]*\\}")) {
                if (!Regex.IsMatch(record.Value, "\"type\"\\s*:\\s*1\\s*[,}]")) continue;
                Match data = Regex.Match(record.Value, "\"data\"\\s*:\\s*\"([^\"]+)\"");
                IPAddress address;
                if (data.Success && IPAddress.TryParse(data.Groups[1].Value, out address) && address.AddressFamily == AddressFamily.InterNetwork && !result.Contains(address)) result.Add(address);
            }
            return result;
        }

        internal const int LookupLimit = 5000;

        // All resolvers are asked at once and the first address wins. The whole lookup ends within
        // LookupLimit, whatever they do, or as soon as «cancelled» says so (the user pressed «Отключить»).
        internal static List<IPAddress> OverHttps(string host, Func<bool> cancelled = null) { return First(host, Resolvers, Ask, LookupLimit, cancelled); }

        internal static List<IPAddress> First(string host, string[] resolvers, Func<string, string, List<IPAddress>> ask, int limit, Func<bool> cancelled) {
            object gate = new object();
            List<IPAddress> winner = null;
            int left = resolvers.Length;
            foreach (string item in resolvers) {
                string resolver = item;
                // Threads of their own: a blocked network must not hold the pool the engine's output needs.
                Thread thread = new Thread((ThreadStart)delegate {
                    List<IPAddress> found = null;
                    try { found = ask(resolver, host); }
                    catch (Exception error) { EngineLog.Write("dns: " + resolver.Substring(0, resolver.IndexOf('?')) + " failed: " + error.Message); }
                    lock (gate) { left--; if (winner == null && found != null && found.Count > 0) winner = found; Monitor.PulseAll(gate); }
                }) { IsBackground = true };
                thread.Start();
            }
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            lock (gate) {
                while (winner == null && left > 0 && clock.ElapsedMilliseconds < limit && (cancelled == null || !cancelled())) Monitor.Wait(gate, 100);
                return winner ?? new List<IPAddress>();
            }
        }

        static List<IPAddress> Ask(string resolver, string host) {
            Tls.Enable();
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(resolver + Uri.EscapeDataString(host));
            request.Accept = "application/dns-json"; request.Timeout = LookupLimit; request.ReadWriteTimeout = LookupLimit;
            request.UserAgent = "Netlane/" + Program.Version;
            using (WebResponse response = request.GetResponse())
            using (System.IO.StreamReader reader = new System.IO.StreamReader(response.GetResponseStream())) return ParseAnswer(reader.ReadToEnd());
        }

        // The lookups of one session: when DNS-over-HTTPS gives nothing for one server it is blocked, and
        // the session's other servers do not wait for it again.
        internal static Func<string, List<IPAddress>> ForSession(Func<string, List<IPAddress>> lookup) {
            bool blocked = false;
            return delegate(string host) {
                if (blocked) return new List<IPAddress>();
                List<IPAddress> found = lookup(host);
                blocked = found.Count == 0;
                return found;
            };
        }
    }
}
