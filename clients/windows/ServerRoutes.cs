using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Web.Script.Serialization;

namespace Netlane {
    // A panel route (client_settings.server_routes): these sites, IPs and programs go through the
    // named server of the subscription, whichever server the user connects to.
    public sealed class ServerRoute {
        public const int MaxRoutes = 10;
        public const int MaxDestinations = 256;
        public const int MaxApplications = 100;
        public string Server { get; set; }
        public List<string> Destinations { get; set; }
        public List<string> Applications { get; set; }
        public ServerRoute() { Destinations = new List<string>(); Applications = new List<string>(); }

        public void Validate() {
            if (Server == null || !System.Text.RegularExpressions.Regex.IsMatch(Server, @"\A[A-Za-z0-9_-]{1,64}\z")) throw new FormatException("Неверный сервер маршрута.");
            if (Destinations == null) Destinations = new List<string>();
            if (Applications == null) Applications = new List<string>();
            if (Destinations.Count > MaxDestinations || Applications.Count > MaxApplications) throw new FormatException("Слишком много правил в маршруте через сервер.");
            if (Destinations.Count == 0 && Applications.Count == 0) throw new FormatException("Пустой маршрут через сервер.");
            Destinations = Destinations.Select(Routing.NormalizeDestination).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in Applications) if (!ValidProcessName(name) || !names.Add(name)) throw new FormatException("Неверная программа в маршруте через сервер: " + name);
        }
        // Bare image names only, the way the panel stores them («Telegram.exe»).
        internal static bool ValidProcessName(string name) {
            return name != null && name.Length >= 5 && name.Length <= 255 && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) < 0 && !name.Any(Char.IsControl);
        }
        internal static List<ServerRoute> Normalize(IEnumerable<ServerRoute> routes) {
            List<ServerRoute> result = new List<ServerRoute>();
            if (routes == null) return result;
            HashSet<string> servers = new HashSet<string>();
            foreach (ServerRoute route in routes) {
                if (route == null) throw new FormatException("Пустой маршрут через сервер.");
                // A route may carry only programs of another system (macos_applications): nothing for Windows.
                if ((route.Destinations == null || route.Destinations.Count == 0) && (route.Applications == null || route.Applications.Count == 0)) continue;
                route.Validate();
                if (!servers.Add(route.Server)) throw new FormatException("Два маршрута через один сервер.");
                result.Add(route);
            }
            if (result.Count > MaxRoutes) throw new FormatException("Не больше 10 маршрутов через серверы.");
            return result;
        }
    }

    // A second tunnel of the session: another server of the subscription in SOCKS mode on the
    // loopback, which the main engine hands its destinations and programs to ([[via]], patch 0006).
    public sealed class ViaRoute {
        public string Name { get; set; }
        public Profile Server { get; set; }
        public List<string> Destinations { get; set; }
        public List<string> Applications { get; set; }
        // Filled in by the worker for this session only: the local proxy and its one-time credentials.
        public int Port { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public ViaRoute() { Destinations = new List<string>(); Applications = new List<string>(); }

        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        static string Quote(string value) { return Json.Serialize(value); }

        // The secondary engine: SOCKS5 on 127.0.0.1 with credentials, no TUN, no Kill Switch and no rules,
        // since the main engine already chose what comes here.
        internal string EngineConfig() {
            Server.Validate();
            if (Port < 1024 || Port > 65535 || String.IsNullOrEmpty(Username) || String.IsNullOrEmpty(Password)) throw new FormatException("Локальный прокси маршрута не подготовлен.");
            return "loglevel = \"info\"\nvpn_mode = \"general\"\nkillswitch_enabled = false\nexclusions = []\n"
                + "[endpoint]\nhostname = " + Quote(Server.Hostname) + "\naddresses = [" + Quote(Server.Address) + "]\nhas_ipv6 = false\nusername = " + Quote(Server.Username)
                + "\npassword = " + Quote(Server.Password) + "\nskip_verification = false\nupstream_protocol = " + Quote(Server.Protocol) + "\nanti_dpi = " + (Server.AntiDpi ? "true" : "false") + "\n"
                + "[listener.socks]\naddress = \"127.0.0.1:" + Port + "\"\nusername = " + Quote(Username) + "\npassword = " + Quote(Password) + "\n";
        }

        // The main engine's [[via]] table for this route.
        internal string ViaTable() {
            return "[[via]]\nsocks = \"127.0.0.1:" + Port + "\"\nusername = " + Quote(Username) + "\npassword = " + Quote(Password) + "\n"
                + (Destinations.Count > 0 ? "destinations = [" + String.Join(", ", Destinations.Select(Quote)) + "]\n" : "")
                + (Applications.Count > 0 ? "applications = [" + String.Join(", ", Applications.Select(Quote)) + "]\n" : "");
        }

        internal void Prepare(int port) {
            Port = port;
            Username = "netlane";
            byte[] secret = new byte[18];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(secret);
            Password = Convert.ToBase64String(secret).Replace('+', '-').Replace('/', '_');
        }

        // A free loopback port right now; the engine binds it a moment later.
        internal static int FreeLoopbackPort() {
            TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            try { return ((IPEndPoint)probe.LocalEndpoint).Port; } finally { probe.Stop(); }
        }
    }

    // Everything the session takes from the panel's server routes.
    public sealed class SessionRoutes {
        // Routes to the connected server itself: always through the main tunnel.
        public List<string> VpnDestinations { get; set; }
        public List<string> VpnApplications { get; set; }
        public List<ViaRoute> Via { get; set; }
        public SessionRoutes() { VpnDestinations = new List<string>(); VpnApplications = new List<string>(); Via = new List<ViaRoute>(); }
        [ScriptIgnore] public bool Empty { get { return VpnDestinations.Count == 0 && VpnApplications.Count == 0 && Via.Count == 0; } }

        public void Validate() {
            if (VpnDestinations == null) VpnDestinations = new List<string>();
            if (VpnApplications == null) VpnApplications = new List<string>();
            if (Via == null) Via = new List<ViaRoute>();
            if (Via.Count > ServerRoute.MaxRoutes) throw new FormatException("Не больше 10 маршрутов через серверы.");
            ServerRoute own = new ServerRoute { Server = "main", Destinations = VpnDestinations, Applications = VpnApplications };
            own.ValidateLoose();
            VpnDestinations = own.Destinations; VpnApplications = own.Applications;
            foreach (ViaRoute via in Via) {
                if (via == null || via.Server == null) throw new FormatException("Пустой маршрут через сервер.");
                via.Server.Validate();
                ServerRoute check = new ServerRoute { Server = "via", Destinations = via.Destinations, Applications = via.Applications };
                check.Validate();
                via.Destinations = check.Destinations; via.Applications = check.Applications;
                if (via.Name != null && (via.Name.Length > 64 || via.Name.Any(Char.IsControl))) via.Name = null;
            }
        }

        // What decides whether a running session still matches the settings.
        [ScriptIgnore] public string Key {
            get {
                return String.Join(",", VpnDestinations) + "|" + String.Join(",", VpnApplications) + "|" +
                    String.Join(";", Via.Select(v => v.Server.Hostname + "/" + v.Server.Address + "/" + v.Server.Username + "/" + v.Server.Protocol + ":" + String.Join(",", v.Destinations) + ":" + String.Join(",", v.Applications)));
            }
        }
    }

    static class ServerRouteExtensions {
        // The connected server's own route may be empty on one side; it only has to be well formed.
        internal static void ValidateLoose(this ServerRoute route) {
            if (route.Destinations.Count == 0 && route.Applications.Count == 0) return;
            route.Validate();
        }
    }

    // A route engine's health for the user: errors report at once; a server that dropped away (the
    // engine waits for recovery without an error line, as on a reboot) reports when it is not back
    // within the grace period, so that a short blip does not raise a notice.
    sealed class RouteWatch : IDisposable {
        internal const int GraceMilliseconds = 10000;
        readonly int index;
        readonly Action<string> send;
        readonly int grace;
        readonly object gate = new object();
        System.Threading.Timer pending;
        internal RouteWatch(int index, Action<string> send, int grace = GraceMilliseconds) { this.index = index; this.send = send; this.grace = grace; }

        internal void Line(string line) {
            if (line.Contains("Successfully connected to endpoint")) { Cancel(); send("ROUTE_CONNECTED:" + index); }
            else if (line.Contains("Waiting recovery:")) {
                lock (gate) {
                    if (pending != null) return;
                    pending = new System.Threading.Timer(delegate {
                        lock (gate) { if (pending == null) return; pending.Dispose(); pending = null; }
                        send("ROUTE_ERROR:" + index);
                    }, null, grace, System.Threading.Timeout.Infinite);
                }
            }
            else if (Worker.IsAccessDenied(line) || Worker.IsEngineFailure(line)) send("ROUTE_ERROR:" + index);
        }
        void Cancel() { lock (gate) { if (pending != null) { pending.Dispose(); pending = null; } } }
        public void Dispose() { Cancel(); }
    }
}
