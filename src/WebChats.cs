using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DandyPicker
{
    // Regular claude.ai chats, read from the account's own data export (claude.ai > Settings > Privacy
    // > Export data). These chats live on claude.ai under the account that made them, not on this PC, so
    // they can't be shared or synced like Claude Code chats. What this does instead is read one and write
    // a note with the conversation in it, to paste into a new chat on another account.
    //
    // The export is a .zip holding conversations.json (or that file, unzipped). Its layout isn't
    // documented, so everything here is optional: what's missing or unknown is skipped. Only the path of
    // an added export is remembered; the chats are never copied, uploaded or changed.

    public class WebChat
    {
        public string Id, Title, Account = "", Email = "", Profile;   // Profile: the DandyPicker profile signed in to that account, if known
        public DateTime Created, Updated;
        public List<ChatItem> Items = new List<ChatItem>();   // user, assistant, tool (tool calls and attached files)
        public int Prompts, Replies, LeftOut;                 // LeftOut: messages in versions that were edited away
        public string Search;
    }

    public class WebExport
    {
        public string Path, Error;
        public List<WebChat> Chats = new List<WebChat>();
    }

    public static class WebChats
    {
        static string ListFile { get { return Path.Combine(Sessions.ShareDir, "claude-exports.json"); } }

        // A note longer than this keeps the start and the most recent messages (a new chat has to fit it).
        public const int NoteLimit = 120_000;

        public static List<string> Paths()
        {
            return (Sessions.ReadJson(ListFile) as JsonArray ?? new JsonArray()).Select(x => Sessions.Str(x)).Where(x => x.Length > 0).ToList();
        }

        static void SavePaths(IEnumerable<string> paths)
        {
            Sessions.WriteJson(ListFile, new JsonArray(paths.Select(x => (JsonNode)x).ToArray()), true);
        }

        // Reads an export and remembers where it is. Throws if there are no chats in it.
        public static WebExport Add(string path)
        {
            var e = Load(path, Sessions.LoadProfiles());
            if (e.Error != null) throw new InvalidOperationException(e.Error);
            var paths = Paths();
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase)) { paths.Add(path); SavePaths(paths); }
            return e;
        }

        // Stops listing an export. The file itself stays.
        public static void Remove(string path)
        {
            SavePaths(Paths().Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)));
        }

        public static List<WebExport> LoadAll()
        {
            var profiles = Sessions.LoadProfiles();
            return Paths().Select(p => Load(p, profiles)).ToList();
        }

        // Every chat in these exports, newest first; a chat in two exports is listed once, at its latest.
        public static List<WebChat> Chats(IEnumerable<WebExport> exports)
        {
            return exports.SelectMany(e => e.Chats).GroupBy(c => c.Id).Select(g => g.OrderByDescending(c => c.Updated).First())
                .OrderByDescending(c => c.Updated).ToList();
        }

        public static WebExport Load(string path, List<SessionProfile> profiles)
        {
            var e = new WebExport { Path = path };
            try
            {
                if (!File.Exists(path)) throw new InvalidOperationException("The file isn't there any more.");
                var emails = new Dictionary<string, string>();
                bool found = false;
                if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using (var zip = ZipFile.OpenRead(path))
                    {
                        foreach (var en in zip.Entries.Where(x => IsNamed(x.Name, "user"))) using (var s = en.Open()) ReadUsers(s, emails);
                        foreach (var en in zip.Entries.Where(x => IsNamed(x.Name, "conversation"))) { found = true; using (var s = en.Open()) ReadChats(s, e.Chats); }
                    }
                    if (!found) throw new InvalidOperationException("There's no conversations.json in this .zip, so it isn't a claude.ai data export.");
                }
                else
                {
                    var dir = Path.GetDirectoryName(path);
                    foreach (var f in new[] { "users.json", "user.json" }.Select(n => Path.Combine(dir, n)).Where(File.Exists)) using (var s = File.OpenRead(f)) ReadUsers(s, emails);
                    using (var s = File.OpenRead(path)) ReadChats(s, e.Chats);
                }
                if (e.Chats.Count == 0) throw new InvalidOperationException("No chats were found in it. Is it a claude.ai data export?");
                foreach (var c in e.Chats)
                {
                    // An export is one account's, so with a single user that's whose chats they are.
                    if (c.Account.Length == 0 && emails.Count == 1) c.Account = emails.Keys.First();
                    string email;
                    if (emails.TryGetValue(c.Account, out email)) c.Email = email;
                    c.Profile = profiles.Where(p => p.Account.Length > 0 && c.Account.StartsWith(p.Account, StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).FirstOrDefault();
                }
            }
            catch (InvalidDataException) { e.Error = "The .zip can't be opened. The download may not have finished."; }
            catch (JsonException) { e.Error = "It isn't in a format DandyPicker knows (the JSON can't be read)."; }
            catch (Exception ex) { e.Error = ex.Message; }
            return e;
        }

        static bool IsNamed(string file, string start)
        {
            return file.StartsWith(start, StringComparison.OrdinalIgnoreCase) && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }

        // ================================================================ reading the JSON

        static JsonElement Get(JsonElement o, string name)
        {
            JsonElement v;
            return o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out v) ? v : default(JsonElement);
        }

        static string Str(JsonElement o, string name)
        {
            var v = Get(o, name);
            return v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        }

        static IEnumerable<JsonElement> Items(JsonElement a)
        {
            return a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();
        }

        static DateTime Time(string s)
        {
            DateTimeOffset t;
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t) ? t.UtcDateTime : DateTime.MinValue;
        }

        static void ReadUsers(Stream s, Dictionary<string, string> emails)
        {
            try
            {
                using (var doc = JsonDocument.Parse(s))
                {
                    var root = doc.RootElement;
                    foreach (var u in root.ValueKind == JsonValueKind.Array ? Items(root) : new[] { root })
                        if (Str(u, "uuid").Length > 0) emails[Str(u, "uuid")] = Str(u, "email_address");
                }
            }
            catch (JsonException) { }   // only names whose account it is
        }

        static void ReadChats(Stream s, List<WebChat> into)
        {
            using (var doc = JsonDocument.Parse(s))
            {
                var root = doc.RootElement;
                var list = root.ValueKind == JsonValueKind.Array ? root : Get(root, "conversations");
                foreach (var o in Items(list))
                {
                    var c = ReadChat(o);
                    if (c != null) into.Add(c);
                }
            }
        }

        static WebChat ReadChat(JsonElement o)
        {
            var msgs = Items(Get(o, "chat_messages")).ToList();
            if (msgs.Count == 0) return null;   // opened and never used
            var c = new WebChat { Id = Str(o, "uuid"), Title = Str(o, "name").Trim(), Account = Str(Get(o, "account"), "uuid"), Created = Time(Str(o, "created_at")), Updated = Time(Str(o, "updated_at")) };
            var shown = LatestVersion(msgs);
            c.LeftOut = msgs.Count - shown.Count;
            foreach (var m in shown) ReadMessage(m, c);
            if (c.Items.Count == 0) return null;
            var asked = c.Items.FirstOrDefault(i => i.Role == "user");
            if (c.Title.Length == 0) c.Title = asked != null ? Sessions.Cut(asked.Text.Replace("\n", " "), 70) : "(untitled)";
            if (c.Id.Length == 0) c.Id = c.Title + c.Created.Ticks;
            if (c.Updated == DateTime.MinValue) c.Updated = c.Created;
            c.Search = (c.Title + "\n" + string.Join("\n", c.Items.Where(i => i.Role != "tool").Select(i => i.Text))).ToLowerInvariant();
            return c;
        }

        // Editing a prompt or retrying a reply leaves the old version in the chat. When messages say what
        // they follow, keep the line that ends in the newest message; otherwise keep them all, in order.
        static List<JsonElement> LatestVersion(List<JsonElement> msgs)
        {
            var byId = new Dictionary<string, JsonElement>();
            foreach (var m in msgs) if (Str(m, "uuid").Length > 0) byId[Str(m, "uuid")] = m;
            if (byId.Count != msgs.Count || msgs.All(m => Str(m, "parent_message_uuid").Length == 0)) return msgs;
            var last = msgs.Select((m, i) => new { m, i }).OrderBy(x => Time(Str(x.m, "created_at"))).ThenBy(x => x.i).Last().m;
            var line = new List<JsonElement>(); var seen = new HashSet<string>();
            for (var at = last; ;)
            {
                if (!seen.Add(Str(at, "uuid"))) return msgs;
                line.Add(at);
                string parent = Str(at, "parent_message_uuid");
                if (!byId.TryGetValue(parent, out at))
                {
                    // The top of a chat follows nothing, or an all-zero id. Anything else is a gap: don't guess.
                    if (parent.Length > 0 && !parent.StartsWith("00000000-")) return msgs;
                    break;
                }
            }
            line.Reverse();
            return line;
        }

        static void ReadMessage(JsonElement m, WebChat c)
        {
            string sender = Str(m, "sender");
            string role = sender == "human" || sender == "user" ? "user" : sender == "assistant" ? "assistant" : null;
            if (role == null) return;
            var t = Time(Str(m, "created_at"));
            string ts = t == DateTime.MinValue ? "" : t.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            foreach (var a in Items(Get(m, "attachments")))
            {
                string name = Str(a, "file_name");
                c.Items.Add(new ChatItem { Role = "tool", Ts = ts, Text = "Attached: " + (name.Length > 0 ? name : "pasted text"), Result = Str(a, "extracted_content") });
            }
            foreach (var f in Items(Get(m, "files")).Concat(Items(Get(m, "files_v2"))).Select(f => Str(f, "file_name")).Where(n => n.Length > 0).Distinct())
                c.Items.Add(new ChatItem { Role = "tool", Ts = ts, Text = "Uploaded: " + f + " (the file isn't in the export)" });

            // Content blocks when there are any (text, tool calls; Claude's thinking is left out), else the plain text.
            var texts = new List<string>(); var tools = new List<ChatItem>();
            foreach (var b in Items(Get(m, "content")))
            {
                string type = Str(b, "type");
                if (type == "text") { if (Str(b, "text").Trim().Length > 0) texts.Add(Str(b, "text").Trim()); }
                else if (type == "tool_use")
                {
                    var input = Get(b, "input");
                    tools.Add(new ChatItem { Role = "tool", Ts = ts, Text = Str(b, "name").Length > 0 ? Str(b, "name") : "tool", Result = input.ValueKind == JsonValueKind.Object ? Sessions.Cut(input.GetRawText(), 20_000) : "" });
                }
            }
            string text = texts.Count > 0 ? string.Join("\n\n", texts) : tools.Count > 0 ? "" : Str(m, "text").Trim();
            c.Items.AddRange(tools);
            if (text.Length == 0) return;
            c.Items.Add(new ChatItem { Role = role, Ts = ts, Text = text });
            if (role == "user") c.Prompts++; else c.Replies++;
        }

        // ================================================================ the note

        public static string AccountOf(WebChat c)
        {
            string who = c.Email.Length > 0 ? c.Email : c.Account.Length > 0 ? "account " + Sessions.Cut(c.Account, 8, "") : "unknown account";
            return c.Profile != null ? c.Profile + " (" + who + ")" : who;
        }

        // The conversation as text, ready to paste: a new chat can't read files on this PC, so it's all in
        // here. Too long for that: the first message and the most recent ones.
        public static string BuildNote(WebChat c, string summary = null, int limit = NoteLimit)
        {
            var parts = new List<string>();
            foreach (var i in c.Items)
            {
                if (i.Role == "tool")
                {
                    if (i.Text.StartsWith("Attached: ")) parts.Add("**" + i.Text + "**\n\n" + (i.Result.Length > 0 ? Fence(Sessions.Cut(i.Result, 10_000)) : "(its text isn't in the export)") + "\n\n");
                    else if (i.Text.StartsWith("Uploaded: ")) parts.Add("*" + i.Text + "*\n\n");
                    continue;   // Claude's tool calls: what they led to is in the replies
                }
                parts.Add("### " + (i.Role == "user" ? "Me" : "Claude") + (i.Ts.Length > 0 ? " (" + i.Ts + ")" : "") + "\n\n" + Sessions.Cut(i.Text, limit / 4) + "\n\n");
            }
            var sb = new StringBuilder();
            sb.Append("I'm continuing a chat from my other Claude account, \"").Append(c.Title).Append("\" (").Append(c.Created.ToString("yyyy-MM-dd")).Append(" to ").Append(c.Updated.ToString("yyyy-MM-dd")).Append("). ")
              .Append("The conversation so far is below. Read it, tell me briefly where we left off, then carry on from there with me.\n\n");
            if (summary != null) sb.Append("## Summary\n\n").Append(summary.Trim()).Append("\n\n");
            sb.Append("## The conversation\n\n");
            int room = limit - sb.Length, cut = 0;
            var tail = new List<string>();
            if (parts.Sum(p => p.Length) <= room) tail = parts;
            else
            {
                sb.Append(parts[0]);
                room -= parts[0].Length;
                int at = parts.Count - 1;
                for (; at > 0 && parts[at].Length <= room; at--) { tail.Insert(0, parts[at]); room -= parts[at].Length; }
                cut = at;
                if (cut > 0) sb.Append("*(").Append(cut).Append(cut == 1 ? " message or file" : " messages and files").Append(" left out here to keep this short enough to paste)*\n\n");
            }
            foreach (var p in tail) sb.Append(p);
            return sb.ToString().TrimEnd() + "\n";
        }

        // A code fence longer than any run of backticks inside.
        static string Fence(string s)
        {
            int run = 0, longest = 2;
            foreach (char ch in s) { run = ch == '`' ? run + 1 : 0; longest = Math.Max(longest, run); }
            string f = new string('`', longest + 1);
            return f + "\n" + s + "\n" + f;
        }

        // Saves the note to the handoffs folder. Prompt is the note itself: it's what gets pasted.
        public static Handoff MakeNote(WebChat c, bool ai)
        {
            string summary = ai ? Sessions.AiSummary(BuildNote(c), "chat") : null;
            string note = BuildNote(c, summary);
            Directory.CreateDirectory(Sessions.HandoffsDir);
            string file = Path.Combine(Sessions.HandoffsDir, Sessions.Slug(c.Title) + "-" + Sessions.Slug(c.Id).Substring(0, Math.Min(8, Sessions.Slug(c.Id).Length)) + ".md");
            File.WriteAllText(file, note, new UTF8Encoding(false));
            return new Handoff { File = file, Prompt = note, Markdown = note, Cwd = "" };
        }
    }
}
