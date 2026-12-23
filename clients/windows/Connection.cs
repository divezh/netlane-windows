using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Netlane {
    public sealed class StartRequest { public Profile Profile { get; set; } public int SocksPort { get; set; } }
    // What the main window needs from the engine connection; tests use a fake.
    public interface IConnection : IDisposable {
        bool Active { get; }
        event Action<string> Changed;
        Task StartAsync(Profile profile, bool elevate, int socksPort);
        Task<bool> StopAsync();
    }
    public sealed class Connection : IConnection {
        NamedPipeServerStream pipe;
        StreamWriter writer;
        Process worker;
        public event Action<string> Changed;
        public bool Active { get { try { return worker != null && !worker.HasExited; } catch { return false; } } }
        void Notify(string value) { Action<string> handler = Changed; if (handler != null) { try { handler(value); } catch (Exception error) { EngineLog.Write("event handler failed: " + error); } } }
        public async Task StartAsync(Profile profile, bool elevate, int socksPort) {
            if (Active) throw new InvalidOperationException("VPN уже запущен.");
            profile.Validate();
            EngineSpec.CheckAvailability();
            Dispose();
            string name = "Netlane-" + Guid.NewGuid().ToString("N");
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security);
            Task accepting = pipe.WaitForConnectionAsync();
            try {
                ProcessStartInfo start = new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--worker " + name + " " + Process.GetCurrentProcess().Id) { UseShellExecute = elevate, CreateNoWindow = !elevate, WindowStyle = ProcessWindowStyle.Hidden };
                if (elevate) start.Verb = "runas";
                worker = Process.Start(start);
                if (worker == null) throw new IOException("Не удалось запустить VPN.");
                if (await Task.WhenAny(accepting, Task.Delay(20000)) != accepting) throw new IOException("Не получен ответ от VPN-процесса.");
                await accepting;
                uint peer;
                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out peer) || peer != worker.Id) throw new IOException("Не удалось проверить VPN-процесс.");
                writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                await writer.WriteLineAsync(new JavaScriptSerializer().Serialize(new StartRequest { Profile = profile, SocksPort = socksPort }));
                ReadEvents();
            } catch { if (pipe != null) pipe.Dispose(); pipe = null; throw; }
        }
        async void ReadEvents() {
            NamedPipeServerStream current = pipe;
            try {
                using (StreamReader reader = new StreamReader(current, Encoding.UTF8, false, 4096, true)) {
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null) if (line.Length < 200 && line != "STOPPED" && current == pipe) Notify(line);
                }
            } catch (IOException) {} catch (ObjectDisposedException) {}
            if (current == pipe) {
                Process ending = worker;
                bool stopped = ending == null || await Task.Run(delegate { try { return ending.WaitForExit(5000); } catch { return true; } });
                if (current == pipe) Notify(stopped ? "STOPPED" : "STOP_FAILED");
            }
        }
        public async Task<bool> StopAsync() {
            if (!Active) return true;
            try { if (writer != null) await writer.WriteLineAsync("STOP"); } catch (IOException) {} catch (ObjectDisposedException) {}
            Process current = worker;
            return await Task.Run(delegate { try { return current.WaitForExit(18000); } catch { return true; } });
        }
        // Closing the app must never fail: when the engine already exited, the pipe is broken and
        // flushing the writer throws «Канал нарушен», which used to block closing the window.
        public void Dispose() {
            StreamWriter w = writer; writer = null;
            NamedPipeServerStream p = pipe; pipe = null;
            Process e = worker; worker = null;
            Quietly(w); Quietly(p); Quietly(e);
        }
        static void Quietly(IDisposable item) {
            if (item == null) return;
            try { item.Dispose(); } catch (IOException) {} catch (ObjectDisposedException) {} catch (InvalidOperationException) {}
        }
    }
    internal static class EngineLog {
        internal static readonly string Path = System.IO.Path.Combine(ProfileStore.DataDirectory, "engine.log");
        static readonly object Gate = new object();
        internal static void Start(string header) {
            lock (Gate) {
                try {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                    Rotate(Path, RotateAt);
                    File.AppendAllText(Path, "=== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + header + "\n");
                } catch (IOException) {} catch (UnauthorizedAccessException) {}
            }
        }
        internal const int RotateAt = 262144;
        // A full log becomes engine.log.1 (one is kept) instead of vanishing: the previous sessions are what
        // explains the failure being looked at. When it cannot be moved now, the next session tries again.
        internal static void Rotate(string path, long limit) {
            try {
                if (!File.Exists(path) || new FileInfo(path).Length <= limit) return;
                string previous = path + ".1";
                if (File.Exists(previous)) File.Delete(previous);
                File.Move(path, previous);
            } catch (IOException) {} catch (UnauthorizedAccessException) {}
        }
        // The last characters of the log, whole lines only, continued into engine.log.1 when the current file is short.
        internal static string Tail(string path, int limit) {
            string text = ReadShared(path);
            if (text.Length < limit && File.Exists(path + ".1")) text = ReadShared(path + ".1") + text;
            if (text.Length <= limit) return text;
            text = text.Substring(text.Length - limit);
            int line = text.IndexOf('\n');
            return line < 0 ? text : text.Substring(line + 1);
        }
        static string ReadShared(string path) {
            if (!File.Exists(path)) return "";
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(stream)) return reader.ReadToEnd();
        }
        // The app and the elevated worker append to the same file: a write that meets the other one's
        // open handle is retried briefly instead of being lost (the reason of a failure went missing so).
        internal static void Write(string line) {
            string text = DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + "\n";
            lock (Gate) {
                for (int attempt = 1; attempt <= 5; attempt++) {
                    try { File.AppendAllText(Path, text); return; }
                    catch (IOException) { System.Threading.Thread.Sleep(15); }
                    catch (UnauthorizedAccessException) { return; }
                }
            }
        }
        // Diagnostics only: an empty file «engine-debug» next to engine.log turns the engines' log to debug
        // for the next sessions. Debug lines may carry request headers: Basic credentials are cut out.
        internal static bool Debug { get { try { return File.Exists(System.IO.Path.Combine(ProfileStore.DataDirectory, "engine-debug")); } catch (Exception) { return false; } } }
        internal static string Level(string config, bool debug) {
            const string info = "loglevel = \"info\"";
            return debug && config.StartsWith(info, StringComparison.Ordinal) ? "loglevel = \"debug\"" + config.Substring(info.Length) : config;
        }
        static readonly Regex Credentials = new Regex(@"(?i)(authorization:\s*basic\s+)[A-Za-z0-9+/=_-]+", RegexOptions.Compiled);
        internal static string Scrub(string line) { return line == null ? null : Credentials.Replace(line, "$1***"); }
        internal static string Mask(string config) {
            string[] lines = config.Split('\n');
            for (int i = 0; i < lines.Length; i++) { int equals = lines[i].IndexOf('='); if (equals > 0 && lines[i].Substring(0, equals).Trim() == "password") lines[i] = "password = \"***\""; }
            return String.Join("\n", lines);
        }
    }
    internal static class Native {
        [DllImport("user32.dll")] internal static extern IntPtr GetThreadDpiAwarenessContext();
        [DllImport("user32.dll")] internal static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] internal static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern uint GetDpiForSystem();
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("iphlpapi.dll")] internal static extern int GetBestInterface(uint destination, out uint bestIndex);
        [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr handle);
        [DllImport("kernel32.dll")] internal static extern bool AllocConsole();
        [DllImport("kernel32.dll")] internal static extern bool FreeConsole();
        [DllImport("kernel32.dll")] internal static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("kernel32.dll")] internal static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        internal delegate bool ConsoleHandler(uint controlType);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetConsoleCtrlHandler(ConsoleHandler handler, bool add);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GenerateConsoleCtrlEvent(uint control, uint group);
        internal static bool IsAdmin() { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
    }
    internal static class Worker {
        const string SessionConfigName = "session.toml";
        const int MaxRequest = 512 * 1024;

        internal static ProcessStartInfo CreateEngineStartInfo(string sessionDirectory) { return CreateEngineStartInfo(sessionDirectory, SessionConfigName); }
        internal static ProcessStartInfo CreateEngineStartInfo(string sessionDirectory, string configName) {
            // Windows passes the working directory as Unicode. The engine's narrow argv
            // only needs the ASCII filename, even when the user's temp path contains Unicode.
            if (!Regex.IsMatch(configName, @"\A[a-z0-9-]+\.toml\z")) throw new ArgumentException("config name");
            return new ProcessStartInfo(EngineSpec.Executable, "--config " + configName) {
                WorkingDirectory = sessionDirectory,
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
        }
        static readonly Regex LogLevel = new Regex(@"\A\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}:\d{2}\.\d+ (TRACE|DEBUG|INFO|WARN|ERROR)\s");
        // Engine log lines carry a level. Only ERROR lines can mean a failed connection: INFO and WARN
        // lines also say "Failed to" for routine events, e.g. DNS sent directly in selective mode.
        // Lines without a level (CLI messages) keep the plain checks.
        // The endpoint refused the credentials (HTTP 407): the user is disabled, expired, out of quota, removed or
        // the password changed. Engine 1.3.0 reports it as "Error: 5 Authorization Required" on both transports.
        internal static bool IsAccessDenied(string line) { return IsEngineFailure(line) && line.Contains("Authorization Required"); }
        internal static bool IsEngineFailure(string line) {
            Match level = LogLevel.Match(line);
            if (level.Success && level.Groups[1].Value != "ERROR") return false;
            return line.Contains("Error:") || line.Contains("Failed to") || line.Contains("Cannot create route");
        }
        // The engine reports "Waiting recovery: to next=<ms> error=..." and reconnects on its own.
        internal static int RecoverySeconds(string line) {
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(line, @"to next=(\d+)ms");
            int milliseconds;
            if (match.Success && Int32.TryParse(match.Groups[1].Value, out milliseconds) && milliseconds > 0) return Math.Max(1, milliseconds / 1000);
            return 5;
        }
        // Kept in a static field: the console calls it from its own thread for the life of the worker.
        static readonly Native.ConsoleHandler IgnoreStop = delegate(uint controlType) { return true; };
        internal static void PrepareStopSignal() {
            if (!Native.SetConsoleCtrlHandler(IgnoreStop, true)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        internal static void ReleaseStopSignal() { Native.SetConsoleCtrlHandler(IgnoreStop, false); }
        static bool Exited(Process process) { try { return process.HasExited; } catch (InvalidOperationException) { return true; } }
        internal static int Run(string name, int parentId) {
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\ANetlane-[0-9a-f]{32}\z")) return 2;
            Native.FreeConsole();
            if (!Native.AllocConsole()) return 2;
            Native.ShowWindow(Native.GetConsoleWindow(), 0);
            string directory = null;
            Process engine = null;
            List<Process> viaEngines = new List<Process>();
            List<RouteWatch> routeWatches = new List<RouteWatch>();
            List<string> viaConfigs = new List<string>();
            bool started = false;
            bool signaled = false;
            // The verified engine files stay open without write or delete sharing until the engine
            // exits: they cannot be swapped between the hash check and the start (EngineSpec.Hold).
            IDisposable engineFiles = null;
            NetworkAddressChangedEventHandler addressChanged = null;
            System.Threading.Timer routeRefresh = null;
            object outputLock = new object();
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                StreamWriter output = null;
                Action<string> send = delegate(string value) { lock (outputLock) { try { if (output != null) output.WriteLine(value); } catch (IOException) {} catch (ObjectDisposedException) {} } };
                try {
                    pipe.Connect(15000);
                    uint peer;
                    if (!Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out peer) || peer != parentId) return 2;
                    using (Process parent = Process.GetProcessById(parentId)) {
                        if (parent.Handle == IntPtr.Zero) return 2;
                        output = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                        StreamReader input = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
                        Task<string> requestLine = input.ReadLineAsync();
                        // Server routes may carry up to 10 × 256 sites, hence the room above a single profile.
                        if (!requestLine.Wait(10000) || requestLine.Result == null || requestLine.Result.Length > MaxRequest) return 2;
                        StartRequest request = new JavaScriptSerializer { MaxJsonLength = MaxRequest }.Deserialize<StartRequest>(requestLine.Result);
                        if (request == null || request.Profile == null) return 2;
                        request.Profile.Validate();
                        EngineLog.Start("connect app=" + Program.Version + " windows=" + Environment.OSVersion.Version + " protocol=" + request.Profile.Protocol + " socks=" + request.SocksPort + " admin=" + Native.IsAdmin() + " engine=" + EngineSpec.Version);
                        if (request.SocksPort == 0 && !Native.IsAdmin()) { EngineLog.Write("worker: not elevated, refusing TUN"); send("ADMIN_REQUIRED"); return 2; }
                        EngineLog.Write("worker: verifying pinned engine hashes");
                        engineFiles = EngineSpec.Hold();
                        EngineLog.Write("worker: engine hashes ok, files held");
                        DirectorySecurity acl = new DirectorySecurity();
                        acl.SetAccessRuleProtection(true, false);
                        acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                        directory = Path.Combine(Path.GetTempPath(), "Netlane-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(directory, acl);
                        string config = Path.Combine(directory, SessionConfigName);
                        // Other VPNs that are up now keep their networks, DNS and connectivity (Kill Switch off).
                        Coexistence coexist = request.SocksPort == 0 ? Coexistence.Detect() : new Coexistence();
                        if (coexist.Active) {
                            EngineLog.Write("coexist: other VPN " + coexist.Names + "; excluded " + (coexist.Excluded.Count == 0 ? "nothing" : String.Join(" ", coexist.Excluded)) + "; their DNS " + (coexist.DnsServers.Count == 0 ? "none" : String.Join(" ", coexist.DnsServers)));
                            if (request.Profile.KillSwitch) EngineLog.Write("coexist: Kill Switch is off for this session, it would block " + coexist.Names);
                            send("OTHER_VPN:" + (coexist.Names.Length > 120 ? coexist.Names.Substring(0, 120) : coexist.Names) + (request.Profile.KillSwitch ? ":killswitch" : ""));
                        }
                        if (request.SocksPort == 0 && request.Profile.KillSwitch && request.Profile.Selective && !coexist.Active)
                            EngineLog.Write("killswitch: off for the selective session; it would block the direct traffic");
                        // Panel server routes: one more engine per route server, a SOCKS5 proxy on the loopback
                        // that the main engine hands those sites and programs to. Their endpoints stay out of
                        // the main tunnel, or their tunnels would run inside it.
                        bool debug = EngineLog.Debug;
                        if (debug) EngineLog.Write("worker: engine-debug is present, the engines log at debug level");
                        SessionRoutes routes = request.Profile.Routes ?? new SessionRoutes();
                        // Another VPN in fake-IP mode answers the endpoint's name with 198.18.x.x: dial the real IP.
                        // The lookup may take seconds, so «Отключить» is listened to from here on.
                        Task<string> command = input.ReadLineAsync();
                        Func<bool> cancelled = delegate { try { return command.IsCompleted || parent.HasExited; } catch (Exception) { return true; } };
                        Func<string, List<IPAddress>> doh = FakeDns.ForSession(host => FakeDns.OverHttps(host, cancelled));
                        PinOutcome pinned = FakeDns.Pin(request.Profile, RouteException.Resolve, doh);
                        foreach (ViaRoute fakeVia in routes.Via) if (!cancelled()) FakeDns.Pin(fakeVia.Server, RouteException.Resolve, doh);
                        if (cancelled()) { EngineLog.Write("worker: stopped before the engine started"); send("STOPPED"); return 0; }
                        if (pinned == PinOutcome.Failed) send("FAKE_DNS");
                        List<string> viaEndpoints = new List<string>();
                        for (int i = 0; i < routes.Via.Count; i++) {
                            ViaRoute via = routes.Via[i];
                            via.Prepare(ViaRoute.FreeLoopbackPort());
                            List<IPAddress> addresses = RouteException.EndpointAddresses(via.Server);
                            viaEndpoints.AddRange(addresses.Select(a => a.ToString()));
                            string viaName = "via-" + i + ".toml";
                            string viaText = EngineLog.Level(via.EngineConfig(), debug);
                            File.WriteAllText(Path.Combine(directory, viaName), viaText, new UTF8Encoding(false));
                            viaConfigs.Add(Path.Combine(directory, viaName));
                            EngineLog.Write("route " + i + " «" + via.Name + "»: " + via.Destinations.Count + " sites, " + via.Applications.Count + " programs, endpoint " + (addresses.Count == 0 ? "unresolved" : String.Join(" ", addresses)) + "\n" + EngineLog.Mask(viaText));
                        }
                        bool directIPv6 = request.SocksPort != 0 || RouteException.HasDirectIPv6();
                        bool ipv6Outside = request.SocksPort == 0 && !request.Profile.TunnelsIPv6(directIPv6);
                        if (ipv6Outside) EngineLog.Write("ipv6: the computer has no IPv6 of its own; the selective session leaves IPv6 out of the tunnel");
                        bool ipv6Announced = false;
                        string configText = EngineLog.Level(request.Profile.EngineConfig(request.SocksPort, coexist, viaEndpoints.Distinct(), directIPv6), debug);
                        File.WriteAllText(config, configText, new UTF8Encoding(false));
                        EngineLog.Write("session.toml (password masked):\n" + EngineLog.Mask(configText));
                        // The session must be able to reach its endpoint even when another VPN owns
                        // the default route; the exception is removed when the engine exits.
                        if (request.SocksPort == 0) {
                            Profile[] routed = new[] { request.Profile }.Concat(routes.Via.Select(v => v.Server)).ToArray();
                            RouteException.Add(routed);
                            LocalDomains.Apply(request.Profile.LocalDomains, coexist.DnsServers);
                            // Address changes come in bursts (our own adapter, Wi-Fi reconnects): act once they settle.
                            // A network with IPv6 after a session that left IPv6 out (Wi-Fi changed): the rule set's
                            // sites would reach it past the tunnel, so the client reconnects once with IPv6 in it.
                            routeRefresh = new System.Threading.Timer(delegate {
                                try { RouteException.Refresh(routed); } catch (Exception error) { EngineLog.Write("route: refresh failed: " + error.Message); }
                                if (ipv6Outside && !ipv6Announced && RouteException.HasDirectIPv6()) {
                                    ipv6Announced = true;
                                    EngineLog.Write("ipv6: the network now has IPv6; reconnecting with IPv6 in the tunnel");
                                    send("IPV6_APPEARED");
                                }
                            });
                            System.Threading.Timer refresh = routeRefresh;
                            addressChanged = delegate { try { refresh.Change(2000, System.Threading.Timeout.Infinite); } catch (ObjectDisposedException) { } };
                            NetworkChange.NetworkAddressChanged += addressChanged;
                        }
                        // The worker must outlive the stop signal it sends to the engines. A handler routine, unlike
                        // SetConsoleCtrlHandler(NULL, TRUE), is not inherited: the engines started below still stop
                        // on Ctrl+C. (0.9.7–0.9.8 set the inherited "ignore" flag here, and no engine stopped.)
                        PrepareStopSignal();
                        for (int i = 0; i < routes.Via.Count; i++) {
                            int index = i;
                            Process second = new Process { StartInfo = CreateEngineStartInfo(directory, Path.GetFileName(viaConfigs[i])) };
                            // The main session keeps running: only this route's sites wait for their server.
                            RouteWatch health = new RouteWatch(index, send);
                            routeWatches.Add(health);
                            DataReceivedEventHandler watch = delegate(object sender, DataReceivedEventArgs args) {
                                if (args.Data == null) return;
                                EngineLog.Write("route " + index + ": " + EngineLog.Scrub(args.Data));
                                health.Line(args.Data);
                            };
                            second.OutputDataReceived += watch; second.ErrorDataReceived += watch;
                            second.Start(); viaEngines.Add(second);
                            second.BeginOutputReadLine(); second.BeginErrorReadLine();
                        }
                        engine = new Process { StartInfo = CreateEngineStartInfo(directory) };
                        DataReceivedEventHandler observe = delegate(object sender, DataReceivedEventArgs args) {
                            string line = args.Data;
                            if (line == null) return;
                            EngineLog.Write("engine: " + EngineLog.Scrub(line));
                            if (line.Contains("Successfully connected to endpoint")) send("CONNECTED");
                            else if (line.Contains("Waiting recovery:")) send("RECONNECTING:" + RecoverySeconds(line));
                            else if (line.Contains("Kill switch active; awaiting explicit stop")) send("KILL_SWITCH_ACTIVE");
                            else if (IsAccessDenied(line)) send("ACCESS_DENIED");
                            else if (IsEngineFailure(line)) send("CONNECTION_ERROR");
                        };
                        engine.OutputDataReceived += observe; engine.ErrorDataReceived += observe;
                        engine.Start(); started = true;
                        Native.SetConsoleCtrlHandler(IntPtr.Zero, true);
                        engine.BeginOutputReadLine(); engine.BeginErrorReadLine();
                        send("STARTED");
                        bool stopping = false, warned = false;
                        DateTime stopAt = DateTime.MaxValue;
                        while (!engine.WaitForExit(100)) {
                            bool parentGone;
                            try { parentGone = parent.HasExited; } catch { parentGone = true; }
                            if (!stopping && (parentGone || command.IsCompleted)) {
                                stopping = true; stopAt = DateTime.UtcNow;
                                send("STOPPING");
                                signaled = true;
                                if (!Native.GenerateConsoleCtrlEvent(0, 0)) send("STOP_FAILED");
                            }
                            if (stopping && !warned && (DateTime.UtcNow - stopAt).TotalSeconds > 12) { warned = true; send("STOP_FAILED"); }
                        }
                        engine.WaitForExit();
                        EngineLog.Write("engine exit code " + engine.ExitCode);
                        send(stopping || engine.ExitCode == 0 ? "STOPPED" : "CONNECTION_ERROR");
                    }
                    return 0;
                } catch (Exception error) { EngineLog.Write("worker error: " + error); send("WORKER_ERROR"); return 1; }
                finally {
                    if (addressChanged != null) NetworkChange.NetworkAddressChanged -= addressChanged;
                    // Wait for a refresh in flight, or it could put the route back after the session.
                    if (routeRefresh != null) using (System.Threading.ManualResetEvent stopped = new System.Threading.ManualResetEvent(false)) { if (routeRefresh.Dispose(stopped)) stopped.WaitOne(15000); }
                    RouteException.Clear();
                    LocalDomains.Clear();
                    if (started && !engine.HasExited) {
                        if (!signaled) Native.GenerateConsoleCtrlEvent(0, 0);
                        while (!engine.WaitForExit(1000)) send("STOP_FAILED");
                    }
                    foreach (RouteWatch health in routeWatches) health.Dispose();
                    // Route engines share the console: the stop signal reached them too. One that
                    // outlived the main engine (it exited on its own) is signalled, then ended.
                    bool routesDone = true;
                    if (viaEngines.Any(p => !Exited(p))) {
                        if (!signaled || !started || engine.HasExited) Native.GenerateConsoleCtrlEvent(0, 0);
                        foreach (Process second in viaEngines) {
                            try { if (!second.WaitForExit(8000)) { EngineLog.Write("route engine did not stop, ending it"); second.Kill(); second.WaitForExit(5000); } }
                            catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { routesDone = false; }
                        }
                    }
                    foreach (Process second in viaEngines) { if (!Exited(second)) routesDone = false; second.Dispose(); }
                    if ((!started || engine.HasExited) && routesDone) {
                        if (directory != null) {
                            try {
                                foreach (string viaConfig in viaConfigs) File.Delete(viaConfig);
                                File.Delete(Path.Combine(directory, SessionConfigName)); Directory.Delete(directory);
                            } catch (IOException) {}
                        }
                    }
                    if (engine != null) engine.Dispose();
                    if (engineFiles != null) engineFiles.Dispose();
                    Native.FreeConsole();
                }
            }
        }
    }
}
