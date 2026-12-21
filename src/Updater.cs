using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace DandyPicker
{
    // Updating a DandyPicker.exe that was built from a git checkout (build.cmd puts it in the repo
    // folder). It checks whether the branch has new commits upstream, or whether the .exe was built
    // from an older commit than the one checked out, and, only when asked, pulls (fast-forward only),
    // builds as build.cmd does, and swaps the new .exe in. A running .exe can't be overwritten but can
    // be renamed, so the old one moves aside to DandyPicker.old.exe and is deleted on the next start.
    // A copy that isn't in a checkout (a download, a dev build) never checks.

    public class UpdateInfo
    {
        public string Root, Branch, Upstream, Head, Built, Error;
        public int Behind, Ahead, Dirty;
        public List<string> Changes = new List<string>();   // "abc1234 subject", newest first

        // New commits to pull, or the .exe is older than what's checked out.
        public bool Available { get { return Error == null && (Behind > 0 || Stale); } }
        public bool Stale { get { return Built != null && Head != null && !string.Equals(Built, Head, StringComparison.OrdinalIgnoreCase); } }
        public string Key { get { return (Upstream ?? "") + "@" + (Behind > 0 ? Remote : Head); } }   // what "Not now" skips
        public string Remote;
    }

    public static class Updater
    {
        static readonly string Exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DandyPicker.exe");
        static string OldExe { get { return Path.Combine(Path.GetDirectoryName(Exe), "DandyPicker.old.exe"); } }
        public static string LogFile { get { return Path.Combine(AppContext.BaseDirectory, "dandypicker-update.log"); } }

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

        // Pulls (if behind), builds, and swaps the new .exe in. 'step' reports progress. Throws with
        // what went wrong; the full output is in LogFile.
        public static void Apply(UpdateInfo u, Action<string> step)
        {
            var log = new StringBuilder();
            log.Append(DateTime.Now).Append("  updating ").Append(u.Root).Append('\n');
            try
            {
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
                CleanUp();
                File.Move(Exe, OldExe);
                try { File.Copy(built, Exe); }
                catch
                {
                    try { File.Move(OldExe, Exe); } catch { }
                    throw;
                }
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
