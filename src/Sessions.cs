using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DandyPicker
{
    // Claude Code sessions across profiles: reading them, sharing one into another profile's
    // sidebar, linked folders that sync by hand, and handoff notes. No UI here (SessionsView.cs).
    //
    // Every profile reads transcripts from the same ~/.claude/projects folder; only the small
    // session record that puts a chat in a sidebar is per account. So sharing a chat means writing
    // a record into the other profile's session folder. That's only done while that profile is
    // closed (Claude reads the list at start and could overwrite it), and anything changed or
    // removed is backed up to ~/.claude/session-share/backups first. Transcripts are never changed.

    public class SessionProfile
    {
        public string Name, DataDir, Root, SessionsDir, Account, Scope, Config;
    }

    public class AppRecord
    {
        public string Profile, Account, Title, AppSessionId, File, Cwd, Parent;
        public bool Archived;
        public long LastActivityAt;
    }

    public class SessionInfo
    {
        public string Id, Path, Project, Title = "", Cwd = "", Branch = "", First = "", Created = "", Entry = "";
        public string AppId;   // the sidebar session it belongs to, if any
        public long Size;
        public DateTime Modified;
        public List<string> Profiles = new List<string>();
        public bool Archived, Shared;
    }

    public class ChatItem
    {
        public string Role, Ts, Text, Result = "";
    }

    public class SessionDetail
    {
        public SessionInfo Meta;
        public List<AppRecord> Records = new List<AppRecord>();
        public List<ChatItem> Items = new List<ChatItem>();
        public int Prompts, Replies, Tools;
        public SortedDictionary<string, Dictionary<string, int>> Files = new SortedDictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Models = new Dictionary<string, int>();
        public string First = "", Last = "", AppSessionId;
        public List<string> Added = new List<string>(), OpenIn = new List<string>();
    }

    public class Handoff
    {
        public string File, Prompt, Cwd, Markdown;
    }

    public class PlanItem
    {
        public string AppSessionId, Title, Profile, From, Why, NestUnder, NestTitle, Group;
        public bool Create;
        public PlanItem With(string why) { var c = (PlanItem)MemberwiseClone(); c.Why = why; return c; }
    }

    // A chat in two or more sidebars whose copies have drifted apart.
    public class SyncStatus
    {
        public string AppSessionId, Title, From;
        public List<string> Behind = new List<string>(), Waiting = new List<string>();   // Waiting: behind, but open
        public bool Auto, OneWay;   // OneWay: only From's changes go out
    }

    // Which way a chat syncs: from Source only, or (null) whichever copy was used last.
    public class SyncRule
    {
        public string Source, Folder;   // Folder: the linked folder that says so, or null when it's the chat's own setting
        public string Own;              // the chat's own setting: a profile, "*" for both ways, or null to follow its folder
    }

    public class LinkInfo
    {
        public string Folder, Created, LastSync;
        public string From;   // one way: only this profile's chats and changes go out; null: both ways
        public List<string> Profiles = new List<string>();
    }

    public class LinkPlan
    {
        public string Folder;
        public List<string> Profiles = new List<string>(), Running = new List<string>();
        public List<PlanItem> Add = new List<PlanItem>(), Update = new List<PlanItem>(), Renest = new List<PlanItem>(),
            Group = new List<PlanItem>(), Skipped = new List<PlanItem>();
        public int InStep;
        public int Changes { get { return Add.Count + Update.Count + Renest.Count + Group.Count; } }
    }

    public class LinkResult
    {
        public List<PlanItem> Added = new List<PlanItem>(), Updated = new List<PlanItem>(), Renested = new List<PlanItem>(),
            Grouped = new List<PlanItem>(), Failed = new List<PlanItem>(), Skipped = new List<PlanItem>();
        public List<string> GroupsMade = new List<string>();
    }

    public static class Sessions
    {
        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string ProjectsDir = Environment.GetEnvironmentVariable("DANDYPICKER_PROJECTS_DIR") ?? Path.Combine(Home, ".claude", "projects");
        public static readonly string HandoffsDir = Environment.GetEnvironmentVariable("DANDYPICKER_HANDOFFS_DIR") ?? Path.Combine(Home, ".claude", "handoffs");
        // DANDYPICKER_SHARE_DIR and DANDYPICKER_PROJECTS_DIR point tests at throwaway folders instead.
        public static readonly string ShareDir = Environment.GetEnvironmentVariable("DANDYPICKER_SHARE_DIR") ?? Path.Combine(Home, ".claude", "session-share");
        static string Registry { get { return Path.Combine(ShareDir, "registry.json"); } }
        static string LinksFile { get { return Path.Combine(ShareDir, "links.json"); } }
        static string Backups { get { return Path.Combine(ShareDir, "backups"); } }
        static string CacheFile { get { return Path.Combine(ShareDir, "app-index.json"); } }
        static string DirectionFile { get { return Path.Combine(ShareDir, "sync-direction.json"); } }
        static string AutoFile { get { return Path.Combine(ShareDir, "auto-sync.json"); } }
        static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        const int HeadLines = 300;
        const long TailBytes = 400_000;

        // Only these record fields are copied to another profile. Anything tied to the old account
        // (connectors, Remote Control, environments, linked sessions, artifacts) and anything that
        // grants trust or permissions (permission modes, folder trust) is left for that profile to set.
        static readonly string[] CopyFields =
        {
            "recordKind", "sessionId", "cliSessionId", "priorCliSessionIds", "priorCliSessionLeftAt",
            "lastAssistantCliSessionId", "lastAssistantUuid", "cliSessionIdsLeftSinceAnswer",
            "cwd", "originCwd", "gitAnchors", "gitAnchorsLookupOnly", "gitAnchorsFolderRealpath", "folderPlace",
            "createdAt", "lastActivityAt", "lastTurnEdgeAt", "lastFocusedAt", "indexedAt", "latestUserFrameAt",
            "model", "effort", "sessionSettings", "title", "titleSource", "titleSetAtMs", "titleTurn",
            "previousTitles", "completedTurns", "postTurnSummary", "postTurnSummaryFor", "lastTurnReport",
            "turnWrapUp", "branch", "sourceBranch", "worktreePath", "worktreeName", "workedBranches",
            "writtenBranches", "writtenRepositories", "shellFolders", "startAddedFolders",
            "requestedAdditionalFolders", "transcriptModelStates", "rewindEdges",
        };

        // What changes as a session is used; Sync keeps the copies in step on these.
        static readonly string[] SyncFields =
        {
            "cliSessionId", "priorCliSessionIds", "priorCliSessionLeftAt", "lastAssistantCliSessionId",
            "lastAssistantUuid", "cliSessionIdsLeftSinceAnswer", "lastActivityAt", "lastTurnEdgeAt",
            "latestUserFrameAt", "completedTurns", "postTurnSummary", "postTurnSummaryFor", "lastTurnReport",
            "turnWrapUp", "title", "titleSource", "titleSetAtMs", "titleTurn", "previousTitles",
            "transcriptModelStates", "rewindEdges", "model", "effort", "branch", "workedBranches",
            "writtenBranches", "writtenRepositories",
        };

        static readonly JsonSerializerOptions Pretty = new JsonSerializerOptions
        {
            WriteIndented = true,
            NewLine = "\n",   // as Claude writes its files, so its settings file round-trips byte for byte
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        static readonly object Gate = new object();
        internal static readonly object WriteGate = new object();   // one sync or record change at a time (auto-sync runs in the background)

        // ================================================================ profiles

        // Each DandyPicker profile, with the folder Claude really uses for it. Claude is an MSIX
        // app, so Windows may keep a profile's files in the package's private AppData instead.
        public static List<SessionProfile> LoadProfiles()
        {
            var packages = new List<string>();
            try
            {
                foreach (var pk in Directory.GetDirectories(Path.Combine(LocalAppData, "Packages"), "Claude_*"))
                {
                    var roaming = Path.Combine(pk, "LocalCache", "Roaming");
                    if (Directory.Exists(roaming)) packages.Add(roaming);
                }
            }
            catch { }

            var list = new List<SessionProfile>();
            foreach (var p in DandyPicker.Profiles.Load())
            {
                string dataDir = Path.GetFullPath(DandyPicker.Profiles.DataDirOf(p)).TrimEnd('\\');
                string root = dataDir;
                foreach (var pk in packages)
                {
                    var cand = Path.Combine(pk, Path.GetFileName(dataDir));
                    if (HasRecords(cand)) { root = cand; break; }
                }
                // The signed-in account's folder: the one written most recently.
                string sessionsDir = null;
                DateTime newest = DateTime.MinValue;
                foreach (var d in SubDirs(Path.Combine(root, "claude-code-sessions"), 2))
                {
                    foreach (var f in SafeFiles(d, "local_*.json"))
                    {
                        var t = File.GetLastWriteTimeUtc(f);
                        if (t > newest) { newest = t; sessionsDir = d; }
                    }
                }
                string scope = "", account = "";
                if (sessionsDir != null)
                {
                    var parts = sessionsDir.TrimEnd('\\').Split('\\');
                    account = parts[parts.Length - 2];
                    scope = account + "/" + parts[parts.Length - 1];   // how Claude keys this account's sidebar groups
                    account = account.Substring(0, Math.Min(8, account.Length));
                }
                list.Add(new SessionProfile
                {
                    Name = p.name, DataDir = dataDir, Root = root, SessionsDir = sessionsDir,
                    Account = account, Scope = scope, Config = Path.Combine(root, "claude_desktop_config.json"),
                });
            }
            return list;
        }

        static bool HasRecords(string root)
        {
            return SubDirs(Path.Combine(root, "claude-code-sessions"), 2).Any(d => SafeFiles(d, "local_*.json").Any());
        }

        // Folders exactly 'depth' levels below 'dir'.
        internal static IEnumerable<string> SubDirs(string dir, int depth)
        {
            if (!Directory.Exists(dir)) return Enumerable.Empty<string>();
            IEnumerable<string> level = new[] { dir };
            for (int i = 0; i < depth; i++)
                level = level.SelectMany(d => { try { return Directory.GetDirectories(d); } catch { return new string[0]; } }).ToList();
            return level;
        }

        internal static IEnumerable<string> SafeFiles(string dir, string pattern)
        {
            try { return Directory.GetFiles(dir, pattern); } catch { return new string[0]; }
        }

        public static SessionProfile Profile(string name)
        {
            var p = LoadProfiles().FirstOrDefault(x => x.Name == name);
            if (p == null) throw new InvalidOperationException("There's no profile called " + name + ".");
            return p;
        }

        // ================================================================ running profiles and open sessions

        public class Running
        {
            public HashSet<string> Profiles = new HashSet<string>();
            public Dictionary<string, string> Open = new Dictionary<string, string>();   // transcript id -> profile
        }

        static Running running;
        static DateTime runningAt;

        public static Running RunningState(bool fresh = false)
        {
            lock (Gate)
            {
                if (!fresh && running != null && (DateTime.UtcNow - runningAt).TotalSeconds < 5) return running;
            }
            var profiles = LoadProfiles();
            var byBase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in profiles) byBase[Path.GetFileName(p.DataDir)] = p.Name;
            var r = new Running();
            foreach (var dir in DandyPicker.Profiles.RunningDirs())
            {
                var p = profiles.FirstOrDefault(x => string.Equals(x.DataDir, Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                if (p != null) r.Profiles.Add(p.Name);
            }
            // Each open chat runs a Claude Code process that resumes (or starts) its transcript.
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE Name='claude.exe'"))
                {
                    foreach (ManagementObject pr in q.Get())
                    {
                        string cmd = pr["CommandLine"] as string;
                        if (string.IsNullOrEmpty(cmd) || cmd.Contains("--type=")) continue;
                        var id = Regex.Match(cmd, "--(?:resume|session-id)[= ]\"?([0-9a-f-]{36})");
                        if (!id.Success) continue;
                        var exe = Regex.Match(cmd, @"Roaming[\\/]([^\\/]+)[\\/]claude-code[\\/]", RegexOptions.IgnoreCase);
                        string prof;
                        r.Open[id.Groups[1].Value] = exe.Success && byBase.TryGetValue(exe.Groups[1].Value, out prof) ? prof : "?";
                    }
                }
            }
            catch { }
            lock (Gate) { running = r; runningAt = DateTime.UtcNow; }
            return r;
        }

        internal static void RequireClosed(string profile)
        {
            if (RunningState(true).Profiles.Contains(profile))
                throw new InvalidOperationException("Close the " + profile + " profile first (quit Claude in that window), then try again. " +
                    "Claude only reads its session list when it starts, and could overwrite the change.");
        }

        // ================================================================ on-disk index
        // Reading hundreds of transcripts and records from a cold disk is slow, so what was learned
        // about each file is kept, keyed by its modified time and size; only changed files are re-read.

        static JsonObject cache;
        static bool cacheDirty;

        static JsonObject Cache()
        {
            if (cache == null)
            {
                try { cache = JsonNode.Parse(File.ReadAllText(CacheFile)) as JsonObject; } catch { }
                if (cache == null) cache = new JsonObject();
            }
            return cache;
        }

        internal static string Stamp(string path)
        {
            var fi = new FileInfo(path);
            return fi.LastWriteTimeUtc.Ticks + ":" + fi.Length;
        }

        static JsonObject CacheGet(string kind, string path, string stamp)
        {
            lock (Gate)
            {
                var hit = Cache()[kind + "|" + path] as JsonObject;
                return hit != null && (string)hit["stamp"] == stamp ? hit["value"] as JsonObject : null;
            }
        }

        static void CachePut(string kind, string path, string stamp, JsonObject value)
        {
            lock (Gate)
            {
                Cache()[kind + "|" + path] = new JsonObject { ["stamp"] = stamp, ["value"] = value.DeepClone() };
                cacheDirty = true;
            }
        }

        static void CacheSave()
        {
            lock (Gate)
            {
                if (!cacheDirty) return;
                foreach (var key in Cache().Select(kv => kv.Key).ToList())
                    if (!File.Exists(key.Substring(key.IndexOf('|') + 1))) Cache().Remove(key);
                try { WriteJson(CacheFile, Cache(), false); cacheDirty = false; } catch { }
            }
        }

        // ================================================================ session records (the sidebars)

        static Dictionary<string, List<AppRecord>> byCli, byApp;
        static DateTime recordsAt;

        public static void Invalidate() { lock (Gate) { recordsAt = DateTime.MinValue; } }

        // transcript id -> the sidebar records pointing at it (in any profile).
        public static Dictionary<string, List<AppRecord>> Records()
        {
            lock (Gate) { if (byCli != null && (DateTime.UtcNow - recordsAt).TotalSeconds < 60) return byCli; }
            var cli = new Dictionary<string, List<AppRecord>>();
            var app = new Dictionary<string, List<AppRecord>>();
            foreach (var prof in LoadProfiles())
            {
                foreach (var dir in SubDirs(Path.Combine(prof.Root, "claude-code-sessions"), 2))
                {
                    foreach (var f in SafeFiles(dir, "local_*.json"))
                    {
                        JsonObject r;
                        try
                        {
                            string stamp = Stamp(f);
                            r = CacheGet("rec", f, stamp);
                            if (r == null || r["parent"] == null && !r.ContainsKey("parent"))
                            {
                                var full = ReadJson(f) as JsonObject;
                                if (full == null) continue;
                                r = new JsonObject();
                                foreach (var k in new[] { "title", "isArchived", "sessionId", "lastActivityAt", "cliSessionId", "priorCliSessionIds", "cwd" })
                                    r[k] = full[k]?.DeepClone();
                                r["parent"] = SidebarParent(full);
                                CachePut("rec", f, stamp, r);
                            }
                        }
                        catch { continue; }
                        var parts = f.Split('\\');
                        var rec = new AppRecord
                        {
                            Profile = prof.Name,
                            Account = parts[parts.Length - 3].Substring(0, Math.Min(8, parts[parts.Length - 3].Length)),
                            Title = Str(r["title"]),
                            Archived = Bool(r["isArchived"]),
                            AppSessionId = Str(r["sessionId"]),
                            File = f,
                            LastActivityAt = Long(r["lastActivityAt"]),
                            Cwd = Str(r["cwd"]),
                            Parent = Str(r["parent"], null),
                        };
                        if (rec.AppSessionId.Length == 0) continue;
                        Add(app, rec.AppSessionId, rec);
                        Add(cli, Str(r["cliSessionId"]), rec);
                        if (r["priorCliSessionIds"] is JsonArray prior)
                            foreach (var id in prior) Add(cli, Str(id), rec);
                    }
                }
            }
            CacheSave();
            lock (Gate) { byCli = cli; byApp = app; recordsAt = DateTime.UtcNow; }
            return cli;
        }

        static Dictionary<string, List<AppRecord>> ByApp() { Records(); lock (Gate) { return byApp; } }

        public static List<AppRecord> CopiesOf(string appSessionId)
        {
            List<AppRecord> l;
            return ByApp().TryGetValue(appSessionId ?? "", out l) ? l.ToList() : new List<AppRecord>();
        }

        static void Add(Dictionary<string, List<AppRecord>> d, string key, AppRecord r)
        {
            if (string.IsNullOrEmpty(key)) return;
            List<AppRecord> l;
            if (!d.TryGetValue(key, out l)) d[key] = l = new List<AppRecord>();
            l.Add(r);
        }

        // The session a record is nested under in the sidebar, the way Claude works it out:
        // a parent you set by moving it, else the one it was forked from, else the one that started it.
        static string SidebarParent(JsonObject rec)
        {
            var display = Str(rec["displayParentSessionId"]);
            if (display.Length > 0) return display;
            if (Bool(rec["lineageDetached"])) return null;
            var forked = Str(rec["forkedFromSessionId"]);
            if (forked.Length > 0) return forked;
            var spawned = Str((rec["spawnedFrom"] as JsonObject)?["sessionId"]);
            return spawned.Length > 0 ? spawned : null;
        }

        // ================================================================ transcripts

        static string TextOf(JsonNode content)
        {
            if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            if (content is JsonArray a)
                return string.Join("\n", a.OfType<JsonObject>().Where(b => Str(b["type"]) == "text").Select(b => Str(b["text"])));
            return "";
        }

        static bool IsRealPrompt(JsonObject o)
        {
            if (Str(o["type"]) != "user" || Bool(o["isMeta"]) || Bool(o["isSidechain"])) return false;
            var t = TextOf((o["message"] as JsonObject)?["content"]).Trim();
            return t.Length > 0 && !t.StartsWith("<");
        }

        static readonly Dictionary<string, Tuple<string, SessionInfo>> scans = new Dictionary<string, Tuple<string, SessionInfo>>();

        // Fast metadata from a transcript's first lines and last few hundred KB.
        public static SessionInfo Scan(string path)
        {
            string stamp = Stamp(path);
            lock (Gate)
            {
                Tuple<string, SessionInfo> hit;
                if (scans.TryGetValue(path, out hit) && hit.Item1 == stamp) return hit.Item2;
            }
            var info = new SessionInfo();
            var disk = CacheGet("scan", path, stamp);
            if (disk != null)
            {
                info.Title = Str(disk["title"]); info.Cwd = Str(disk["cwd"]); info.Branch = Str(disk["branch"]);
                info.First = Str(disk["first"]); info.Created = Str(disk["created"]); info.Entry = Str(disk["entry"]);
            }
            else
            {
                ScanFile(path, info, false);
                CachePut("scan", path, stamp, new JsonObject
                {
                    ["title"] = info.Title, ["cwd"] = info.Cwd, ["branch"] = info.Branch,
                    ["first"] = info.First, ["created"] = info.Created, ["entry"] = info.Entry,
                });
            }
            var fi = new FileInfo(path);
            info.Id = Path.GetFileNameWithoutExtension(path);
            info.Path = path;
            info.Project = Path.GetFileName(Path.GetDirectoryName(path));
            info.Size = fi.Length;
            info.Modified = fi.LastWriteTime;
            lock (Gate) { scans[path] = Tuple.Create(stamp, info); }
            return info;
        }

        // Reads a transcript's head and tail into 'info'. 'full' parses every line (the slow way;
        // kept so a test can check the fast path gives the same answers).
        public static void ScanFile(string path, SessionInfo info, bool full)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var sr = new StreamReader(fs, Encoding.UTF8);
                for (int i = 0; i < HeadLines; i++)
                {
                    var line = sr.ReadLine();
                    if (line == null) break;
                    Absorb(info, line, true, full);
                }
                if (fs.Length > TailBytes) { fs.Seek(fs.Length - TailBytes, SeekOrigin.Begin); sr = new StreamReader(fs, Encoding.UTF8); sr.ReadLine(); }
                else { fs.Seek(0, SeekOrigin.Begin); sr = new StreamReader(fs, Encoding.UTF8); }
                var tail = new List<string>();
                string l;
                while ((l = sr.ReadLine()) != null) { Absorb(info, l, false, full); if (!full) tail.Add(l); }
                if (full) return;
                // The branch is the last entry's own: parse from the end until one has it.
                for (int i = tail.Count - 1, n = 0; i >= 0 && n < 200; i--)
                {
                    if (tail[i].IndexOf("\"gitBranch\":\"", StringComparison.Ordinal) < 0) continue;
                    n++;
                    try
                    {
                        var b = Str((JsonNode.Parse(tail[i]) as JsonObject)?["gitBranch"]);
                        if (b.Length > 0) { info.Branch = b; break; }
                    }
                    catch { }
                }
            }
        }

        static readonly Regex CwdRx = new Regex("\"cwd\":\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);

        static string Unescape(string s)
        {
            try { return JsonSerializer.Deserialize<string>("\"" + s + "\""); } catch { return s; }
        }

        // Most lines are big messages and tool output that the list doesn't need, so a line is only
        // parsed in full when it can hold a title, a move, the first prompt, or (until they're known)
        // the start time and entry point. Otherwise the folder is picked out of the
        // entry's own fields, which come before its first nested value (the message), so text
        // quoted inside a message can't be mistaken for them.
        static void Absorb(SessionInfo info, string line, bool head, bool full)
        {
            bool marker = line.Contains("\"custom-title\"") || line.Contains("\"ai-title\"") || line.Contains("\"type\":\"summary\"") || line.Contains("\"relocated\"");
            bool needHead = head && (info.Created.Length == 0 || info.Entry.Length == 0 || (info.First.Length == 0 && line.Contains("\"type\":\"user\"")));
            if (!marker && !needHead && !full)
            {
                int nest = line.IndexOf("\":{", StringComparison.Ordinal);
                int arr = line.IndexOf("\":[", StringComparison.Ordinal);
                if (nest < 0 || (arr >= 0 && arr < nest)) nest = arr;
                string own = nest > 0 ? line.Substring(0, nest) : line;
                if (info.Cwd.Length == 0) { var m = CwdRx.Match(own); if (m.Success) info.Cwd = Unescape(m.Groups[1].Value); }
                return;
            }
            JsonObject o;
            try { o = JsonNode.Parse(line) as JsonObject; } catch { return; }
            if (o == null) return;
            string t = Str(o["type"]);
            if (t == "custom-title" && Str(o["customTitle"]).Length > 0) info.Title = Str(o["customTitle"]);
            else if ((t == "ai-title" || t == "summary") && info.Title.Length == 0) info.Title = Str(o["aiTitle"]).Length > 0 ? Str(o["aiTitle"]) : Str(o["summary"]);
            else if (t == "relocated" && Str(o["relocatedCwd"]).Length > 0) info.Cwd = Str(o["relocatedCwd"]);
            if (Str(o["cwd"]).Length > 0 && info.Cwd.Length == 0) info.Cwd = Str(o["cwd"]);
            if (Str(o["gitBranch"]).Length > 0) info.Branch = Str(o["gitBranch"]);
            if (!head) return;
            var ts = Str(o["timestamp"]);
            if (ts.Length > 0 && info.Created.Length == 0) info.Created = Cut(ts, 16, "");
            if (Str(o["entrypoint"]).Length > 0 && info.Entry.Length == 0) info.Entry = Str(o["entrypoint"]);
            if (info.First.Length == 0 && IsRealPrompt(o)) info.First = Cut(TextOf(o["message"]["content"]).Trim(), 300);
        }

        // Every transcript on this PC, newest first, with the profiles whose sidebar shows it.
        public static List<SessionInfo> List()
        {
            var recs = Records();
            var outList = new List<SessionInfo>();
            var paths = SafeDirs(ProjectsDir).SelectMany(d => SafeFiles(d, "*.jsonl")).ToList();
            var scanned = new SessionInfo[paths.Count];
            // several at once: the first run is mostly waiting on the disk
            System.Threading.Tasks.Parallel.For(0, paths.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 6 },
                i => { try { scanned[i] = Scan(paths[i]); } catch { } });
            foreach (var s in scanned)
            {
                if (s == null) continue;
                List<AppRecord> r;
                recs.TryGetValue(s.Id, out r);
                r = r ?? new List<AppRecord>();
                s.Profiles = r.Select(x => x.Profile).Distinct().OrderBy(x => x).ToList();
                s.AppId = r.Select(x => x.AppSessionId).FirstOrDefault();
                if (s.Title.Length == 0)
                    s.Title = r.Select(x => x.Title).FirstOrDefault(x => x.Length > 0) ?? (s.First.Length > 0 ? Cut(s.First, 70) : "(untitled)");
                s.Archived = r.Count > 0 && r.All(x => x.Archived);
                s.Shared = s.Profiles.Count > 1;
                outList.Add(s);
            }
            CacheSave();
            return outList.OrderByDescending(s => s.Modified).ToList();
        }

        static IEnumerable<string> SafeDirs(string dir)
        {
            try { return Directory.GetDirectories(dir); } catch { return new string[0]; }
        }

        static string ToolLabel(JsonObject b)
        {
            var input = b["input"] as JsonObject;
            if (input != null)
                foreach (var k in new[] { "file_path", "command", "pattern", "url", "description", "prompt", "query" })
                {
                    var v = Str(input[k]);
                    if (v.Length > 0) return Str(b["name"]) + ": " + Cut(v.Split('\n')[0], 160);
                }
            return Str(b["name"], "tool");
        }

        // A transcript in full: the conversation, counts, files changed, models.
        public static SessionDetail Read(string path)
        {
            var d = new SessionDetail();
            var pending = new Dictionary<string, ChatItem>();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    JsonObject o;
                    try { o = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                    if (o == null) continue;
                    string t = Str(o["type"]);
                    if ((t != "user" && t != "assistant") || Bool(o["isSidechain"])) continue;
                    string ts = Cut(Str(o["timestamp"]), 16, "");
                    if (d.First.Length == 0) d.First = ts;
                    if (ts.Length > 0) d.Last = ts;
                    var msg = o["message"] as JsonObject;
                    var content = msg?["content"];
                    if (t == "user")
                    {
                        if (IsRealPrompt(o))
                        {
                            d.Prompts++;
                            d.Items.Add(new ChatItem { Role = "user", Ts = ts, Text = TextOf(content).Trim() });
                        }
                        else if (content is JsonArray blocks)
                        {
                            foreach (var b in blocks.OfType<JsonObject>())
                            {
                                ChatItem it;
                                if (Str(b["type"]) == "tool_result" && pending.TryGetValue(Str(b["tool_use_id"]), out it))
                                {
                                    var res = b["content"];
                                    it.Result = Cut(res is JsonArray ? TextOf(res) : Str(res), 800);
                                    pending.Remove(Str(b["tool_use_id"]));
                                }
                            }
                        }
                        continue;
                    }
                    var model = Str(msg?["model"]);
                    if (model.Length > 0) { int n; d.Models.TryGetValue(model, out n); d.Models[model] = n + 1; }
                    if (!(content is JsonArray parts)) continue;
                    foreach (var b in parts.OfType<JsonObject>())
                    {
                        string bt = Str(b["type"]);
                        if (bt == "text" && Str(b["text"]).Trim().Length > 0)
                        {
                            d.Replies++;
                            d.Items.Add(new ChatItem { Role = "assistant", Ts = ts, Text = Str(b["text"]).Trim() });
                        }
                        else if (bt == "tool_use")
                        {
                            d.Tools++;
                            var it = new ChatItem { Role = "tool", Ts = ts, Text = ToolLabel(b) };
                            pending[Str(b["id"])] = it;
                            d.Items.Add(it);
                            string name = Str(b["name"]);
                            string fp = Str((b["input"] as JsonObject)?["file_path"]);
                            bool scratch = fp.Replace('/', '\\').IndexOf(@"\temp\claude\", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (fp.Length > 0 && !scratch && (name == "Edit" || name == "Write" || name == "MultiEdit" || name == "NotebookEdit"))
                            {
                                Dictionary<string, int> ops;
                                if (!d.Files.TryGetValue(fp, out ops)) d.Files[fp] = ops = new Dictionary<string, int>();
                                int n; ops.TryGetValue(name, out n); ops[name] = n + 1;
                            }
                        }
                    }
                }
            }
            d.Meta = Scan(path);
            List<AppRecord> recs;
            Records().TryGetValue(d.Meta.Id, out recs);
            d.Records = recs ?? new List<AppRecord>();
            if (d.Meta.Title.Length == 0)
                d.Meta.Title = d.Records.Select(x => x.Title).FirstOrDefault(x => x.Length > 0) ?? (d.Meta.First.Length > 0 ? Cut(d.Meta.First, 70) : "(untitled)");
            d.AppSessionId = d.Records.Count > 0 ? d.Records[0].AppSessionId : null;
            if (d.AppSessionId != null)
            {
                var reg = ReadJson(Registry) as JsonObject;
                if (reg?[d.AppSessionId]?["added"] is JsonArray added) d.Added = added.Select(x => Str(x)).ToList();
                var chain = new HashSet<string> { d.Meta.Id };
                foreach (var c in CopiesOf(d.AppSessionId))
                {
                    var r = ReadJson(c.File) as JsonObject;
                    if (r == null) continue;
                    chain.Add(Str(r["cliSessionId"]));
                    if (r["priorCliSessionIds"] is JsonArray prior) foreach (var id in prior) chain.Add(Str(id));
                }
                var open = RunningState().Open;
                d.OpenIn = chain.Where(open.ContainsKey).Select(id => open[id]).Distinct().OrderBy(x => x).ToList();
            }
            return d;
        }

        // ================================================================ handoff notes

        public static string BuildHandoff(SessionDetail s)
        {
            var m = s.Meta;
            var from = s.Records.Select(r => r.Profile + " (account " + r.Account + ")").Distinct().OrderBy(x => x).ToList();
            var sb = new StringBuilder();
            sb.Append("# Handoff: ").Append(m.Title).Append("\n\n");
            sb.Append("- **Carried over from:** ").Append(from.Count > 0 ? string.Join(", ", from) : "unknown (no app record found)").Append('\n');
            sb.Append("- **Session id:** ").Append(m.Id).Append('\n');
            sb.Append("- **Project folder:** ").Append(m.Cwd.Length > 0 ? m.Cwd : "?").Append(m.Branch.Length > 0 ? " (branch `" + m.Branch + "`)" : "").Append('\n');
            sb.Append("- **Active:** ").Append(s.First.Replace("T", " ")).Append(" to ").Append(s.Last.Replace("T", " ")).Append(" (UTC)\n");
            sb.Append("- **Model(s):** ").Append(s.Models.Count > 0 ? string.Join(", ", s.Models.Keys) : "?").Append('\n');
            sb.Append("- **Full transcript:** `").Append(m.Path).Append("`\n");
            sb.Append("- **Size:** ").Append(s.Prompts).Append(" prompts, ").Append(s.Replies).Append(" replies, ").Append(s.Tools).Append(" tool calls\n");
            sb.Append("\n## What was asked, in order\n\n");
            int n = 0;
            foreach (var p in s.Items.Where(i => i.Role == "user"))
                sb.Append(++n).Append(". *(").Append(p.Ts).Append(")* ").Append(Cut(p.Text, 1500).Replace("\n", "\n   ")).Append('\n');
            if (s.Files.Count > 0)
            {
                sb.Append("\n## Files changed\n\n");
                foreach (var kv in s.Files)
                    sb.Append("- `").Append(kv.Key).Append("` (").Append(string.Join(", ", kv.Value.Select(o => o.Key + " x" + o.Value))).Append(")\n");
            }
            var replies = s.Items.Where(i => i.Role == "assistant").ToList();
            if (replies.Count > 0)
            {
                sb.Append("\n## Where it ended (last reply)\n\n").Append(Cut(replies[replies.Count - 1].Text, 6000)).Append('\n');
                var earlier = replies.Skip(Math.Max(0, replies.Count - 4)).Take(Math.Min(3, replies.Count - 1)).ToList();
                if (earlier.Count > 0)
                {
                    sb.Append("\n## Replies just before that\n\n");
                    foreach (var r in earlier) sb.Append("*(").Append(r.Ts).Append(")*\n\n").Append(Cut(r.Text, 1800)).Append("\n\n---\n\n");
                }
            }
            return sb.ToString().TrimEnd() + "\n";
        }

        // A written summary from `claude -p`, using the Claude Code CLI's own sign-in.
        internal static string AiSummary(string digest, string what = "Claude Code session")
        {
            string instr = "Below is a digest of a " + what + ". Write a handoff summary for a new one that " +
                "will continue this work: the goal, what was decided, what was built or changed, where it stopped, open " +
                "questions, and the concrete next steps. Use short headed sections, under 400 words. Output only the summary.";
            Directory.CreateDirectory(HandoffsDir);
            var psi = new ProcessStartInfo("claude.cmd")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = HandoffsDir,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(instr);
            psi.ArgumentList.Add("--model"); psi.ArgumentList.Add("haiku");
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) { throw new InvalidOperationException("Couldn't start the Claude Code CLI (claude): " + e.Message); }
            using (p)
            {
                p.StandardInput.Write(Cut(digest, 150_000));
                p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync();
                var output = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(300_000)) { try { p.Kill(true); } catch { } throw new InvalidOperationException("claude -p took longer than 5 minutes."); }
                string o = output.Result.Trim();
                if (p.ExitCode != 0 || o.Length == 0) throw new InvalidOperationException(Cut((err.Result + " " + o).Trim(), 500));
                return o;
            }
        }

        public static Handoff MakeHandoff(string path, bool ai)
        {
            var s = Read(SafeTranscript(path));
            string body = BuildHandoff(s);
            if (ai)
            {
                string summary = AiSummary(body);
                int at = body.IndexOf("\n## What was asked", StringComparison.Ordinal);
                body = body.Substring(0, at) + "\n## Summary\n\n" + summary + "\n" + body.Substring(at);
            }
            Directory.CreateDirectory(HandoffsDir);
            string file = Path.Combine(HandoffsDir, Slug(s.Meta.Title) + "-" + s.Meta.Id.Substring(0, 8) + ".md");
            File.WriteAllText(file, body, new UTF8Encoding(false));
            return new Handoff
            {
                File = file, Cwd = s.Meta.Cwd, Markdown = body,
                Prompt = "I'm continuing a session I started on my other Claude account: \"" + s.Meta.Title + "\". " +
                         "Read the handoff at `" + file + "` first. The full transcript is at `" + path + "`; it is a large JSONL file, " +
                         "so search it for details rather than reading it whole. Then tell me briefly where we left off and what the next step is.",
            };
        }

        internal static string Slug(string s)
        {
            var slug = Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            return slug.Length == 0 ? "session" : Cut(slug, 50, "");
        }

        static string SafeTranscript(string p)
        {
            var full = Path.GetFullPath(p ?? "");
            if (!full.StartsWith(Path.GetFullPath(ProjectsDir) + "\\", StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".jsonl") || !File.Exists(full))
                throw new InvalidOperationException("That isn't a session transcript.");
            return full;
        }

        // ================================================================ sharing between profiles

        static JsonObject Sanitize(JsonObject rec)
        {
            var o = new JsonObject();
            foreach (var k in CopyFields) if (rec.ContainsKey(k)) o[k] = rec[k]?.DeepClone();
            o["isArchived"] = false;
            if (o["gitAnchors"] is JsonArray anchors)   // folder trust belongs to each profile
                foreach (var a in anchors.OfType<JsonObject>()) a.Remove("trustedAt");
            return o;
        }

        // Nearest ancestor that is (or is about to be) in this profile's sidebar, or null for the
        // top level. Only the nesting is carried over, not the fork/spawn links, so a copy never
        // sends notes to other sessions.
        public static string NestParent(string appSessionId, string profile, ICollection<string> willExist = null)
        {
            var app = ByApp();
            var present = new HashSet<string>(app.Where(kv => kv.Value.Any(c => c.Profile == profile)).Select(kv => kv.Key));
            if (willExist != null) present.UnionWith(willExist);
            var reg = ReadJson(Registry) as JsonObject ?? new JsonObject();
            var seen = new HashSet<string> { appSessionId };
            string cur = appSessionId;
            for (int i = 0; i < 25; i++)
            {
                List<AppRecord> copies;
                app.TryGetValue(cur, out copies);
                copies = copies ?? new List<AppRecord>();
                // follow the session's own record, not a copy this tool added (its parent is only a display choice)
                var added = new HashSet<string>((reg[cur]?["added"] as JsonArray)?.Select(x => Str(x)) ?? Enumerable.Empty<string>());
                var originals = copies.Where(c => !added.Contains(c.Profile)).ToList();
                if (originals.Count == 0) originals = copies;
                string next = originals.Select(c => c.Parent).FirstOrDefault(p => !string.IsNullOrEmpty(p));
                if (next == null || !seen.Add(next)) return null;
                if (present.Contains(next)) return next;
                cur = next;
            }
            return null;
        }

        public static string Share(string appSessionId, string toProfile, ICollection<string> willExist = null)
        {
            var copies = CopiesOf(appSessionId);
            if (copies.Count == 0) throw new InvalidOperationException("This session has no sidebar record in any profile to share from.");
            if (copies.Any(c => c.Profile == toProfile)) throw new InvalidOperationException("It's already in " + toProfile + "'s sidebar. Use Sync to bring it up to date.");
            var target = Profile(toProfile);
            if (target.SessionsDir == null) throw new InvalidOperationException(toProfile + " has no signed-in account folder yet. Open it and sign in once first.");
            RequireClosed(toProfile);
            var src = SourceCopy(copies, RuleFor(appSessionId, copies).Source) ?? Newest(copies);
            var rec = Sanitize(ReadJson(src.File) as JsonObject ?? throw new InvalidOperationException("Couldn't read the session's record."));
            var parent = NestParent(appSessionId, toProfile, willExist);
            if (parent != null) rec["displayParentSessionId"] = parent;
            if (File.Exists(Path.Combine(target.SessionsDir, "deleted_" + appSessionId.Replace("local_", ""))))
                throw new InvalidOperationException("This session was deleted in " + toProfile + " before, and Claude remembers that, so it would stay hidden there.");
            string dest = Path.Combine(target.SessionsDir, Path.GetFileName(src.File));
            if (File.Exists(dest)) Backup(dest, toProfile);
            WriteJson(dest, rec, true);
            var reg = ReadJson(Registry) as JsonObject ?? new JsonObject();
            var entry = reg[appSessionId] as JsonObject;
            if (entry == null) reg[appSessionId] = entry = new JsonObject { ["origin"] = src.Profile, ["added"] = new JsonArray() };
            entry["title"] = Str(rec["title"]);
            var addedList = entry["added"] as JsonArray ?? (JsonArray)(entry["added"] = new JsonArray());
            if (!addedList.Any(x => Str(x) == toProfile)) addedList.Add(toProfile);
            WriteJson(Registry, reg, true);
            Invalidate();
            return parent;
        }

        // ================================================================ one way or both ways
        // Normally the copy used last wins, whichever profile it's in. A chat, or a linked folder, can
        // instead go one way: only the source profile's copy is ever copied from, and it's never written
        // to. A copy used more recently than the source's is left alone, so nothing newer is overwritten.
        // This is about the sidebar records; the transcript is one file every profile reads.

        static AppRecord Newest(IEnumerable<AppRecord> copies) { return copies.OrderByDescending(c => c.LastActivityAt).FirstOrDefault(); }

        static AppRecord SourceCopy(List<AppRecord> copies, string source)
        {
            return Newest(source == null ? copies : copies.Where(c => c.Profile == source));
        }

        class Directions
        {
            public JsonObject Own = ReadJson(DirectionFile) as JsonObject ?? new JsonObject();
            public List<LinkInfo> Links = Sessions.Links();
        }

        static SyncRule RuleFor(string appSessionId, List<AppRecord> copies, Directions d = null)
        {
            d = d ?? new Directions();
            var rule = new SyncRule { Own = Str(d.Own[appSessionId], null) };
            // The innermost linked folder the chat is in.
            var link = d.Links.Where(l => copies.Any(c => l.Profiles.Contains(c.Profile) && InFolder(c.Cwd, l.Folder)))
                .OrderByDescending(l => Norm(l.Folder).Length).FirstOrDefault();
            if (link?.From != null) { rule.Source = link.From; rule.Folder = link.Folder; }
            if (rule.Own == "*") { rule.Source = null; }
            else if (rule.Own != null && copies.Any(c => c.Profile == rule.Own)) rule.Source = rule.Own;
            else rule.Own = null;   // that profile no longer has the chat
            return rule;
        }

        public static SyncRule Direction(string appSessionId) { return RuleFor(appSessionId, CopiesOf(appSessionId)); }

        // own: a profile (only its changes go out), "*" (both ways), or null (as its linked folder says, else both ways).
        public static void SetDirection(string appSessionId, string own)
        {
            lock (WriteGate)
            {
                var o = ReadJson(DirectionFile) as JsonObject ?? new JsonObject();
                if (own == null) o.Remove(appSessionId); else o[appSessionId] = own;
                WriteJson(DirectionFile, o, true);
            }
        }

        // The copies that are behind 'src' and may be written from it.
        static List<AppRecord> BehindOf(List<AppRecord> copies, AppRecord src, bool oneWay)
        {
            var rec = ReadJson(src.File) as JsonObject;
            if (rec == null) return new List<AppRecord>();
            return copies.Where(c => c != src && (!oneWay || c.Profile != src.Profile && c.LastActivityAt <= src.LastActivityAt)
                && !InStep(ReadJson(c.File) as JsonObject, rec)).ToList();
        }

        // Brings every copy of a shared session up to the most recently used one (or, one way, to the source's).
        // Returns the profiles updated and those skipped because they're open.
        public static Tuple<List<string>, List<string>, string> Sync(string appSessionId)
        {
            lock (WriteGate) return SyncLocked(appSessionId);
        }

        static Tuple<List<string>, List<string>, string> SyncLocked(string appSessionId)
        {
            var copies = CopiesOf(appSessionId);
            var updated = new List<string>(); var skipped = new List<string>();
            if (copies.Count < 2) return Tuple.Create(updated, skipped, (string)null);
            string source = RuleFor(appSessionId, copies).Source;
            var newest = SourceCopy(copies, source);
            if (newest == null) return Tuple.Create(updated, skipped, source);   // the source doesn't have it
            var src = ReadJson(newest.File) as JsonObject ?? new JsonObject();
            var run = RunningState(true).Profiles;
            foreach (var c in BehindOf(copies, newest, source != null))
            {
                var cur = ReadJson(c.File) as JsonObject;
                if (cur == null) continue;
                if (run.Contains(c.Profile)) { skipped.Add(c.Profile); continue; }
                Backup(c.File, c.Profile);
                foreach (var k in SyncFields) if (src.ContainsKey(k)) cur[k] = src[k]?.DeepClone();
                WriteJson(c.File, cur, true);
                updated.Add(c.Profile);
            }
            Invalidate();
            return Tuple.Create(updated, skipped, newest.Profile);
        }

        static bool InStep(JsonObject copy, JsonObject newest)
        {
            return copy == null || SyncFields.All(k => JsonNode.DeepEquals(copy[k], newest[k]));
        }

        // Puts an archived chat back in a profile's sidebar.
        public static void Unarchive(string appSessionId, string profile)
        {
            lock (WriteGate)
            {
                RequireClosed(profile);
                var c = CopiesOf(appSessionId).FirstOrDefault(x => x.Profile == profile);
                if (c == null) throw new InvalidOperationException("It isn't in " + profile + "'s sidebar.");
                var rec = ReadJson(c.File) as JsonObject ?? throw new InvalidOperationException("Couldn't read " + profile + "'s record of it.");
                if (!Bool(rec["isArchived"])) { Invalidate(); return; }
                Backup(c.File, profile);
                rec["isArchived"] = false;
                WriteJson(c.File, rec, false);   // compact, as Claude writes its records
                Invalidate();
            }
        }

        // ================================================================ out of sync, and keeping chats in sync on their own

        public static HashSet<string> AutoSyncIds()
        {
            var arr = ReadJson(AutoFile) as JsonArray;
            return new HashSet<string>(arr?.Select(x => Str(x)) ?? Enumerable.Empty<string>());
        }

        public static void SetAutoSync(string appSessionId, bool on)
        {
            lock (WriteGate)
            {
                var ids = AutoSyncIds();
                if (on) ids.Add(appSessionId); else ids.Remove(appSessionId);
                WriteJson(AutoFile, new JsonArray(ids.OrderBy(x => x).Select(x => (JsonNode)x).ToArray()), true);
            }
        }

        // Every chat in two or more sidebars whose copies differ, newest-used first.
        // Chats archived in every sidebar are left out.
        public static List<SyncStatus> OutOfSync(bool fresh)
        {
            if (fresh) Invalidate();
            var run = RunningState(fresh).Profiles;
            var auto = AutoSyncIds();
            var directions = new Directions();
            var found = new List<Tuple<long, SyncStatus>>();
            foreach (var kv in ByApp())
            {
                var copies = kv.Value;
                if (copies.Select(c => c.Profile).Distinct().Count() < 2 || copies.All(c => c.Archived)) continue;
                string source = RuleFor(kv.Key, copies, directions).Source;
                var newest = SourceCopy(copies, source);
                if (newest == null) continue;
                var behind = BehindOf(copies, newest, source != null).Select(c => c.Profile).Distinct().OrderBy(x => x).ToList();
                if (behind.Count == 0) continue;
                found.Add(Tuple.Create(newest.LastActivityAt, new SyncStatus
                {
                    AppSessionId = kv.Key, Title = string.IsNullOrEmpty(newest.Title) ? kv.Key : newest.Title, From = newest.Profile,
                    Behind = behind, Waiting = behind.Where(run.Contains).ToList(), Auto = auto.Contains(kv.Key), OneWay = source != null,
                }));
            }
            return found.OrderByDescending(t => t.Item1).Select(t => t.Item2).ToList();
        }

        // Syncs each chat set to keep in sync whose behind copies are in closed profiles.
        // Open profiles are never written to; they catch up once they're closed.
        // Returns a line per chat that changed.
        public static List<string> AutoSync()
        {
            var done = new List<string>();
            if (AutoSyncIds().Count == 0) return done;
            lock (WriteGate)
            {
                foreach (var s in OutOfSync(true).Where(x => x.Auto && x.Behind.Count > x.Waiting.Count))
                {
                    try
                    {
                        var r = SyncLocked(s.AppSessionId);
                        if (r.Item1.Count > 0) done.Add("“" + s.Title + "” → " + string.Join(", ", r.Item1) + " (from " + r.Item3 + ")");
                    }
                    catch { }
                }
            }
            return done;
        }

        // Removes a copy this tool added. The original record is never removed.
        public static void Unshare(string appSessionId, string profile)
        {
            var reg = ReadJson(Registry) as JsonObject ?? new JsonObject();
            var added = reg[appSessionId]?["added"] as JsonArray;
            if (added == null || !added.Any(x => Str(x) == profile))
                throw new InvalidOperationException(profile + "'s copy wasn't added by DandyPicker, so it won't remove it.");
            RequireClosed(profile);
            var c = CopiesOf(appSessionId).FirstOrDefault(x => x.Profile == profile);
            if (c == null) throw new InvalidOperationException("No copy found in " + profile + ".");
            Backup(c.File, profile);
            File.Delete(c.File);
            foreach (var x in added.Where(x => Str(x) == profile).ToList()) added.Remove(x);
            if (added.Count == 0) reg.Remove(appSessionId);
            WriteJson(Registry, reg, true);
            Invalidate();
        }

        static void Renest(string appSessionId, string profile, string parent)
        {
            var reg = ReadJson(Registry) as JsonObject ?? new JsonObject();
            if (!((reg[appSessionId]?["added"] as JsonArray)?.Any(x => Str(x) == profile) ?? false))
                throw new InvalidOperationException("Only copies DandyPicker added are re-nested.");
            RequireClosed(profile);
            var c = CopiesOf(appSessionId).First(x => x.Profile == profile);
            var rec = ReadJson(c.File) as JsonObject;
            Backup(c.File, profile);
            if (parent != null) rec["displayParentSessionId"] = parent; else rec.Remove("displayParentSessionId");
            WriteJson(c.File, rec, true);
            Invalidate();
        }

        // ================================================================ sidebar groups
        // Groups live in each profile's claude_desktop_config.json, per account:
        //   preferences.epitaxyPrefs["dframe-group-scopes"][scope]  = {groups:[{id,name,mode}], assignments:{"code:<id>": groupId}, order:{}}
        //   preferences.epitaxyPrefs["dframe-code-sections"][scope] = {sections:[{id (= group id), kind:"manual", name, order, ...}]}
        // Matched between accounts by name. Sync only fills gaps: a chat grouped in one profile and
        // ungrouped in another goes into the same-named group there (made if missing). It never
        // ungroups or moves a chat that is already in a group.

        class GroupState
        {
            public Dictionary<string, string> Member = new Dictionary<string, string>();   // app id -> group name
            public HashSet<string> Groups = new HashSet<string>();
            public bool HasSections;
        }

        static JsonObject Prefs(JsonObject cfg)
        {
            var prefs = cfg["preferences"] as JsonObject ?? (JsonObject)(cfg["preferences"] = new JsonObject());
            return prefs["epitaxyPrefs"] as JsonObject ?? (JsonObject)(prefs["epitaxyPrefs"] = new JsonObject());
        }

        static GroupState GroupsOf(SessionProfile p)
        {
            var st = new GroupState();
            var cfg = ReadJson(p.Config) as JsonObject;
            if (cfg == null) return st;
            var ep = Prefs(cfg);
            var scope = ep["dframe-group-scopes"]?[p.Scope] as JsonObject;
            var names = new Dictionary<string, string>();
            foreach (var g in (scope?["groups"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()) names[Str(g["id"])] = Str(g["name"]);
            foreach (var kv in scope?["assignments"] as JsonObject ?? new JsonObject())
            {
                string gid = Str(kv.Value);
                if (kv.Key.StartsWith("code:") && names.ContainsKey(gid)) st.Member[kv.Key.Substring(5)] = names[gid];
            }
            st.Groups = new HashSet<string>(names.Values);
            st.HasSections = (ep["dframe-code-sections"]?[p.Scope]?["sections"] as JsonArray)?.Count > 0;
            return st;
        }

        static List<string> ApplyGroups(SessionProfile p, List<PlanItem> moves)
        {
            RequireClosed(p.Name);
            var cfg = ReadJson(p.Config) as JsonObject ?? throw new InvalidOperationException("Couldn't read " + p.Name + "'s settings file.");
            var ep = Prefs(cfg);
            var scopes = ep["dframe-group-scopes"] as JsonObject ?? (JsonObject)(ep["dframe-group-scopes"] = new JsonObject());
            var scope = scopes[p.Scope] as JsonObject ?? (JsonObject)(scopes[p.Scope] = new JsonObject());
            var groups = scope["groups"] as JsonArray ?? (JsonArray)(scope["groups"] = new JsonArray());
            var assign = scope["assignments"] as JsonObject ?? (JsonObject)(scope["assignments"] = new JsonObject());
            var order = scope["order"] as JsonObject ?? (JsonObject)(scope["order"] = new JsonObject());
            var secScopes = ep["dframe-code-sections"] as JsonObject ?? (JsonObject)(ep["dframe-code-sections"] = new JsonObject());
            var secScope = secScopes[p.Scope] as JsonObject ?? (JsonObject)(secScopes[p.Scope] = new JsonObject());
            var sections = secScope["sections"] as JsonArray ?? (JsonArray)(secScope["sections"] = new JsonArray());
            var byName = new Dictionary<string, string>();
            foreach (var g in groups.OfType<JsonObject>()) byName[Str(g["name"])] = Str(g["id"]);
            var made = new List<string>();
            foreach (var mv in moves)
            {
                string key = "code:" + mv.AppSessionId;
                if (assign.ContainsKey(key)) continue;   // already grouped here: never moved
                string gid;
                if (!byName.TryGetValue(mv.Group, out gid))
                {
                    gid = "cg-" + Guid.NewGuid();
                    groups.Add(new JsonObject { ["id"] = gid, ["name"] = mv.Group, ["mode"] = "code" });
                    byName[mv.Group] = gid;
                    var manual = sections.OfType<JsonObject>().LastOrDefault(x => Str(x["kind"]) == "manual");
                    var sec = manual != null ? (JsonObject)manual.DeepClone() : new JsonObject
                    {
                        ["kind"] = "manual", ["v"] = 2, ["sortBy"] = "recency", ["ascending"] = false,
                        ["show"] = new JsonObject { ["metadata"] = false, ["emptyGroups"] = false, ["sideChats"] = false, ["slack"] = true, ["allRows"] = false },
                    };
                    sec["id"] = gid; sec["name"] = mv.Group; sec["collapsed"] = false; sec["shown"] = true; sec["members"] = new JsonArray();
                    // new groups go after the existing ones, before the catch-all "sessions" list
                    var all = sections.Select(x => x.DeepClone()).ToList();
                    var tail = all.Where(x => Str(x["kind"]) == "sessions").ToList();
                    var rest = all.Where(x => Str(x["kind"]) != "sessions").ToList();
                    sections.Clear();
                    foreach (var x in rest) sections.Add(x);
                    sections.Add(sec);
                    foreach (var x in tail) sections.Add(x);
                    for (int i = 0; i < sections.Count; i++) if (sections[i] is JsonObject so) so["order"] = i;
                    made.Add(mv.Group);
                }
                assign[key] = gid;
                if (order[gid] is JsonArray ord) ord.Add(key);
            }
            Backup(p.Config, p.Name);
            WriteJson(p.Config, cfg, true);
            return made;
        }

        // ================================================================ linked folders
        // A link ties a project folder to two or more profiles. Syncing it (only when you click)
        // puts every chat from that folder in all the linked sidebars, brings shared copies up to the
        // newest one (or, for a one-way link, puts only the source profile's chats in the others), keeps the nesting and fills in groups. Open profiles are skipped, never written to.

        public static List<LinkInfo> Links()
        {
            var arr = ReadJson(LinksFile) as JsonArray ?? new JsonArray();
            return arr.OfType<JsonObject>().Select(o => new LinkInfo
            {
                Folder = Str(o["folder"]), Created = Str(o["created"]), LastSync = Str(o["lastSync"], null), From = Str(o["from"], null),
                Profiles = (o["profiles"] as JsonArray ?? new JsonArray()).Select(x => Str(x)).ToList(),
            }).ToList();
        }

        static void SaveLinks(List<LinkInfo> links)
        {
            var arr = new JsonArray();
            foreach (var l in links)
                arr.Add(new JsonObject
                {
                    ["folder"] = l.Folder, ["profiles"] = new JsonArray(l.Profiles.Select(x => (JsonNode)x).ToArray()),
                    ["created"] = l.Created, ["lastSync"] = l.LastSync, ["from"] = l.From,
                });
            WriteJson(LinksFile, arr, true);
        }

        static string Norm(string p)
        {
            try { return Path.GetFullPath(p ?? "").TrimEnd('\\', '/').ToLowerInvariant(); } catch { return (p ?? "").ToLowerInvariant(); }
        }

        public static bool InFolder(string cwd, string folder)
        {
            if (string.IsNullOrEmpty(cwd)) return false;
            string c = Norm(cwd), f = Norm(folder);
            return c == f || c.StartsWith(f + "\\");
        }

        // 'from': one way, only that profile's chats and changes go out. Null: both ways.
        public static void AddLink(string folder, List<string> profiles, string from = null)
        {
            var names = new HashSet<string>(LoadProfiles().Select(p => p.Name));
            profiles = profiles.Where(names.Contains).Distinct().ToList();
            if (string.IsNullOrWhiteSpace(folder) || profiles.Count < 2) throw new InvalidOperationException("Pick a folder and at least two profiles to link.");
            if (from != null && !profiles.Contains(from)) throw new InvalidOperationException("To sync one way from " + from + ", " + from + " has to be one of the linked profiles.");
            var links = Links();
            var l = links.FirstOrDefault(x => Norm(x.Folder) == Norm(folder));
            if (l != null) { l.Profiles = profiles; l.From = from; }
            else links.Add(new LinkInfo { Folder = Path.GetFullPath(folder).TrimEnd('\\'), Profiles = profiles, From = from, Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm") });
            SaveLinks(links);
        }

        public static void RemoveLink(string folder)
        {
            SaveLinks(Links().Where(x => Norm(x.Folder) != Norm(folder)).ToList());
        }

        public static void SetLinkFrom(string folder, string from)
        {
            var links = Links();
            var l = links.FirstOrDefault(x => Norm(x.Folder) == Norm(folder));
            if (l == null) throw new InvalidOperationException("That folder isn't linked.");
            l.From = from;
            SaveLinks(links);
        }

        // What was typed or pasted as a folder: a path (quotes, ~ and %VARIABLES% are fine) or the name
        // of one of the 'known' project folders. Returns the full path; throws with what's wrong.
        public static string ResolveFolder(string typed, List<string> known)
        {
            string s = (typed ?? "").Replace("\r", "").Replace("\n", "").Trim().Trim('"').Trim();
            if (s.Length == 0) throw new InvalidOperationException("Type, paste or pick a project folder first.");
            s = Environment.ExpandEnvironmentVariables(s);
            if (s == "~" || s.StartsWith("~\\") || s.StartsWith("~/")) s = Home + s.Substring(1);
            if (!Path.IsPathFullyQualified(s))
            {
                var named = known.Where(k => string.Equals(Path.GetFileName(k.TrimEnd('\\', '/')), s, StringComparison.OrdinalIgnoreCase)).ToList();
                if (named.Count == 1) return named[0];
                throw new InvalidOperationException(named.Count > 1 ? "There are " + named.Count + " project folders called " + s + ". Pick one from the list or type its full path."
                    : "No project folder is called " + s + ". Type its full path, like C:\\work\\my-project.");
            }
            try { s = Path.GetFullPath(s); } catch { throw new InvalidOperationException("That isn't a folder path."); }
            if (s.Length > 3) s = s.TrimEnd('\\', '/');
            // A folder that's gone (a deleted worktree) can still have chats.
            if (!Directory.Exists(s) && !known.Any(k => InFolder(k, s))) throw new InvalidOperationException("There's no folder at " + s + ".");
            return s;
        }

        static string TitleOf(string appId)
        {
            List<AppRecord> l;
            if (appId == null || !ByApp().TryGetValue(appId, out l) || l.Count == 0) return appId;
            var t = l.OrderByDescending(c => c.LastActivityAt).First().Title;
            return string.IsNullOrEmpty(t) ? appId : t;
        }

        // What a sync of this link would do, without writing anything.
        public static LinkPlan PlanLink(string folder)
        {
            var link = Links().FirstOrDefault(l => Norm(l.Folder) == Norm(folder));
            if (link == null) throw new InvalidOperationException("That folder isn't linked.");
            Invalidate();
            var app = ByApp();
            var run = RunningState(true).Profiles;
            var profiles = LoadProfiles().ToDictionary(p => p.Name);
            var plan = new LinkPlan { Folder = link.Folder, Profiles = link.Profiles, Running = link.Profiles.Where(run.Contains).OrderBy(x => x).ToList() };
            var directions = new Directions();
            var sources = new Dictionary<string, string>();   // chats that go one way: app id -> source profile
            var inLink = new HashSet<string>();
            var willExist = new Dictionary<string, HashSet<string>>();
            foreach (var kv in app)
            {
                var mine = kv.Value.Where(c => link.Profiles.Contains(c.Profile)).ToList();
                if (mine.Count == 0 || !mine.Any(c => InFolder(c.Cwd, link.Folder))) continue;
                if (mine.All(c => c.Archived)) continue;   // archived everywhere: leave it alone
                string source = RuleFor(kv.Key, kv.Value, directions).Source;
                var newest = SourceCopy(mine, source);
                if (newest == null || source != null && newest.Archived) continue;   // one way, and not in the source's sidebar: nothing to send
                if (source != null) sources[kv.Key] = source;
                inLink.Add(kv.Key);
                string title = string.IsNullOrEmpty(newest.Title) ? kv.Key : newest.Title;
                var have = new HashSet<string>(mine.Select(c => c.Profile));
                foreach (var c in mine) Set(willExist, c.Profile).Add(kv.Key);
                foreach (var prof in link.Profiles)
                {
                    if (have.Contains(prof)) continue;
                    SessionProfile target;
                    profiles.TryGetValue(prof, out target);
                    var item = new PlanItem { AppSessionId = kv.Key, Title = title, Profile = prof, From = newest.Profile };
                    if (target == null || target.SessionsDir == null) plan.Skipped.Add(item.With("profile not signed in yet"));
                    else if (File.Exists(Path.Combine(target.SessionsDir, "deleted_" + kv.Key.Replace("local_", "")))) plan.Skipped.Add(item.With("deleted in that profile before"));
                    else if (run.Contains(prof)) plan.Skipped.Add(item.With("profile is open"));
                    else plan.Add.Add(item);
                }
                if (mine.Count > 1)
                {
                    var behind = BehindOf(mine, newest, source != null);
                    foreach (var c in behind)
                    {
                        var item = new PlanItem { AppSessionId = kv.Key, Title = title, Profile = c.Profile, From = newest.Profile };
                        if (run.Contains(c.Profile)) plan.Skipped.Add(item.With("profile is open"));
                        else plan.Update.Add(item);
                    }
                    if (behind.Count == 0) plan.InStep++;
                }
            }

            // Nesting: what each added copy should sit under once this sync's additions exist.
            var adding = new Dictionary<string, HashSet<string>>();
            foreach (var a in plan.Add) { Set(adding, a.Profile).Add(a.AppSessionId); Set(willExist, a.Profile).Add(a.AppSessionId); }
            foreach (var a in plan.Add)
            {
                a.NestUnder = NestParent(a.AppSessionId, a.Profile, Get(adding, a.Profile));
                a.NestTitle = a.NestUnder != null ? TitleOf(a.NestUnder) : null;
            }
            var reg = ReadJson(Registry) as JsonObject ?? new JsonObject();
            foreach (var kv in reg)
            {
                foreach (var profNode in kv.Value?["added"] as JsonArray ?? new JsonArray())
                {
                    string prof = Str(profNode);
                    if (!link.Profiles.Contains(prof) || Get1(sources, kv.Key) == prof || link.From != null && !inLink.Contains(kv.Key)) continue;
                    List<AppRecord> copies;
                    if (!app.TryGetValue(kv.Key, out copies) || !copies.Any(c => InFolder(c.Cwd, link.Folder))) continue;
                    var copy = copies.FirstOrDefault(c => c.Profile == prof);
                    if (copy == null) continue;
                    string want = NestParent(kv.Key, prof, Get(adding, prof));
                    string have = Str((ReadJson(copy.File) as JsonObject)?["displayParentSessionId"], null);
                    if (want == have) continue;
                    var item = new PlanItem { AppSessionId = kv.Key, Title = TitleOf(kv.Key), Profile = prof, NestUnder = want, NestTitle = want != null ? TitleOf(want) : null };
                    if (run.Contains(prof)) plan.Skipped.Add(item.With("profile is open (nesting)"));
                    else plan.Renest.Add(item);
                }
            }

            // Groups, matched by name.
            var states = link.Profiles.Where(n => profiles.ContainsKey(n) && profiles[n].SessionsDir != null).ToDictionary(n => n, n => GroupsOf(profiles[n]));
            foreach (var id in inLink.OrderBy(x => x))
            {
                var named = states.Where(s => s.Value.Member.ContainsKey(id)).ToDictionary(s => s.Key, s => s.Value.Member[id]);
                string source = Get1(sources, id);
                if (source != null && !named.ContainsKey(source)) continue;   // one way: only the source's groups go out
                if (named.Count == 0) continue;
                if (source == null && named.Values.Distinct().Count() > 1)
                {
                    plan.Skipped.Add(new PlanItem
                    {
                        AppSessionId = id, Title = TitleOf(id), Profile = string.Join(" / ", named.Keys),
                        Why = "in different groups (" + string.Join(", ", named.Select(n => n.Key + ": " + n.Value)) + "), left as is",
                    });
                    continue;
                }
                string name = source != null ? named[source] : named.Values.First();
                foreach (var st in states)
                {
                    if (named.ContainsKey(st.Key) || !Get(willExist, st.Key).Contains(id)) continue;
                    var item = new PlanItem { AppSessionId = id, Title = TitleOf(id), Profile = st.Key, Group = name, Create = !st.Value.Groups.Contains(name) };
                    if (run.Contains(st.Key)) plan.Skipped.Add(item.With("profile is open (group)"));
                    else if (!st.Value.HasSections) plan.Skipped.Add(item.With("that profile has no sidebar layout yet; open it once"));
                    else plan.Group.Add(item);
                }
            }

            Comparison<PlanItem> byTitle = (x, y) =>
            {
                int c = string.Compare(x.Title, y.Title, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.Compare(x.Profile, y.Profile, StringComparison.Ordinal);
            };
            foreach (var l in new[] { plan.Add, plan.Update, plan.Renest, plan.Group, plan.Skipped }) l.Sort(byTitle);
            return plan;
        }

        public static LinkResult SyncLink(string folder)
        {
            var plan = PlanLink(folder);
            var done = new LinkResult { Skipped = plan.Skipped };
            var adding = new Dictionary<string, HashSet<string>>();
            foreach (var a in plan.Add) Set(adding, a.Profile).Add(a.AppSessionId);
            foreach (var a in plan.Add)
            {
                try { Share(a.AppSessionId, a.Profile, Get(adding, a.Profile)); done.Added.Add(a); }
                catch (Exception e) { done.Failed.Add(a.With(e.Message)); }
            }
            foreach (var id in plan.Update.Select(u => u.AppSessionId).Distinct().ToList())
            {
                try
                {
                    var r = Sync(id);
                    done.Updated.AddRange(plan.Update.Where(u => u.AppSessionId == id && r.Item1.Contains(u.Profile)));
                }
                catch (Exception e) { done.Failed.Add(new PlanItem { AppSessionId = id, Title = TitleOf(id), Why = e.Message }); }
            }
            foreach (var g in plan.Group.GroupBy(g => g.Profile))
            {
                try
                {
                    var made = ApplyGroups(Profile(g.Key), g.ToList());
                    done.Grouped.AddRange(g);
                    done.GroupsMade.AddRange(made.Select(m => m + " (" + g.Key + ")"));
                }
                catch (Exception e) { done.Failed.AddRange(g.Select(x => x.With(e.Message))); }
            }
            foreach (var n in plan.Renest)
            {
                try { Renest(n.AppSessionId, n.Profile, n.NestUnder); done.Renested.Add(n); }
                catch (Exception e) { done.Failed.Add(n.With(e.Message)); }
            }
            var links = Links();
            foreach (var l in links) if (Norm(l.Folder) == Norm(folder)) l.LastSync = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            SaveLinks(links);
            Invalidate();
            return done;
        }

        // ================================================================ small helpers

        static HashSet<string> Set(Dictionary<string, HashSet<string>> d, string k)
        {
            HashSet<string> s;
            if (!d.TryGetValue(k, out s)) d[k] = s = new HashSet<string>();
            return s;
        }

        static string Get1(Dictionary<string, string> d, string k)
        {
            string s;
            return d.TryGetValue(k, out s) ? s : null;
        }

        static HashSet<string> Get(Dictionary<string, HashSet<string>> d, string k)
        {
            HashSet<string> s;
            return d.TryGetValue(k, out s) ? s : new HashSet<string>();
        }

        public static string Cut(string s, int n, string more = " …")
        {
            s = s ?? "";
            return s.Length <= n ? s : s.Substring(0, n) + more;
        }

        internal static string Str(JsonNode n, string fallback = "")
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s;
                return v.ToJsonString();
            }
            return n == null ? fallback : n.ToJsonString();
        }

        static bool Bool(JsonNode n)
        {
            return n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        }

        internal static long Long(JsonNode n)
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<long>(out var l)) return l;
                if (v.TryGetValue<int>(out var i)) return i;   // a value set in code, not read from a file
                if (v.TryGetValue<double>(out var d)) return (long)d;
            }
            return 0;
        }

        public static JsonNode ReadJson(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    return JsonNode.Parse(sr.ReadToEnd());
            }
            catch { return null; }
        }

        // Written to a temporary file first, then swapped in, so a crash never leaves half a file.
        internal static void WriteJson(string path, JsonNode node, bool pretty)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp-dandypicker";
            File.WriteAllText(tmp, node.ToJsonString(pretty ? Pretty : new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }

        internal static string Backup(string path, string tag)
        {
            Directory.CreateDirectory(Backups);
            string dest = Path.Combine(Backups, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + tag + "-" + Path.GetFileName(path));
            File.Copy(path, dest, true);
            return dest;
        }
    }
}
