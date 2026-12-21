using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Netlane {
    // The public update channel: a small latest.json in a public repository, no token in the client.
    // Url is the main download; Mirror, when set, is tried if the main one fails.
    internal sealed class UpdateManifest {
        internal string Version, Url, Sha256, Notes, Mirror, SignatureUrl;
        // When the release was published; MaxValue (never old enough) when GitHub did not tell.
        internal DateTime Published = DateTime.MaxValue;
    }

    // A verified archive on disk that waits for a quiet moment. Confirmed: when GitHub last named it the latest release.
    internal sealed class StagedUpdate {
        internal string Version;
        internal DateTime Published, Confirmed;
        internal string Format() { return Version + "\n" + Published.ToString("o") + "\n" + Confirmed.ToString("o"); }
        internal static StagedUpdate Parse(string text) {
            string[] lines = (text ?? "").Replace("\r", "").Split('\n');
            Version parsed; DateTime published, confirmed;
            if (lines.Length < 3 || !System.Version.TryParse(lines[0], out parsed) || !UpdatePolicy.TryTime(lines[1], out published) || !UpdatePolicy.TryTime(lines[2], out confirmed)) return null;
            return new StagedUpdate { Version = parsed.ToString(), Published = published, Confirmed = confirmed };
        }
    }

    // When an update may install itself. A release waits a day after publication: the owner sees a bad one first
    // and publishes the next, which starts the day again. «Обновить» does not wait.
    internal static class UpdatePolicy {
        internal static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6), RetryAfter = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan Quarantine = TimeSpan.FromHours(24), ConfirmedFor = TimeSpan.FromHours(24), VpnOffFor = TimeSpan.FromMinutes(5);

        internal static bool TryTime(string text, out DateTime time) {
            return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out time);
        }
        internal static bool IsNewer(string offered, string current) {
            Version a, b;
            return Version.TryParse(offered, out a) && Version.TryParse(current, out b) && a > b;
        }
        internal static bool IsSame(string a, string b) {
            Version x, y;
            return Version.TryParse(a, out x) && Version.TryParse(b, out y) && x.Major == y.Major && x.Minor == y.Minor && Math.Max(0, x.Build) == Math.Max(0, y.Build);
        }
        // attempted: the version that already tried to install itself on this computer. One try: a version that
        // did not take must not restart the app again and again.
        internal static bool MayInstall(StagedUpdate staged, string current, string attempted, DateTime now) {
            return staged != null && IsNewer(staged.Version, current) && !IsSame(staged.Version, attempted)
                && now - staged.Published >= Quarantine && now - staged.Confirmed <= ConfirmedFor;
        }
    }

    // The owner's release key (ECDSA P-256, SHA-256). Its private half is not on GitHub: an update is
    // installed only when Netlane-windows-x64.zip.sig verifies with this key, so a stolen GitHub account
    // cannot ship code to installed apps. The same key signs the server and the macOS client.
    internal static class ReleaseSignature {
        static readonly byte[] X = Hex("b5ca1516f75fb306721650eabc73d1e194bbc3140babb8b0347b6ffa7c741817");
        static readonly byte[] Y = Hex("4cb1f46a37124412e3a6250857f0af3b9f9f5f27cc792bb48554f4f711b3d676");

        internal static bool Verify(byte[] data, byte[] der) {
            byte[] raw = Raw(der);
            if (raw == null || data == null) return false;
            // BCRYPT_ECCPUBLIC_BLOB: "ECS1", key length 32, then X and Y.
            byte[] blob = new byte[8 + 64];
            BitConverter.GetBytes(0x31534345).CopyTo(blob, 0);
            BitConverter.GetBytes(32).CopyTo(blob, 4);
            X.CopyTo(blob, 8); Y.CopyTo(blob, 40);
            try {
                using (System.Security.Cryptography.CngKey key = System.Security.Cryptography.CngKey.Import(blob, System.Security.Cryptography.CngKeyBlobFormat.EccPublicBlob))
                using (System.Security.Cryptography.ECDsaCng ecdsa = new System.Security.Cryptography.ECDsaCng(key)) {
                    ecdsa.HashAlgorithm = System.Security.Cryptography.CngAlgorithm.Sha256;
                    return ecdsa.VerifyData(data, raw);
                }
            } catch (System.Security.Cryptography.CryptographicException) { return false; }
        }

        // openssl writes the signature as DER SEQUENCE { INTEGER r, INTEGER s }; CNG wants r || s, 32 bytes each.
        internal static byte[] Raw(byte[] der) {
            if (der == null || der.Length < 8 || der.Length > 72 || der[0] != 0x30 || der[1] != der.Length - 2) return null;
            byte[] raw = new byte[64];
            int at = 2;
            for (int part = 0; part < 2; part++) {
                if (at + 2 > der.Length || der[at] != 0x02) return null;
                int length = der[at + 1];
                at += 2;
                if (length < 1 || length > 33 || at + length > der.Length) return null;
                int start = at, count = length;
                while (count > 0 && der[start] == 0) { start++; count--; }
                if (count > 32) return null;
                Buffer.BlockCopy(der, start, raw, part * 32 + 32 - count, count);
                at += length;
            }
            return at == der.Length ? raw : null;
        }

        static byte[] Hex(string text) {
            byte[] bytes = new byte[text.Length / 2];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(text.Substring(i * 2, 2), 16);
            return bytes;
        }
    }

    // GitHub and most subscription servers accept TLS 1.2+ only. The assembly now declares .NET Framework 4.8
    // (Program.cs), whose default is the system's choice; TLS 1.2 and 1.3 are still asked for explicitly, so a
    // machine with old defaults keeps working. Every HTTPS request goes through this before it is made.
    internal static class Tls {
        internal static void Enable() {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
        }
    }

    // HttpWebRequest ignores Timeout in its async calls: this aborts a request that stands still.
    internal sealed class StallGuard : IDisposable {
        readonly System.Threading.Timer timer;
        readonly int seconds;
        internal StallGuard(HttpWebRequest request, int seconds) {
            this.seconds = seconds;
            timer = new System.Threading.Timer(delegate { try { request.Abort(); } catch (Exception) { } }, null, seconds * 1000, System.Threading.Timeout.Infinite);
        }
        internal void Moved() { timer.Change(seconds * 1000, System.Threading.Timeout.Infinite); }
        public void Dispose() { timer.Dispose(); }
    }

    internal static class UpdateFeed {
        // Updates come from one place: the latest published release of the public repository (drafts and
        // pre-releases are never "latest"). The archive is its asset, checked by the SHA-256 digest GitHub computes.
        internal const string Repository = "divezh/netlane-windows";
        internal const string ReleaseUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
        internal const string AssetName = "Netlane-windows-x64.zip";

        internal static async Task<UpdateManifest> FetchAsync() {
            try { return ParseRelease(await GetAsync(ReleaseUrl, "application/vnd.github+json")); }
            catch (WebException error) { throw new FormatException("Не удалось узнать последний релиз: " + error.Message); }
        }

        static async Task<string> GetAsync(string url, string accept) {
            Tls.Enable();
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.UserAgent = "Netlane/" + Program.Version;
            request.Accept = accept;
            request.Timeout = 15000;
            request.ReadWriteTimeout = 15000;
            request.AllowAutoRedirect = true;
            using (new StallGuard(request, 20))
            using (HttpWebResponse response = (HttpWebResponse)await request.GetResponseAsync())
            using (Stream body = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(body, Encoding.UTF8))
                return await reader.ReadToEndAsync();
        }

        // GitHub's "latest release": tag vX.Y.Z, the archive asset and the SHA-256 digest GitHub computes for it.
        internal static UpdateManifest ParseRelease(string json) {
            Dictionary<string, object> root = Deserialize(json, 1 << 21);
            if (root == null) throw new FormatException("GitHub вернул неожиданный ответ о релизе.");
            object flag;
            if ((root.TryGetValue("draft", out flag) && flag is bool && (bool)flag) || (root.TryGetValue("prerelease", out flag) && flag is bool && (bool)flag))
                throw new FormatException("Последний релиз — предварительный.");
            string tag = Text(root, "tag_name");
            if (tag != null && tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(1);
            object assetsValue;
            object[] assets = root.TryGetValue("assets", out assetsValue) ? assetsValue as object[] : null;
            if (assets == null) { System.Collections.ArrayList list = assetsValue as System.Collections.ArrayList; if (list != null) assets = list.ToArray(); }
            Dictionary<string, object> asset = assets == null ? null : assets.OfType<Dictionary<string, object>>().FirstOrDefault(a => Text(a, "name") == AssetName);
            if (asset == null) throw new FormatException("В последнем релизе нет " + AssetName + ".");
            string digest = Text(asset, "digest");
            string sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest.Substring(7) : null;
            // An unsigned release is never installed, so it is not offered either.
            Dictionary<string, object> signature = assets.OfType<Dictionary<string, object>>().FirstOrDefault(a => Text(a, "name") == AssetName + ".sig");
            string signatureUrl = signature == null ? null : Text(signature, "browser_download_url");
            if (!IsHttps(signatureUrl)) throw new FormatException("Последний релиз не подписан владельцем.");
            UpdateManifest manifest = Validate(tag, Text(asset, "browser_download_url"), sha, ReleaseNotes(Text(root, "body")), null);
            manifest.SignatureUrl = signatureUrl;
            DateTime published;
            if (UpdatePolicy.TryTime(Text(root, "published_at"), out published)) manifest.Published = published;
            return manifest;
        }

        // The dialog shows one short line: the points of the release notes (the CHANGELOG section), joined.
        internal static string ReleaseNotes(string body) {
            if (body == null) return null;
            List<string> points = new List<string>();
            foreach (string raw in body.Replace("\r", "").Split('\n')) {
                string line = raw.Trim();
                if (line.StartsWith("- ") || line.StartsWith("* ")) points.Add(line.Substring(2).Replace("`", "").Replace("**", "").Trim());
            }
            string notes = String.Join(" ", points).Trim();
            if (notes.Length > 240) notes = notes.Substring(0, 240).TrimEnd() + "…";
            return notes.Length == 0 ? null : notes;
        }

        static Dictionary<string, object> Deserialize(string json, int limit) {
            try { return new JavaScriptSerializer { MaxJsonLength = limit }.DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        static bool IsHttps(string url) {
            Uri parsed;
            return url != null && url.Length <= 2048 && Uri.TryCreate(url, UriKind.Absolute, out parsed) && parsed.Scheme == Uri.UriSchemeHttps;
        }

        static UpdateManifest Validate(string version, string url, string sha, string notes, string mirror) {
            Version parsed;
            if (version == null || version.Length > 32 || !Version.TryParse(version, out parsed))
                throw new FormatException("В последнем релизе нет версии.");
            if (!IsHttps(url))
                throw new FormatException("В последнем релизе нет ссылки на архив.");
            if (sha == null || !Regex.IsMatch(sha, @"\A[0-9a-fA-F]{64}\z"))
                throw new FormatException("У архива в последнем релизе нет SHA-256.");
            if (notes != null) {
                notes = notes.Trim();
                if (notes.Length == 0 || notes.Length > 500 || notes.Any(Char.IsControl)) notes = null;
            }
            if (!IsHttps(mirror) || mirror == url) mirror = null;
            return new UpdateManifest { Version = version, Url = url, Sha256 = sha.ToLowerInvariant(), Notes = notes, Mirror = mirror };
        }

        static string Text(Dictionary<string, object> map, string key) {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value as string : null;
        }
    }
}
