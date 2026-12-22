using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace DandyPicker
{
    // Keeping DandyPicker.exe up to date, two ways (the "channel", picked on the main view):
    //   commits:  for an .exe built in a git checkout (build.cmd puts it in the repo folder). New
    //             commits upstream, or a checkout newer than the .exe, are pulled (fast-forward only)
    //             and built as build.cmd does.
    //   releases: the newest GitHub release of Repo, if its version is higher than this .exe's. Its
    //             DandyPicker.exe is downloaded (and checked against the SHA-256 GitHub gives).
    // Nothing changes until the user says so. A running .exe can't be overwritten but can be renamed,
    // so the old one moves aside to DandyPicker.old.exe and is deleted on the next start.

    public class UpdateInfo
    {
        public string Root, Branch, Upstream, Head, Built, Error, Remote;
        public int Behind, Ahead, Dirty;
        public List<string> Changes = new List<string>();   // commits: "abc1234 subject", newest first; releases: note lines

        // releases
        public bool Release;
        public string Tag, ReleaseName, ReleaseUrl, AssetUrl, AssetSha256;
        public Version NewVersion;

        // New commits to pull, the .exe is older than what's checked out, or a newer release.
        public bool Available { get { return Error == null && (Release ? NewVersion != null : Behind > 0 || Stale); } }
        public bool Stale { get { return !Release && Built != null && Head != null && !string.Equals(Built, Head, StringComparison.OrdinalIgnoreCase); } }
        public string Key { get { return Release ? "release@" + Tag : (Upstream ?? "") + "@" + (Behind > 0 ? Remote : Head); } }   // what "Not now" skips
    }

    public static class Updater
    {
        static readonly string Exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DandyPicker.exe");
        static string OldExe { get { return Path.Combine(Path.GetDirectoryName(Exe), "DandyPicker.old.exe"); } }
        public static string LogFile { get { return Path.Combine(Platform.StateDir, "dandypicker-update.log"); } }

        // Where releases come from. DANDYPICKER_RELEASES_URL points tests at another
        // ".../releases/latest" address.
        public const string Repo = "Theo-Erickson/DandyPicker";
        static string LatestUrl { get { return Environment.GetEnvironmentVariable("DANDYPICKER_RELEASES_URL") ?? "https://api.github.com/repos/" + Repo + "/releases/latest"; } }

        // This .exe's version, as three numbers.
        public static Version Version
        {
            get
            {
                var v = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        // The channel to use: what the user picked, else commits for a checkout and releases otherwise.
        public static string Channel(string picked)
        {
            if (!Platform.CanUpdate) return "off";
            if (picked == "off" || picked == "releases") return picked;
            if (picked == "commits" && Root != null) return "commits";
            return Root != null ? "commits" : "releases";
        }

        public static UpdateInfo Check(string channel)
        {
            if (channel == "off") return null;
            return channel == "releases" ? CheckRelease() : Check();
        }

        // The checkout this .exe sits in, or null.
        public static string Root
        {
            get
            {
                string dir = Path.GetDirectoryName(Exe);
                bool ok = Directory.Exists(Path.Combine(dir, ".git")) && File.Exists(Path.Combine(dir, "build.cmd")) &&
                          File.Exists(Path.Combine(dir, "src", "DandyPicker.csproj")) &&
                          string.Equals(Path.GetFileName(Exe), "DandyPicker.exe", StringComparison.OrdinalIgnoreCase);
                return ok ? dir : null;
            }
        }

        // The commit this .exe was built from (the SDK stamps it after the version: 2.0.0+<sha>).
        public static string BuiltCommit
        {
            get
            {
                var v = typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
                int plus = v.IndexOf('+');
                return plus >= 0 && v.Length - plus > 8 ? v.Substring(plus + 1) : null;
            }
        }

        public static void CleanUp()
        {
            try { if (File.Exists(OldExe)) File.Delete(OldExe); } catch { }
        }

        // Fetches and compares. Never changes the checkout. Null when this copy can't update itself.
        public static UpdateInfo Check()
        {
            string root = Root;
            if (root == null) return null;
            var u = new UpdateInfo { Root = root, Built = BuiltCommit };
            try
            {
                u.Branch = Git(root, "rev-parse --abbrev-ref HEAD");
                u.Head = Git(root, "rev-parse HEAD");
                if (u.Branch == "HEAD") throw new InvalidOperationException("The checkout isn't on a branch.");
                var up = RunTool("git", "rev-parse --abbrev-ref @{u}", root, 15000);
                if (up.Item1 != 0) throw new InvalidOperationException("Branch " + u.Branch + " doesn't track a remote branch, so there's nothing to update from.");
                u.Upstream = up.Item2.Trim();
                var fetch = RunTool("git", "fetch --quiet", root, 60000);
                if (fetch.Item1 != 0) throw new InvalidOperationException("Couldn't reach the remote: " + Last(fetch.Item2, 3));
                u.Remote = Git(root, "rev-parse @{u}");
                var counts = Git(root, "rev-list --left-right --count HEAD...@{u}").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                u.Ahead = int.Parse(counts[0]);
                u.Behind = int.Parse(counts[1]);
                string range = u.Behind > 0 ? "HEAD..@{u}" : (u.Stale ? u.Built + "..HEAD" : null);
                if (range != null)
                {
                    var log = RunTool("git", "log --oneline --no-decorate -n 15 " + range, root, 15000);
                    if (log.Item1 == 0) u.Changes = log.Item2.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                }
                u.Dirty = Git(root, "status --porcelain --untracked-files=no").Split('\n').Count(l => l.Trim().Length > 0);
            }
            catch (Exception e) { u.Error = e.Message; }
            return u;
        }

        // ================================================================ releases

        static System.Net.Http.HttpClient Http()
        {
            var h = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd("DandyPicker/" + Version);
            h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return h;
        }

        static Version ParseTag(string tag)
        {
            var m = System.Text.RegularExpressions.Regex.Match(tag ?? "", @"^v?(\d+)\.(\d+)(?:\.(\d+))?$");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
        }

        // The newest release, if it's newer than this .exe. Only asks GitHub; changes nothing.
        public static UpdateInfo CheckRelease()
        {
            var u = new UpdateInfo { Release = true, Root = Root };
            try
            {
                string json;
                using (var h = Http())
                {
                    var r = h.GetAsync(LatestUrl).GetAwaiter().GetResult();
                    if ((int)r.StatusCode == 404) throw new InvalidOperationException("There are no releases yet.");
                    if (!r.IsSuccessStatusCode) throw new InvalidOperationException("GitHub said " + (int)r.StatusCode + " " + r.ReasonPhrase + ".");
                    json = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
                var o = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
                u.Tag = (string)o?["tag_name"];
                u.ReleaseName = (string)o?["name"];
                u.ReleaseUrl = (string)o?["html_url"];
                var v = ParseTag(u.Tag);
                if (v == null) throw new InvalidOperationException("The newest release, " + u.Tag + ", has no version number.");
                foreach (var a in o["assets"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray())
                {
                    if (!string.Equals((string)a?["name"], "DandyPicker.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    u.AssetUrl = (string)a["browser_download_url"];
                    string digest = (string)a["digest"];
                    if (digest != null && digest.StartsWith("sha256:")) u.AssetSha256 = digest.Substring(7);
                }
                if (v <= Version) return u;   // nothing newer
                if (u.AssetUrl == null) throw new InvalidOperationException("Release " + u.Tag + " has no DandyPicker.exe to download.");
                u.NewVersion = v;
                // the release notes' lines, without headings, bullets or the changelog link
                u.Changes = ((string)o["body"] ?? "").Split('\n').Select(l => l.Trim()).Where(l => !l.StartsWith("#"))
                    .Select(l => l.TrimStart('*', '-', ' ').Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("Full Changelog") && !l.StartsWith("*Full Changelog")).Take(15).ToList();
            }
            catch (Exception e) { u.Error = e.Message; }
            return u;
        }

        static void ApplyRelease(UpdateInfo u, Action<string> step, StringBuilder log)
        {
            string fresh = Path.Combine(Path.GetDirectoryName(Exe), "DandyPicker.new.exe");
            step("Downloading DandyPicker " + u.NewVersion + "...");
            log.Append("download ").Append(u.AssetUrl).Append('\n');
            try
            {
                using (var h = Http())
                using (var r = h.GetAsync(u.AssetUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    if (!r.IsSuccessStatusCode) throw new InvalidOperationException("The download failed: " + (int)r.StatusCode + " " + r.ReasonPhrase + ".");
                    using (var src = r.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var dst = File.Create(fresh))
                        src.CopyTo(dst);
                }
                string sha;
                using (var f = File.OpenRead(fresh)) sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).ToLowerInvariant();
                log.Append("sha256 ").Append(sha).Append('\n');
                if (u.AssetSha256 != null && !string.Equals(sha, u.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The download doesn't match the checksum GitHub lists for it, so it wasn't used.");
                var info = FileVersionInfo.GetVersionInfo(fresh);
                if (info.ProductName != "DandyPicker") throw new InvalidOperationException("The download isn't a DandyPicker.exe, so it wasn't used.");
                step("Putting the new version in place...");
                Swap(fresh);
            }
            finally { try { if (File.Exists(fresh)) File.Delete(fresh); } catch { } }
        }

        static void Swap(string newExe)
        {
            CleanUp();
            File.Move(Exe, OldExe);
            try { File.Copy(newExe, Exe); }
            catch
            {
                try { File.Move(OldExe, Exe); } catch { }
                throw;
            }
        }

        // ================================================================ applying

        // Pulls (if behind) and builds, or downloads the release, then swaps the new .exe in. 'step'
        // reports progress. Throws with what went wrong; the full output is in LogFile.
        public static void Apply(UpdateInfo u, Action<string> step)
        {
            var log = new StringBuilder();
            log.Append(DateTime.Now).Append("  updating ").Append(Exe).Append(u.Release ? " to release " + u.Tag : " from " + u.Root).Append('\n');
            try
            {
                if (u.Release) { ApplyRelease(u, step, log); log.Append("done\n\n"); return; }
                if (u.Behind > 0)
                {
                    if (u.Ahead > 0) throw new InvalidOperationException(u.Branch + " has " + u.Ahead + " commit(s) that " + u.Upstream + " doesn't, so it can't simply move forward. Merge or rebase it yourself first.");
                    step("Pulling " + u.Behind + " new commit" + (u.Behind > 1 ? "s" : "") + "...");
                    var pull = RunTool("git", "pull --ff-only", u.Root, 120000);
                    log.Append("$ git pull --ff-only\n").Append(pull.Item2).Append('\n');
                    if (pull.Item1 != 0) throw new InvalidOperationException("git pull didn't work: " + Last(pull.Item2, 4));
                }
                step("Building (this takes a minute)...");
                // as build.cmd does
                var build = RunTool("dotnet", "publish src\\DandyPicker.csproj -c Release -r win-x64 -o dist\\win-x64 -nologo", u.Root, 900000);
                log.Append("$ dotnet publish\n").Append(build.Item2).Append('\n');
                if (build.Item1 != 0) throw new InvalidOperationException("The build failed: " + Last(build.Item2, 6));
                string built = Path.Combine(u.Root, "dist", "win-x64", "DandyPicker.exe");
                if (!File.Exists(built)) throw new InvalidOperationException("The build finished but " + built + " isn't there.");

                step("Putting the new version in place...");
                Swap(built);
                log.Append("done\n\n");
            }
            catch (Exception e)
            {
                log.Append("failed: ").Append(e.Message).Append("\n\n");
                throw;
            }
            finally
            {
                try { File.AppendAllText(LogFile, log.ToString()); } catch { }
            }
        }

        static string Git(string root, string args)
        {
            var r = RunTool("git", args, root, 30000);
            if (r.Item1 != 0) throw new InvalidOperationException("git " + args.Split(' ')[0] + " didn't work: " + Last(r.Item2, 3));
            return r.Item2.Trim();
        }

        static string Last(string text, int lines)
        {
            var l = (text ?? "").Split('\n').Select(x => x.TrimEnd()).Where(x => x.Length > 0).ToList();
            return string.Join("\n", l.Skip(Math.Max(0, l.Count - lines)));
        }

        // Runs a tool with no window and returns its exit code and output (stdout then stderr).
        static Tuple<int, string> RunTool(string exe, string args, string cwd, int timeoutMs)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";   // never sit waiting for a password
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.Environment["DOTNET_NOLOGO"] = "1";
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) { throw new InvalidOperationException("Couldn't run " + exe + " (" + e.Message + "). Is it installed and on PATH?"); }
            using (p)
            {
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new InvalidOperationException(exe + " took too long."); }
                p.WaitForExit();
                return Tuple.Create(p.ExitCode, o.Result + e.Result);
            }
        }
    }
}
