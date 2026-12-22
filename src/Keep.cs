using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DandyPicker
{
    // Recently deleted: a way back for chats deleted in Claude.
    //
    // Claude can't be stopped from deleting a chat, so DandyPicker keeps what it would need ahead of
    // time and notices the deletion afterwards. When Claude deletes a chat it removes the chat's
    // sidebar record (local_<id>.json) and leaves a deleted_<id> marker in its place; it may remove
    // the transcript too, leaving <transcript id>.desktop-released.json ("reason": "delete"). So, while DandyPicker runs:
    //   - every sidebar record is copied (they're a few KB) to session-share/keep/records, and
    //   - every transcript gets a hard link in session-share/keep/transcripts. A hard link is a second
    //     name for the same file, so it takes no space while the original is there, keeps the data if
    //     the original is deleted, and always shows the latest messages.
    // When a record goes and its deleted_ marker appears, the chat is listed as deleted. Restoring puts
    // the record (and the transcript, if it went) back and removes both markers (backed up first);
    // that's only done while the profile is closed. After 'days' (30 by default) a deleted chat's copies are let go.
    // A chat made and deleted while DandyPicker wasn't running can't be kept.

    public class DeletedChat
    {
        public string Key, AppSessionId, Profile, Title, Cwd, RecordPath, Marker;
        public List<string> Transcripts = new List<string>();   // transcript ids, newest first
        public DateTime DeletedAt;
        public string TranscriptPath;   // where to read it now (the original, or the kept link), or null
        public string RestoredPath;     // where that transcript is once restored, or null
        public DateTime Expires;
    }

    public static class Keep
    {
        static string Dir { get { return Path.Combine(Sessions.ShareDir, "keep"); } }
        static string IndexFile { get { return Path.Combine(Dir, "index.json"); } }
        static string RecordsDir { get { return Path.Combine(Dir, "records"); } }
        static string LinksDir { get { return Path.Combine(Dir, "transcripts"); } }

        public static readonly int[] DayChoices = { 0, 7, 14, 30, 60, 90 };   // 0: off

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);

        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoByHandle
        {
            public uint Attributes;
            public long Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out FileInfoByHandle info);

        // ================================================================ index

        static JsonObject Load()
        {
            var o = Sessions.ReadJson(IndexFile) as JsonObject ?? new JsonObject();
            foreach (var k in new[] { "records", "transcripts", "deleted" })
                if (!(o[k] is JsonObject)) o[k] = new JsonObject();
            if (o["days"] == null) o["days"] = 30;
            return o;
        }

        static void Save(JsonObject o) { Sessions.WriteJson(IndexFile, o, false); }

        public static int Days
        {
            get { lock (Sessions.WriteGate) return (int)Sessions.Long(Load()["days"]); }
        }

        public static void SetDays(int days)
        {
            lock (Sessions.WriteGate)
            {
                var o = Load();
                o["days"] = days;
                Save(o);
            }
        }

        static string Hash(string s)
        {
            var h = SHA1.HashData(Encoding.UTF8.GetBytes(s.ToLowerInvariant()));
            return Convert.ToHexString(h).Substring(0, 20).ToLowerInvariant();
        }

        // The kept link for a transcript under ~/.claude/projects: <project>/<id>.jsonl, or one of the
        // chat's subagents at <project>/<id>/subagents/<agent>.jsonl.
        static string LinkOf(string transcript)
        {
            return Path.Combine(LinksDir, Path.GetRelativePath(Sessions.ProjectsDir, transcript));
        }

        static string OriginalOf(string link)
        {
            return Path.Combine(Sessions.ProjectsDir, Path.GetRelativePath(LinksDir, link));
        }

        // The chat a transcript file belongs to: its own id, or for a subagent, its chat's.
        static string ChatOf(string transcript)
        {
            var parts = Path.GetRelativePath(Sessions.ProjectsDir, transcript).Split('\\', '/');
            return parts.Length > 2 ? parts[1] : Path.GetFileNameWithoutExtension(transcript);
        }

        // A project's transcripts, with their subagents'.
        static IEnumerable<string> TranscriptsIn(string proj)
        {
            var mine = Sessions.SafeFiles(proj, "*.jsonl");
            var agents = SafeDirs(proj).SelectMany(chat => Sessions.SafeFiles(Path.Combine(chat, "subagents"), "*.jsonl"));
            return mine.Concat(agents);
        }

        static string Identity(string path)
        {
            try
            {
                using (var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    FileInfoByHandle i;
                    return GetFileInformationByHandle(h, out i) ? i.Volume + ":" + i.IndexHigh + ":" + i.IndexLow : null;
                }
            }
            catch { return null; }
        }

        static bool Link(string link, string existing)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(link));
                if (File.Exists(link)) File.Delete(link);
                return CreateHardLink(link, existing, IntPtr.Zero);
            }
            catch { return false; }
        }

        // ================================================================ the regular pass

        // Copies new and changed records, links new transcripts, notices deletions and lets go of
        // what's past its time. Returns the titles of chats newly found deleted.
        public static List<string> Scan()
        {
            var found = new List<string>();
            lock (Sessions.WriteGate)
            {
                var o = Load();
                int days = (int)Sessions.Long(o["days"]);
                var records = (JsonObject)o["records"];
                var transcripts = (JsonObject)o["transcripts"];
                var deleted = (JsonObject)o["deleted"];
                bool changed = false;
                if (days > 0)
                {
                    // ----- records
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var watchedRoots = new List<string>();
                    foreach (var prof in Sessions.LoadProfiles())
                    {
                        string sessionsRoot = Path.Combine(prof.Root, "claude-code-sessions");
                        watchedRoots.Add(sessionsRoot);
                        foreach (var dir in Sessions.SubDirs(sessionsRoot, 2))
                        {
                            foreach (var f in Sessions.SafeFiles(dir, "local_*.json"))
                            {
                                seen.Add(f);
                                try
                                {
                                    string stamp = Sessions.Stamp(f);
                                    var e = records[f] as JsonObject;
                                    if (e != null && Sessions.Str(e["stamp"]) == stamp) continue;
                                    string shadow = Path.Combine(RecordsDir, Hash(f) + ".json");
                                    Directory.CreateDirectory(RecordsDir);
                                    File.Copy(f, shadow, true);
                                    records[f] = new JsonObject { ["stamp"] = stamp, ["profile"] = prof.Name, ["shadow"] = shadow };
                                    changed = true;
                                }
                                catch { }
                            }
                        }
                    }
                    foreach (var kv in records.ToList())
                    {
                        string path = kv.Key;
                        if (seen.Contains(path) || File.Exists(path)) continue;
                        // Only for profiles still on the list; a removed profile's records are left alone.
                        if (!watchedRoots.Any(r => path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                        var e = kv.Value as JsonObject;
                        string shadow = Sessions.Str(e?["shadow"]);
                        var rec = Sessions.ReadJson(shadow) as JsonObject;
                        string appId = Sessions.Str(rec?["sessionId"]);
                        string marker = Path.Combine(Path.GetDirectoryName(path), "deleted_" + appId.Replace("local_", ""));
                        if (rec != null && appId.Length > 0 && !File.Exists(marker) && e != null)
                        {
                            // No marker (yet): give Claude a while to write it before deciding it wasn't a delete.
                            DateTime since;
                            if (e["missingSince"] == null) { e["missingSince"] = DateTime.Now.ToString("o"); changed = true; continue; }
                            if (DateTime.TryParse(Sessions.Str(e["missingSince"]), null, System.Globalization.DateTimeStyles.RoundtripKind, out since) && DateTime.Now - since < TimeSpan.FromMinutes(10)) continue;
                        }
                        records.Remove(path);
                        changed = true;
                        if (rec == null || appId.Length == 0 || !File.Exists(marker))
                        {
                            // Gone some other way (DandyPicker's own Remove, which backs it up, or a cleanup).
                            try { File.Delete(shadow); } catch { }
                            continue;
                        }
                        DateTime at = DateTime.Now;
                        try
                        {
                            long ms;
                            if (long.TryParse(File.ReadAllText(marker).Trim(), out ms)) at = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
                        }
                        catch { }
                        var ids = new JsonArray();
                        string cli = Sessions.Str(rec["cliSessionId"]);
                        if (cli.Length > 0) ids.Add(cli);
                        if (rec["priorCliSessionIds"] is JsonArray prior)
                            foreach (var p in prior.Reverse()) { string s = Sessions.Str(p); if (s.Length > 0 && s != cli) ids.Add(s); }
                        string key = Hash(path + "|" + at.Ticks);
                        string title = Sessions.Str(rec["title"]);
                        deleted[key] = new JsonObject
                        {
                            ["appSessionId"] = appId, ["profile"] = Sessions.Str(e?["profile"]), ["title"] = title,
                            ["cwd"] = Sessions.Str(rec["cwd"]), ["record"] = path, ["shadow"] = shadow, ["marker"] = marker,
                            ["transcripts"] = ids, ["deletedAt"] = at.ToString("o"),
                        };
                        found.Add(title.Length > 0 ? title : appId);
                    }

                    // ----- transcripts
                    var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var proj in SafeDirs(Sessions.ProjectsDir))
                    {
                        foreach (var t in TranscriptsIn(proj))
                        {
                            live.Add(t);
                            try
                            {
                                string stamp = Sessions.Stamp(t);
                                var e = transcripts[t] as JsonObject;
                                string link = LinkOf(t);
                                if (e != null && Sessions.Str(e["stamp"]) == stamp && (File.Exists(link) || e["nolink"] != null)) continue;
                                // Changed: still the same file (appended to), or replaced by a new one?
                                bool ok = File.Exists(link) && Identity(link) == Identity(t) || Link(link, t);
                                transcripts[t] = ok ? new JsonObject { ["stamp"] = stamp } : new JsonObject { ["stamp"] = stamp, ["nolink"] = true };
                                changed = true;
                            }
                            catch { }
                        }
                    }
                    foreach (var kv in transcripts.ToList())
                    {
                        if (live.Contains(kv.Key)) continue;
                        var e = kv.Value as JsonObject;
                        if (e != null && e["goneAt"] == null) { e["goneAt"] = DateTime.Now.ToString("o"); changed = true; }
                    }
                }

                // ----- let go of what's past its time (and everything, when keeping is off)
                var cutoff = DateTime.Now.AddDays(-Math.Max(days, 0));
                var keptIds = new HashSet<string>();
                var expiredIds = new HashSet<string>();   // transcripts of chats let go just now
                foreach (var kv in deleted.ToList())
                {
                    var e = kv.Value as JsonObject;
                    DateTime at;
                    if (days > 0 && e != null && DateTime.TryParse(Sessions.Str(e["deletedAt"]), null, System.Globalization.DateTimeStyles.RoundtripKind, out at) && at > cutoff)
                    {
                        foreach (var id in e["transcripts"] as JsonArray ?? new JsonArray()) keptIds.Add(Sessions.Str(id));
                        continue;
                    }
                    try { File.Delete(Sessions.Str(e?["shadow"])); } catch { }
                    foreach (var id in e?["transcripts"] as JsonArray ?? new JsonArray()) expiredIds.Add(Sessions.Str(id));
                    deleted.Remove(kv.Key);
                    changed = true;
                }
                foreach (var kv in transcripts.ToList())
                {
                    var e = kv.Value as JsonObject;
                    if (e?["goneAt"] == null && days > 0) continue;
                    DateTime gone;
                    bool old = days <= 0 || expiredIds.Contains(ChatOf(kv.Key)) || !DateTime.TryParse(Sessions.Str(e["goneAt"]), null, System.Globalization.DateTimeStyles.RoundtripKind, out gone) || gone < cutoff;
                    if (!old || keptIds.Contains(ChatOf(kv.Key))) continue;
                    try { File.Delete(LinkOf(kv.Key)); } catch { }
                    transcripts.Remove(kv.Key);
                    changed = true;
                }
                if (days <= 0 && records.Count > 0)
                {
                    foreach (var kv in records) { try { File.Delete(Sessions.Str((kv.Value as JsonObject)?["shadow"])); } catch { } }
                    records.Clear();
                    changed = true;
                }
                if (changed) Save(o);
            }
            return found;
        }

        static IEnumerable<string> SafeDirs(string dir)
        {
            try { return Directory.GetDirectories(dir); } catch { return new string[0]; }
        }

        // ================================================================ the list, restoring, letting go

        public static List<DeletedChat> List()
        {
            JsonObject o;
            lock (Sessions.WriteGate) o = Load();
            int days = (int)Sessions.Long(o["days"]);
            var list = new List<DeletedChat>();
            foreach (var kv in (JsonObject)o["deleted"])
            {
                var e = kv.Value as JsonObject;
                if (e == null) continue;
                DateTime at;
                DateTime.TryParse(Sessions.Str(e["deletedAt"]), null, System.Globalization.DateTimeStyles.RoundtripKind, out at);
                var d = new DeletedChat
                {
                    Key = kv.Key, AppSessionId = Sessions.Str(e["appSessionId"]), Profile = Sessions.Str(e["profile"]),
                    Title = Sessions.Str(e["title"]), Cwd = Sessions.Str(e["cwd"]), RecordPath = Sessions.Str(e["record"]),
                    Marker = Sessions.Str(e["marker"]), DeletedAt = at, Expires = at.AddDays(days),
                    Transcripts = (e["transcripts"] as JsonArray ?? new JsonArray()).Select(x => Sessions.Str(x)).ToList(),
                };
                if (d.Title.Length == 0) d.Title = "(untitled)";
                foreach (var id in d.Transcripts)
                {
                    string found = FindTranscript(id);
                    if (found == null) continue;
                    d.TranscriptPath = found;
                    d.RestoredPath = found.StartsWith(LinksDir + "\\", StringComparison.OrdinalIgnoreCase) ? OriginalOf(found) : found;
                    break;
                }
                list.Add(d);
            }
            return list.OrderByDescending(d => d.DeletedAt).ToList();
        }

        // The transcript with this id: the original if it's still there, else the kept link.
        static string FindTranscript(string id)
        {
            foreach (var root in new[] { Sessions.ProjectsDir, LinksDir })
                foreach (var proj in SafeDirs(root))
                {
                    string f = Path.Combine(proj, id + ".jsonl");
                    if (File.Exists(f)) return f;
                }
            return null;
        }

        public static void Restore(string key)
        {
            lock (Sessions.WriteGate)
            {
                var o = Load();
                var deleted = (JsonObject)o["deleted"];
                var e = deleted[key] as JsonObject ?? throw new InvalidOperationException("It's no longer in Recently deleted.");
                string profile = Sessions.Str(e["profile"]), path = Sessions.Str(e["record"]), shadow = Sessions.Str(e["shadow"]), marker = Sessions.Str(e["marker"]);
                Sessions.RequireClosed(profile);
                if (!File.Exists(shadow)) throw new InvalidOperationException("The kept copy of its record is missing, so it can't be put back.");
                if (File.Exists(path)) throw new InvalidOperationException("It's already back in " + profile + "'s sidebar.");
                // Transcripts first, so the record never points at a missing file.
                foreach (var idNode in e["transcripts"] as JsonArray ?? new JsonArray())
                {
                    string id = Sessions.Str(idNode);
                    foreach (var proj in SafeDirs(LinksDir))
                    {
                        var files = new List<string>();
                        string main = Path.Combine(proj, id + ".jsonl");
                        if (File.Exists(main)) files.Add(main);
                        files.AddRange(Sessions.SafeFiles(Path.Combine(proj, id, "subagents"), "*.jsonl"));
                        foreach (var link in files)
                        {
                            string orig = OriginalOf(link);
                            if (File.Exists(orig)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(orig));
                            if (!CreateHardLink(orig, link, IntPtr.Zero)) File.Copy(link, orig);
                            var t = ((JsonObject)o["transcripts"])[orig] as JsonObject;
                            if (t != null) t.Remove("goneAt");
                        }
                    }
                }
                // Claude's note beside each transcript that its chat was deleted.
                foreach (var idNode in e["transcripts"] as JsonArray ?? new JsonArray())
                    foreach (var proj in SafeDirs(Sessions.ProjectsDir))
                    {
                        string note = Path.Combine(proj, Sessions.Str(idNode) + ".desktop-released.json");
                        if (!File.Exists(note)) continue;
                        Sessions.Backup(note, profile);
                        File.Delete(note);
                    }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.Copy(shadow, path);
                if (File.Exists(marker)) { Sessions.Backup(marker, profile); File.Delete(marker); }
                ((JsonObject)o["records"])[path] = new JsonObject { ["stamp"] = Sessions.Stamp(path), ["profile"] = profile, ["shadow"] = shadow };
                deleted.Remove(key);
                Save(o);
                Sessions.Invalidate();
            }
        }

        // Lets go of a deleted chat now instead of when its time is up.
        public static void Forget(string key)
        {
            lock (Sessions.WriteGate)
            {
                var o = Load();
                var deleted = (JsonObject)o["deleted"];
                var e = deleted[key] as JsonObject;
                if (e == null) return;
                try { File.Delete(Sessions.Str(e["shadow"])); } catch { }
                var still = new HashSet<string>(deleted.Where(kv => kv.Key != key)
                    .SelectMany(kv => (kv.Value?["transcripts"] as JsonArray ?? new JsonArray()).Select(x => Sessions.Str(x))));
                foreach (var idNode in e["transcripts"] as JsonArray ?? new JsonArray())
                {
                    string id = Sessions.Str(idNode);
                    if (still.Contains(id)) continue;
                    foreach (var kv in ((JsonObject)o["transcripts"]).ToList())
                    {
                        if (!string.Equals(ChatOf(kv.Key), id, StringComparison.OrdinalIgnoreCase) || File.Exists(kv.Key)) continue;
                        try { File.Delete(LinkOf(kv.Key)); } catch { }
                        ((JsonObject)o["transcripts"]).Remove(kv.Key);
                    }
                }
                deleted.Remove(key);
                Save(o);
            }
        }
    }
}
