using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Netlane {
    internal static class Updater {
        internal static string Root {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Netlane", "updates"); }
        }

        static string FolderOf(string version) { return Path.Combine(Root, version); }
        static string ZipOf(string version) { return Path.Combine(FolderOf(version), "Netlane-windows-x64.zip"); }
        // The background download and the dialog may want the same archive at once.
        static readonly System.Threading.SemaphoreSlim gate = new System.Threading.SemaphoreSlim(1, 1);

        // Downloads the archive with its signature and checks both; an archive that is already here is only checked.
        internal static async Task DownloadAsync(UpdateManifest update, IProgress<int> progress) {
            await gate.WaitAsync();
            try {
                string zip = ZipOf(update.Version);
                if (await Task.Run(() => Verified(zip) && Sha256Of(zip) == update.Sha256.ToLowerInvariant())) { if (progress != null) progress.Report(100); return; }
                Directory.CreateDirectory(FolderOf(update.Version));
                bool useMirror = false;
                try { await DownloadAsync(update.Url, zip, progress); }
                catch (WebException error) {
                    if (update.Mirror == null) throw;
                    EngineLog.Write("updates: " + update.Url + ": " + error.Message + "; trying the mirror");
                    useMirror = true;
                }
                if (useMirror) await DownloadAsync(update.Mirror, zip, progress);
                if (await Task.Run(() => Sha256Of(zip)) != update.Sha256.ToLowerInvariant()) {
                    try { File.Delete(zip); } catch (IOException) { }
                    throw new FormatException("Контрольная сумма обновления не совпала.");
                }
                // The owner's signature decides, not GitHub: without it nothing is unpacked or started.
                if (String.IsNullOrEmpty(update.SignatureUrl)) throw new FormatException("Обновление не подписано владельцем.");
                await DownloadAsync(update.SignatureUrl, zip + ".sig", null);
                if (!await Task.Run(() => Verified(zip))) throw Refused(zip);
            } finally { gate.Release(); }
        }
        // Unpacks a downloaded archive for LaunchInstaller. The signature is checked again: the archive may have waited for days.
        internal static string Unpack(string version) {
            string zip = ZipOf(version);
            if (!Verified(zip)) throw Refused(zip);
            string unpacked = Path.Combine(FolderOf(version), "unpacked");
            if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
            ZipFile.ExtractToDirectory(zip, unpacked);
            string exe = Path.Combine(unpacked, "Netlane.exe");
            if (!File.Exists(exe)) throw new FormatException("В архиве обновления нет Netlane.exe.");
            // The signature does not name the version: an old signed archive under a new tag must not install itself.
            string inside = FileVersionInfo.GetVersionInfo(exe).FileVersion;
            if (!UpdatePolicy.IsSame(inside, version)) throw new FormatException("В архиве обновления другая версия: " + inside + " вместо " + version + ".");
            return unpacked;
        }
        static FormatException Refused(string zip) {
            try { File.Delete(zip); File.Delete(zip + ".sig"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return new FormatException("Подпись обновления не прошла проверку. Обновление не установлено.");
        }
        static bool Verified(string zip) {
            FileInfo signature = new FileInfo(zip + ".sig");
            return File.Exists(zip) && signature.Exists && signature.Length <= 128 && ReleaseSignature.Verify(File.ReadAllBytes(zip), File.ReadAllBytes(signature.FullName));
        }
        static string Sha256Of(string path) {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        // Small notes next to the archives: the update that waits, the version that already tried to install
        // itself, and the version that started last (the installer waits for it, see Apply).
        static string NotePath(string name) { return Path.Combine(Root, name + ".txt"); }
        static string ReadNote(string name) { try { return File.Exists(NotePath(name)) ? File.ReadAllText(NotePath(name)).Trim() : null; } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } }
        static void WriteNote(string name, string text) { Directory.CreateDirectory(Root); File.WriteAllText(NotePath(name), text); }
        internal static StagedUpdate Staged() { return StagedUpdate.Parse(ReadNote("ready")); }
        internal static void Stage(UpdateManifest update, DateTime now) { WriteNote("ready", new StagedUpdate { Version = update.Version, Published = update.Published, Confirmed = now }.Format()); }
        internal static void DropStaged() { try { File.Delete(NotePath("ready")); } catch (Exception) { } }
        internal static string Attempted { get { return ReadNote("attempted"); } }
        internal static void MarkAttempted(string version) { WriteNote("attempted", version); }
        internal static void MarkStarted() { try { WriteNote("started", Program.Version); } catch (Exception error) { EngineLog.Write("updates: " + error.Message); } }

        // Archives of other versions, each with its unpacked copy, are of no use any more.
        internal static void Cleanup(string keep) {
            if (!Directory.Exists(Root)) return;
            foreach (string folder in Directory.GetDirectories(Root)) {
                Version version;
                if (Path.GetFileName(folder) == keep || !Version.TryParse(Path.GetFileName(folder), out version)) continue;
                try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        // A copy in a protected folder cannot replace itself: it only says that there is a new version.
        internal static bool CanReplaceItself() {
            string probe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".netlane-write-" + Guid.NewGuid().ToString("N"));
            try { File.WriteAllText(probe, ""); File.Delete(probe); return true; }
            catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; }
        }

        static async Task DownloadAsync(string url, string path, IProgress<int> progress) {
            Tls.Enable();
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.UserAgent = "Netlane/" + Program.Version;
            request.Timeout = 60000;
            request.ReadWriteTimeout = 60000;
            request.AllowAutoRedirect = true;
            using (StallGuard guard = new StallGuard(request, 60))
            using (HttpWebResponse response = (HttpWebResponse)await request.GetResponseAsync())
            using (Stream body = response.GetResponseStream())
            using (FileStream file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) {
                long total = response.ContentLength, read = 0;
                byte[] buffer = new byte[65536];
                int chunk, last = -1;
                while ((chunk = await body.ReadAsync(buffer, 0, buffer.Length)) > 0) {
                    await file.WriteAsync(buffer, 0, chunk);
                    read += chunk; guard.Moved();
                    if (total > 0) {
                        int percent = (int)Math.Min(100, read * 100 / total);
                        if (percent != last) { last = percent; if (progress != null) progress.Report(percent); }
                    }
                }
            }
            if (progress != null) progress.Report(100);
        }

        // The downloaded Netlane.exe installs itself: started as «Netlane.exe --apply-update <target> <pid> [--tray]»
        // from the unpacked folder, it waits for this process to exit, copies its own folder over the
        // installed one and starts the installed copy. No script and no shell are involved.
        internal static void LaunchInstaller(string unpacked, bool hidden) {
            string target = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string arguments = "--apply-update \"" + target + "\" " + Process.GetCurrentProcess().Id + (hidden ? " --tray" : "");
            Process.Start(new ProcessStartInfo(Path.Combine(unpacked, "Netlane.exe"), arguments) { UseShellExecute = false, WorkingDirectory = unpacked });
        }

        static string Log { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Netlane", "update.log"); } }
        static void Note(string text) { try { File.AppendAllText(Log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine); } catch (Exception) { } }

        internal static int Apply(string target, int parentPid, bool hidden = false) {
            string source = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            try {
                if (String.IsNullOrEmpty(target) || !File.Exists(Path.Combine(target, "Netlane.exe"))) { Note("apply: no Netlane.exe in " + target); return 2; }
                if (String.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) { Note("apply: source is the target"); return 2; }
                // Gone already, or not ours to wait for (access denied): either way go on.
                try { using (Process parent = Process.GetProcessById(parentPid)) parent.WaitForExit(60000); } catch (Exception) { }
                WaitForExit("Netlane", 30000); WaitForExit("trusttunnel_client", 30000);
            } catch (Exception error) { Note("apply: " + error.Message); return 2; }
            // Whatever happens next, this version does not install itself a second time.
            try { MarkAttempted(Program.Version); } catch (Exception error) { Note("apply: " + error.Message); }
            // The engines of a running session may be elevated (no waiting on them from here) and stop
            // within seconds after the app exits; route engines can take a little longer.
            return Replace(source, target, Path.Combine(Root, "previous"), 45, watch => StartAndWatch(target, hidden, watch)) ? 0 : 1;
        }
        // Puts source over target and starts it; the previous files come back if the copy fails or the new
        // version does not start.
        internal static bool Replace(string source, string target, string backup, int attempts, Func<bool, bool> start) {
            Exception last = null;
            bool saved = false;
            try { Backup(source, target, backup); saved = true; } catch (Exception error) { last = error; }
            for (int attempt = 0; saved && attempt < attempts; attempt++) {
                try { CopyTree(source, target); last = null; break; }
                catch (IOException error) { last = error; } catch (UnauthorizedAccessException error) { last = error; }
                if (attempt + 1 < attempts) System.Threading.Thread.Sleep(1000);
            }
            Note(last == null ? "apply: copied " + source + " to " + target : (saved ? "apply: copy failed: " : "apply: no copy of the previous version, nothing changed: ") + last.Message);
            if (last == null) {
                if (start(true)) { try { Directory.Delete(backup, true); } catch (Exception) { } Note("apply: " + Program.Version + " started"); return true; }
                Note("apply: " + Program.Version + " did not start, going back to the previous version");
            }
            if (saved) {
                Exception problem = null;
                for (int attempt = 0; attempt < 10; attempt++) {
                    try { CopyTree(backup, target); problem = null; break; } catch (Exception error) { problem = error; System.Threading.Thread.Sleep(500); }
                }
                Note(problem == null ? "apply: the previous version is back" : "apply: could not bring the previous version back: " + problem.Message);
            }
            // Not watched: a version before 0.9.29 does not report its start.
            start(false);
            return false;
        }
        // Keeps the files of target that source is about to overwrite.
        internal static void Backup(string source, string target, string backup) {
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            Directory.CreateDirectory(backup);
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) {
                string relative = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string old = Path.Combine(target, relative), kept = Path.Combine(backup, relative);
                if (!File.Exists(old)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(kept));
                File.Copy(old, kept, true);
            }
        }
        // Starts the installed app and waits until it says that its window is up (MarkStarted). An app that exits
        // before that, or says nothing for three minutes, has not started.
        internal static bool StartAndWatch(string target, bool hidden, bool watch = true) {
            try { File.Delete(NotePath("started")); } catch (Exception) { }
            try {
                using (Process process = Process.Start(new ProcessStartInfo(Path.Combine(target, "Netlane.exe"), hidden ? "--tray" : "") { UseShellExecute = true, WorkingDirectory = target })) {
                    if (!watch) return true;
                    for (int i = 0; i < 360; i++) {
                        bool gone = process != null && process.HasExited;
                        if (ReadNote("started") != null) return true;
                        if (gone) { Note("apply: the app exited with code " + process.ExitCode); return false; }
                        System.Threading.Thread.Sleep(500);
                    }
                    Note("apply: the app did not get ready in three minutes");
                    if (process != null) { process.Kill(); process.WaitForExit(10000); }
                }
            } catch (Exception error) { Note("apply: start failed: " + error.Message); }
            return false;
        }
        // Other copies of the app and the engine still hold files in the target; this one is excluded.
        static void WaitForExit(string name, int milliseconds) {
            int self = Process.GetCurrentProcess().Id;
            foreach (Process process in Process.GetProcessesByName(name)) {
                using (process) { if (process.Id == self) continue; try { process.WaitForExit(milliseconds); } catch (Exception) { } }
            }
        }
        internal static void CopyTree(string source, string target) {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            foreach (string folder in Directory.GetDirectories(source)) CopyTree(folder, Path.Combine(target, Path.GetFileName(folder)));
        }
    }
}
