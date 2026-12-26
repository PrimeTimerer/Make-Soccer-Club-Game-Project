// New versions of the port from GitHub Releases: the newest release's zip (Sakatsuku_PC_<stamp>.zip) against this
// folder's version (version.txt from tools\make_release.ps1, else the newer of build-release\SakatsukuRecomp.exe and
// Sakatsuku Launcher.exe). Installing replaces only the app files of the zip; game\, gamedata\, logs\, update\,
// launcher.ini and personal cheat files are never written, whatever the zip holds. Replaced files are backed up under
// update\backup so Rollback() restores them; build-release\SakatsukuRecomp.prev.exe is also kept.
// A newly installed launcher is verified with --selftest (30s timeout) and auto-rolled back on failure.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;

namespace SakatsukuLauncher
{
    public class ReleaseInfo
    {
        public string Tag, Name, Notes, PageUrl, ZipName, ZipUrl, AssetUrl, Stamp, Digest;
        public long ZipSize;
        public bool Newer;
        public bool NoRelease;
        public bool Skipped;
        public string Error;
    }

    // Optional token for private mirrors/repos: DPAPI-encrypted TokenProtected in launcher.ini, or gh auth token
    // when UseGhCli == "1" (default "0" since the official Sakatsuku repo is public). A real token is ONLY ever
    // sent to https://api.github.com (loopback uses SAKATSUKU_LAUNCHER_TEST_TOKEN).
    public static class Auth
    {
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SakatsukuLauncher.token.v1");
        static string ghToken;
        static bool ghAsked;

        public static bool UseGhCli(Launcher launcher)
        {
            return launcher.State("UseGhCli", "0") == "1";
        }

        public static bool HasSaved(Launcher launcher)
        {
            return launcher.State("TokenProtected", "").Length > 0;
        }

        public static void Save(Launcher launcher, string token)
        {
            string trimmed = (token ?? "").Trim();
            if (trimmed.Length == 0)
            {
                Clear(launcher);
                return;
            }
            byte[] sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(trimmed), Entropy, DataProtectionScope.CurrentUser);
            launcher.SetState("TokenProtected", Convert.ToBase64String(sealedBytes));
        }

        public static void Clear(Launcher launcher)
        {
            launcher.SetState("TokenProtected", "");
        }

        static string Saved(Launcher launcher)
        {
            try
            {
                string text = launcher.State("TokenProtected", "");
                if (text.Length == 0)
                    return null;
                string token = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), Entropy, DataProtectionScope.CurrentUser));
                return token.Length > 0 ? token : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string GhPath()
        {
            try
            {
                foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    if (dir.Trim().Length == 0)
                        continue;
                    string path = Path.Combine(dir.Trim().Trim('"'), "gh.exe");
                    if (File.Exists(path))
                        return path;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        static string FromGh()
        {
            if (ghAsked)
                return ghToken;
            ghAsked = true;
            try
            {
                string gh = GhPath();
                if (gh == null)
                    return null;
                var info = new ProcessStartInfo(gh, "auth token --hostname github.com")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(info))
                {
                    string text = p.StandardOutput.ReadToEnd().Trim();
                    if (!p.WaitForExit(8000))
                        return null;
                    if (p.ExitCode == 0 && text.Length > 0 && !text.Contains(" "))
                        ghToken = text;
                }
            }
            catch (Exception)
            {
            }
            return ghToken;
        }

        public static string For(Launcher launcher, string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.IsFile)
                return null;
            if (uri.IsLoopback)
            {
                string test = Environment.GetEnvironmentVariable("SAKATSUKU_LAUNCHER_TEST_TOKEN");
                return string.IsNullOrEmpty(test) ? null : test;
            }
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                return null;
            string saved = Saved(launcher);
            if (saved != null)
                return saved;
            return UseGhCli(launcher) ? FromGh() : null;
        }

        public static string Describe(Launcher launcher)
        {
            if (Saved(launcher) != null)
                return "저장된 DPAPI 토큰 사용";
            if (UseGhCli(launcher))
                return FromGh() != null ? "이 PC의 GitHub CLI 로그인 사용" : "GitHub CLI 로그인 사용 중 (gh 토큰 없음)";
            return "공개 저장소 (토큰 없음)";
        }
    }

    public static class PortUpdate
    {
        public const string Repository = "PrimeTimerer/Make-Soccer-Club-Game-Project";
        public const string OldName = "Sakatsuku Launcher.old.exe";
        public static string ReleasesPage { get { return "https://github.com/" + Repository + "/releases"; } }
        static readonly Regex ZipPattern = new Regex(@"^Sakatsuku_PC_(\d{8}-\d{4})\.zip$", RegexOptions.IgnoreCase);
        public static bool Disabled;   // --shot: no network

        public static string Feed(Launcher launcher)
        {
            string feed = launcher.State("UpdateFeed", "");
            if (feed.Length > 0)
                return feed;
            return "https://api.github.com/repos/" + Repository + "/releases/latest";
        }

        // This folder's version: version.txt (a release), else the newer of the game exe and the launcher
        // (matching tools\make_release.ps1).
        public static string LocalStamp(Launcher launcher)
        {
            try
            {
                string file = Path.Combine(launcher.Dir, "version.txt");
                if (File.Exists(file))
                {
                    Match m = Regex.Match(File.ReadAllText(file, Encoding.UTF8), @"\d{8}-\d{4}");
                    if (m.Success)
                        return m.Value;
                }
                DateTime newest = DateTime.MinValue;
                foreach (string exe in new[] { launcher.Exe, Path.Combine(launcher.Dir, Launcher.ExeName) })
                    if (File.Exists(exe) && File.GetLastWriteTime(exe) > newest)
                        newest = File.GetLastWriteTime(exe);
                if (newest > DateTime.MinValue)
                    return newest.ToString("yyyyMMdd-HHmm");
            }
            catch (Exception)
            {
            }
            return "";
        }

        public static bool IsGitCheckout(Launcher launcher)
        {
            return Directory.Exists(Path.Combine(launcher.Dir, ".git"));
        }

        static bool IsLocal(string address)
        {
            Uri uri;
            return Uri.TryCreate(address, UriKind.Absolute, out uri) ? uri.IsFile : Path.IsPathRooted(address);
        }

        static string LocalPath(string address)
        {
            Uri uri;
            return Uri.TryCreate(address, UriKind.Absolute, out uri) && uri.IsFile ? uri.LocalPath : address;
        }

        static WebClient Web()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            var web = new WebClient { Encoding = Encoding.UTF8 };
            web.Headers[HttpRequestHeader.UserAgent] = "SakatsukuLauncher";
            return web;
        }

        static string Get(string address, string token)
        {
            if (IsLocal(address))
                return File.ReadAllText(LocalPath(address), Encoding.UTF8);
            using (WebClient web = Web())
            {
                web.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                if (token != null)
                    web.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
                return web.DownloadString(address);
            }
        }

        static int Status(WebException error)
        {
            var response = error.Response as HttpWebResponse;
            return response == null ? 0 : (int)response.StatusCode;
        }

        static void DownloadAsset(string address, string token, string target)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            var request = (HttpWebRequest)WebRequest.Create(address);
            request.UserAgent = "SakatsukuLauncher";
            request.Accept = "application/octet-stream";
            request.AllowAutoRedirect = false;
            if (token != null)
                request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                int code = (int)response.StatusCode;
                if (code >= 300 && code < 400)
                {
                    string location = response.Headers[HttpResponseHeader.Location];
                    if (string.IsNullOrEmpty(location))
                        throw new InvalidDataException("GitHub이 파일의 주소를 주지 않았습니다.");
                    using (WebClient web = Web())
                        web.DownloadFile(new Uri(new Uri(address), location), target);
                    return;
                }
                if (code != 200)
                    throw new InvalidDataException("파일을 받지 못했습니다 (HTTP " + code + ").");
                using (Stream body = response.GetResponseStream())
                using (FileStream file = File.Create(target))
                    body.CopyTo(file);
            }
        }

        static string Sha256File(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        static string ParseSha256Digest(object value)
        {
            string s = value as string;
            if (string.IsNullOrEmpty(s))
                return null;
            if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(7);
            s = s.Trim().ToLowerInvariant();
            return Regex.IsMatch(s, "^[0-9a-f]{64}$") ? s : null;
        }

        public static ReleaseInfo Check(Launcher launcher)
        {
            var info = new ReleaseInfo();
            try
            {
                string feed = Feed(launcher);
                var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                string token = Auth.For(launcher, feed), text;
                try
                {
                    text = Get(feed, token);
                }
                catch (WebException error)
                {
                    int status = Status(error);
                    if (status == 401)
                        throw new InvalidOperationException("토큰이 거부되었습니다 (만료되었거나 잘못된 토큰입니다 · HTTP 401).");
                    if (status == 403)
                        throw new InvalidOperationException("GitHub이 요청을 거절했습니다 (요청 횟수 한도 또는 권한 부족 · HTTP 403).");
                    if (status == 404 && feed.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
                    {
                        bool visible = false;
                        try
                        {
                            Get(feed.Substring(0, feed.Length - "/releases/latest".Length), token);
                            visible = true;
                        }
                        catch (WebException)
                        {
                        }
                        if (visible)
                        {
                            info.NoRelease = true;
                            launcher.SetState("LastUpdateCheck", DateTime.Now.ToString("yyyy-MM-dd"));
                            return info;
                        }
                        throw new InvalidOperationException(token == null
                            ? "저장소를 찾지 못했습니다 (HTTP 404). 비공개 저장소라면 토큰이 필요합니다."
                            : "이 토큰으로는 저장소를 볼 수 없습니다 (HTTP 404 · 읽기 권한 확인).");
                    }
                    throw;
                }
                var release = json.Deserialize<Dictionary<string, object>>(text);
                info.Tag = release["tag_name"] as string;
                info.Name = release.ContainsKey("name") ? release["name"] as string : info.Tag;
                info.Notes = release.ContainsKey("body") ? release["body"] as string : "";
                info.PageUrl = release.ContainsKey("html_url") ? release["html_url"] as string : null;
                object assetsObj;
                var assets = release.TryGetValue("assets", out assetsObj) ? assetsObj as IEnumerable : null;
                if (assets != null && !(assets is string))
                {
                    foreach (object a in assets)
                    {
                        var asset = a as Dictionary<string, object>;
                        if (asset == null)
                            continue;
                        string name = asset.ContainsKey("name") ? asset["name"] as string : null;
                        Match m = ZipPattern.Match(name ?? "");
                        if (!m.Success)
                            continue;
                        info.ZipName = name;
                        info.ZipUrl = asset.ContainsKey("browser_download_url") ? asset["browser_download_url"] as string : null;
                        info.AssetUrl = asset.ContainsKey("url") ? asset["url"] as string : null;
                        info.ZipSize = asset.ContainsKey("size") ? Convert.ToInt64(asset["size"]) : 0;
                        info.Digest = asset.ContainsKey("digest") ? ParseSha256Digest(asset["digest"]) : null;
                        info.Stamp = m.Groups[1].Value;
                        break;
                    }
                }
                string local = LocalStamp(launcher);
                info.Newer = info.Stamp != null && string.CompareOrdinal(info.Stamp, local) > 0;
                string skip = launcher.State("SkipUpdate", "");
                if (info.Newer && !string.IsNullOrEmpty(skip) && skip == info.Stamp)
                {
                    info.Newer = false;
                    info.Skipped = true;
                }
                launcher.SetState("LastUpdateCheck", DateTime.Now.ToString("yyyy-MM-dd"));
            }
            catch (Exception error)
            {
                info.Error = error.Message;
            }
            return info;
        }

        public static void CheckDaily(Launcher launcher, Action<ReleaseInfo> done)
        {
            if (Disabled || launcher.State("LastUpdateCheck", "") == DateTime.Now.ToString("yyyy-MM-dd") || launcher.Setting("UpdateCheck") == "0")
                return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReleaseInfo info = Check(launcher);
                if (Application.Current != null)
                    Application.Current.Dispatcher.BeginInvoke((Action)delegate { done(info); });
            });
        }

        static string DownloadDir(Launcher launcher) { return Path.Combine(launcher.Dir, "update", "download"); }
        static string ReadyDir(Launcher launcher) { return Path.Combine(launcher.Dir, "update", "ready"); }
        static string BackupDir(Launcher launcher) { return Path.Combine(launcher.Dir, "update", "backup"); }

        public static void CleanUp(Launcher launcher)
        {
            string old = Path.Combine(launcher.Dir, OldName);
            string download = DownloadDir(launcher);
            for (int i = 0; i < 10 && (File.Exists(old) || Directory.Exists(download)); i++)
            {
                try
                {
                    if (File.Exists(old))
                        File.Delete(old);
                }
                catch (Exception)
                {
                }
                try
                {
                    if (Directory.Exists(download))
                        Directory.Delete(download, true);
                }
                catch (Exception)
                {
                }
                if (File.Exists(old) || Directory.Exists(download))
                    Thread.Sleep(200);
            }
        }

        public static string[] Ready(Launcher launcher)
        {
            try
            {
                string marker = Path.Combine(ReadyDir(launcher), "ready.txt");
                if (!File.Exists(marker))
                    return null;
                string[] parts = File.ReadAllText(marker, Encoding.UTF8).Trim().Split('\t');
                return parts.Length == 2 ? parts : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static string Previous(Launcher launcher)
        {
            try
            {
                string marker = Path.Combine(BackupDir(launcher), "from.txt");
                return File.Exists(marker) ? File.ReadAllText(marker, Encoding.UTF8).Split('\t')[0] : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static void ExtractZipSafe(string zipPath, string destination)
        {
            Directory.CreateDirectory(destination);
            string root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string rel = entry.FullName.Replace('/', '\\');
                    if (string.IsNullOrEmpty(rel) || rel.EndsWith("\\"))
                        continue;
                    string target = Path.GetFullPath(Path.Combine(root, rel));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("ZIP 경로가 안전하지 않습니다: " + entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
        }

        public static void Download(Launcher launcher, ReleaseInfo info, Action<string> progress)
        {
            if (string.IsNullOrEmpty(info.ZipUrl) && string.IsNullOrEmpty(info.AssetUrl))
                throw new InvalidOperationException("최신 릴리스에 Sakatsuku_PC_<날짜>.zip이 없습니다.");
            string work = DownloadDir(launcher);
            if (Directory.Exists(work))
                Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            string zip = Path.Combine(work, info.ZipName);
            progress("받는 중: " + info.ZipName + " (" + PcInfo.Size(info.ZipSize) + ")");
            string token = string.IsNullOrEmpty(info.AssetUrl) ? null : Auth.For(launcher, info.AssetUrl);
            string localCandidate = info.ZipUrl ?? info.AssetUrl;
            if (IsLocal(localCandidate))
                File.Copy(LocalPath(localCandidate), zip, true);
            else if (token != null && !string.IsNullOrEmpty(info.AssetUrl))
                DownloadAsset(info.AssetUrl, token, zip);
            else if (!string.IsNullOrEmpty(info.ZipUrl))
                using (WebClient web = Web())
                    web.DownloadFile(info.ZipUrl, zip);
            else
                DownloadAsset(info.AssetUrl, null, zip);

            long actualSize = new FileInfo(zip).Length;
            if (info.ZipSize > 0 && actualSize != info.ZipSize)
                throw new InvalidDataException("받은 파일 크기가 다릅니다 (예상 " + info.ZipSize + ", 실제 " + actualSize + ").");
            if (!string.IsNullOrEmpty(info.Digest))
            {
                string actualHash = Sha256File(zip);
                if (!string.Equals(actualHash, info.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 해시가 일치하지 않습니다. 다시 시도하세요.");
            }
            progress("압축을 푸는 중...");
            string unpacked = Path.Combine(work, "new");
            ExtractZipSafe(zip, unpacked);
            string root = unpacked;
            string[] tops = Directory.GetDirectories(unpacked);
            if (!File.Exists(Path.Combine(root, Launcher.ExeName)) && tops.Length == 1)
                root = tops[0];
            if (!File.Exists(Path.Combine(root, Launcher.ExeName)) || !File.Exists(Path.Combine(root, "build-release", Game.Exe)))
                throw new InvalidDataException("zip 안에 런처와 게임 실행 파일이 없습니다.");
            string ready = ReadyDir(launcher);
            if (Directory.Exists(ready))
                Directory.Delete(ready, true);
            Directory.CreateDirectory(Path.GetDirectoryName(ready));
            Directory.Move(root, ready);
            File.WriteAllText(Path.Combine(ready, "ready.txt"), info.Stamp + "\t" + info.Tag, new UTF8Encoding(false));
            Directory.Delete(work, true);
            progress("받아 둠: " + info.Tag);
        }

        public static string Install(Launcher launcher, ReleaseInfo info, Action<string> progress)
        {
            if (IsGitCheckout(launcher))
                throw new InvalidOperationException("이 폴더는 git 저장소(개발 폴더)라 자동 설치를 하지 않습니다. 릴리스 zip을 다른 폴더에 받아 쓰세요.");
            if (Game.IsRunning)
                throw new InvalidOperationException("게임이 실행 중입니다. 게임을 닫은 뒤 다시 하세요.");
            string[] ready = Ready(launcher);
            if (ready == null || ready[0] != info.Stamp)
                Download(launcher, info, progress);
            return Apply(launcher, progress);
        }

        public static bool AutoEnabled(Launcher launcher)
        {
            return launcher.Setting("AutoUpdate") != "0" && !IsGitCheckout(launcher);
        }

        public static void DownloadInBackground(Launcher launcher, ReleaseInfo info, Action<string> done)
        {
            string[] ready = Ready(launcher);
            if (ready != null && ready[0] == info.Stamp)
            {
                done(null);
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    Download(launcher, info, delegate(string line) { });
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
                if (Application.Current != null)
                    Application.Current.Dispatcher.BeginInvoke((Action)delegate { done(error); });
            });
        }

        static void Log(Launcher launcher, string line)
        {
            try
            {
                Directory.CreateDirectory(launcher.LogsDir);
                File.AppendAllText(Path.Combine(launcher.LogsDir, "update.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + line + "\r\n", new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        public static bool ApplyAtStart(Launcher launcher, string[] args)
        {
            string[] ready = Ready(launcher);
            if (ready == null)
                return false;
            if (string.CompareOrdinal(ready[0], LocalStamp(launcher)) <= 0 || IsGitCheckout(launcher))
            {
                try
                {
                    Directory.Delete(ReadyDir(launcher), true);
                }
                catch (Exception)
                {
                }
                return false;
            }
            if (!AutoEnabled(launcher) || Game.IsRunning)
                return false;
            try
            {
                string next = Apply(launcher, delegate(string line) { });
                Log(launcher, ready[1] + " 적용");
                Process.Start(new ProcessStartInfo(next, string.Join(" ", args.Select(a => "\"" + a + "\"")))
                {
                    WorkingDirectory = launcher.Dir
                });
                return true;
            }
            catch (Exception error)
            {
                Log(launcher, ready[1] + " 적용 실패: " + error.Message);
                return false;
            }
        }

        public static int CheckHeadless(Launcher launcher)
        {
            ReleaseInfo info = Check(launcher);
            if (info.Error != null)
            {
                Log(launcher, "확인 실패: " + info.Error);
                Console.Error.WriteLine(info.Error);
                return 1;
            }
            if (info.NoRelease)
            {
                string msg = "릴리스 없음 (" + Auth.Describe(launcher) + ")";
                Log(launcher, msg);
                Console.WriteLine(msg);
                return 0;
            }
            string status = info.Newer
                ? "새 버전 있음: " + info.Tag + " (" + info.Stamp + ")"
                : (info.Skipped ? "건너뛴 버전: " + info.Stamp : "최신 상태 (" + LocalStamp(launcher) + ")");
            Log(launcher, status);
            Console.WriteLine(status);
            return 0;
        }

        public static int RunHeadless(Launcher launcher)
        {
            ReleaseInfo info = Check(launcher);
            if (info.Error != null)
            {
                Log(launcher, "확인 실패: " + info.Error);
                Console.Error.WriteLine(info.Error);
                return 1;
            }
            if (info.NoRelease)
            {
                Log(launcher, "릴리스가 아직 없습니다.");
                return 0;
            }
            if (!info.Newer)
            {
                Log(launcher, info.Skipped ? "자가 점검에 실패했던 새 버전을 건너뜀: " + info.Stamp
                                           : "새 버전 없음 (현재 " + LocalStamp(launcher) + ", 최신 " + (info.Stamp ?? "?") + ")");
                return 0;
            }
            try
            {
                Install(launcher, info, delegate(string line) { Log(launcher, line); });
                return 0;
            }
            catch (Exception error)
            {
                Log(launcher, "설치 실패: " + error.Message);
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        public static int RollbackHeadless(Launcher launcher)
        {
            try
            {
                Rollback(launcher, delegate(string line) { Log(launcher, line); });
                return 0;
            }
            catch (Exception error)
            {
                Log(launcher, "되돌리기 실패: " + error.Message);
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        static readonly HashSet<string> PersonalCheatFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cheats\\enabled.txt",
            "cheats\\values.txt",
            "cheats\\players.txt",
            "cheats\\lists.txt",
            "cheats\\training.txt",
            "cheats\\staff.txt",
            "cheats\\teamcolor.txt",
            "cheats\\teamcolor_backup.txt",
        };

        // Files an update never writes, whatever a zip holds.
        public static bool Protected(string relative)
        {
            string r = relative.Replace('/', '\\').TrimStart('\\').ToLowerInvariant();
            foreach (string dir in new[] { "game\\", "gamedata\\", "logs\\", "update\\", "cheats\\live\\", "cheats\\saves\\" })
                if (r.StartsWith(dir))
                    return true;
            if (r == "launcher.ini" || r == "ready.txt" || r == OldName.ToLowerInvariant())
                return true;
            if (PersonalCheatFiles.Contains(r))
                return true;
            if (r.StartsWith("cheats\\") && r.EndsWith(".ini"))
                return true;
            return false;
        }

        static List<string> Relative(string root)
        {
            if (!Directory.Exists(root))
                return new List<string>();
            string prefix = root.TrimEnd('\\') + "\\";
            return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => f.Substring(prefix.Length))
                .Where(r => !Protected(r))
                .ToList();
        }

        static void Replace(Launcher launcher, string from, List<string> files)
        {
            string me = Path.Combine(launcher.Dir, Launcher.ExeName);
            string old = Path.Combine(launcher.Dir, OldName);
            bool moved = false;
            if (files.Any(f => f.Equals(Launcher.ExeName, StringComparison.OrdinalIgnoreCase)) && File.Exists(me))
            {
                if (File.Exists(old))
                    File.Delete(old);
                File.Move(me, old);
                moved = true;
            }
            try
            {
                foreach (string relative in files)
                {
                    string target = Path.Combine(launcher.Dir, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(Path.Combine(from, relative), target, true);
                }
            }
            catch (Exception)
            {
                if (moved && !File.Exists(me) && File.Exists(old))
                    File.Move(old, me);
                throw;
            }
        }

        static string Apply(Launcher launcher, Action<string> progress)
        {
            string root = ReadyDir(launcher);
            string[] ready = Ready(launcher);
            if (ready == null)
                throw new InvalidOperationException("받아 둔 새 버전이 없습니다.");
            if (Game.IsRunning)
                throw new InvalidOperationException("게임이 실행 중입니다. 게임을 닫은 뒤 다시 하세요.");
            List<string> files = Relative(root);
            string backup = BackupDir(launcher);
            string kept = Path.Combine(backup, "files");
            string versionFile = Path.Combine(launcher.Dir, "version.txt");
            progress("지금 버전을 백업하는 중...");
            string oldStamp = LocalStamp(launcher);
            string exe = Path.Combine(launcher.Dir, "build-release", Game.Exe);
            if (File.Exists(exe))
                File.Copy(exe, Path.Combine(launcher.Dir, "build-release", "SakatsukuRecomp.prev.exe"), true);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            Directory.CreateDirectory(kept);
            var added = new List<string>();
            foreach (string relative in files)
            {
                string target = Path.Combine(launcher.Dir, relative);
                if (!File.Exists(target))
                {
                    added.Add(relative);
                    continue;
                }
                string keep = Path.Combine(kept, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(keep));
                File.Copy(target, keep, true);
            }
            File.WriteAllLines(Path.Combine(backup, "added.txt"), added.ToArray(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(backup, "from.txt"), oldStamp + "\t" + (File.Exists(versionFile) ? "file" : "none"), new UTF8Encoding(false));
            progress("새 파일로 바꾸는 중...");
            try
            {
                Replace(launcher, root, files);
            }
            catch (Exception)
            {
                try
                {
                    PutBack(launcher);
                }
                catch (Exception)
                {
                }
                throw;
            }
            File.WriteAllText(versionFile, ready[0], new UTF8Encoding(false));
            if (files.Any(f => f.Equals(Launcher.ExeName, StringComparison.OrdinalIgnoreCase)))
            {
                string why = SelfTest(launcher);
                if (why != null)
                {
                    try
                    {
                        File.Delete(Path.Combine(launcher.Dir, Launcher.ExeName));
                    }
                    catch (Exception)
                    {
                    }
                    PutBack(launcher);
                    launcher.SetState("SkipUpdate", ready[0]);
                    try
                    {
                        Directory.Delete(root, true);
                    }
                    catch (Exception)
                    {
                    }
                    string text = "새 런처가 자가 점검에 실패해 설치를 되돌렸습니다: " + ready[1] + " (" + why + ")";
                    Log(launcher, text);
                    throw new InvalidOperationException(text);
                }
            }
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
            progress("설치 완료: " + ready[1] + " (이전 버전 " + oldStamp + " 백업됨)");
            return Path.Combine(launcher.Dir, Launcher.ExeName);
        }

        static string SelfTest(Launcher launcher)
        {
            try
            {
                var info = new ProcessStartInfo(Path.Combine(launcher.Dir, Launcher.ExeName), "--selftest")
                {
                    WorkingDirectory = launcher.Dir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(info))
                {
                    if (!p.WaitForExit(30000))
                    {
                        try
                        {
                            p.Kill();
                            p.WaitForExit(5000);
                        }
                        catch (Exception)
                        {
                        }
                        return "no answer in 30 s";
                    }
                    return p.ExitCode == 0 ? null : "exit code 0x" + p.ExitCode.ToString("X8");
                }
            }
            catch (Exception error)
            {
                return error.Message;
            }
        }

        static void PutBack(Launcher launcher)
        {
            string backup = BackupDir(launcher);
            string kept = Path.Combine(backup, "files");
            string versionFile = Path.Combine(launcher.Dir, "version.txt");
            string[] from = File.ReadAllText(Path.Combine(backup, "from.txt"), Encoding.UTF8).Split('\t');
            Replace(launcher, kept, Relative(kept));
            foreach (string added in File.ReadAllLines(Path.Combine(backup, "added.txt"), Encoding.UTF8))
            {
                try
                {
                    string path = Path.Combine(launcher.Dir, added);
                    if (added.Length > 0 && !Protected(added) && File.Exists(path))
                        File.Delete(path);
                }
                catch (Exception)
                {
                }
            }
            if (from.Length > 1 && from[1] == "file")
                File.WriteAllText(versionFile, from[0], new UTF8Encoding(false));
            else if (File.Exists(versionFile))
                File.Delete(versionFile);
        }

        public static string Rollback(Launcher launcher, Action<string> progress)
        {
            string previous = Previous(launcher);
            if (previous == null)
                throw new InvalidOperationException("되돌릴 이전 버전이 없습니다.");
            if (Game.IsRunning)
                throw new InvalidOperationException("게임이 실행 중입니다. 게임을 닫은 뒤 다시 하세요.");
            progress("이전 버전 " + previous + "으로 되돌리는 중...");
            PutBack(launcher);
            launcher.SetSetting("AutoUpdate", "0");
            try
            {
                Directory.Delete(BackupDir(launcher), true);
                if (Directory.Exists(ReadyDir(launcher)))
                    Directory.Delete(ReadyDir(launcher), true);
            }
            catch (Exception)
            {
            }
            Log(launcher, "이전 버전 " + previous + "으로 되돌림 (자동 업데이트 끔)");
            progress("되돌렸습니다: " + previous);
            return Path.Combine(launcher.Dir, Launcher.ExeName);
        }
    }
}
