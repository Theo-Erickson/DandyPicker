using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DandyPicker
{
    public class Profile
    {
        public string name { get; set; }
        public string dataDir { get; set; }   // "" = Claude's default folder
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string color { get; set; }     // null = the color its seed words pick
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? wave { get; set; }     // the dandelion's look (Dandelion.cs); null = default
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? bend { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string tips { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string windowTitle { get; set; }   // null = "Claude (name)"
    }

    // Everything that touches Claude or the disk: the profile list, which profiles are
    // running, and launching, folders and shortcuts.
    static class Profiles
    {
        static readonly string ProfilesFile = Path.Combine(Platform.StateDir, "profiles.json");
        public static readonly string AppData = Platform.AppData;
        public static string ClaudeAlias { get { return Platform.ClaudePath; } }
        public static readonly string DefaultDir = Path.Combine(AppData, "Claude");

        public static bool ClaudeFound { get { return Platform.ClaudeFound; } }

        public static List<Profile> Load()
        {
            try
            {
                if (File.Exists(ProfilesFile))
                {
                    var loaded = JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(ProfilesFile));
                    if (loaded != null && loaded.Count > 0) return loaded;
                }
            }
            catch { }
            var fresh = new List<Profile>
            {
                new Profile { name = "Main (default)", dataDir = "" },
                new Profile { name = "Personal", dataDir = Path.Combine(AppData, "Claude-Personal") },
            };
            Save(fresh);
            return fresh;
        }

        public static void Save(List<Profile> profiles)
        {
            File.WriteAllText(ProfilesFile, JsonSerializer.Serialize(profiles), new UTF8Encoding(false));
        }

        public static string DataDirOf(Profile p) { return string.IsNullOrEmpty(p.dataDir) ? DefaultDir : p.dataDir; }

        public static bool IsDefault(Profile p) { return string.IsNullOrEmpty(p.dataDir); }

        // A data folder for a new profile called 'name'.
        public static string NewDataDir(string name, int count)
        {
            string folder = "Claude-" + Regex.Replace(name, "[^A-Za-z0-9_-]", "");
            if (folder == "Claude-") folder = "Claude-Profile" + (count + 1);
            return Path.Combine(AppData, folder);
        }

        // ---------- running-instance detection ----------

        // Data dirs whose Claude Desktop main process is alive.
        public static HashSet<string> RunningDirs()
        {
            return new HashSet<string>(RunningProcesses().Values, Platform.PathComparer);
        }

        // Each live Claude Desktop main process's id and data dir.
        public static Dictionary<int, string> RunningProcesses()
        {
            return Platform.RunningClaudes(DefaultDir, Load().ConvertAll(DataDirOf));
        }

        public static bool IsRunning(HashSet<string> running, Profile p) { return running.Contains(Platform.Trim(DataDirOf(p))); }

        // ---------- actions ----------

        // Starts the profile (or brings it forward if it's running, handing it 'link' if any).
        public static void Launch(Profile p, string link)
        {
            if (!IsDefault(p)) Directory.CreateDirectory(p.dataDir);
            Platform.StartClaude(IsDefault(p) ? null : p.dataDir, link);
        }

        // Quits the profile's Claude. Its windows are asked to close first; Claude keeps running in
        // the tray after that, so whatever is still running a few seconds later is ended, with its
        // child processes (the Claude Code chats it runs). Returns false if it was still running.
        public static bool Close(Profile p)
        {
            string dir = Platform.Trim(DataDirOf(p));
            var pids = new List<int>();
            foreach (var kv in RunningProcesses())
                if (Platform.SamePath(kv.Value, dir)) pids.Add(kv.Key);
            var procs = new List<Process>();
            foreach (int id in pids) { try { procs.Add(Process.GetProcessById(id)); } catch { } }
            foreach (var pr in procs) { try { Platform.AskToClose(pr); } catch { } }
            foreach (var pr in procs)
            {
                try
                {
                    if (!pr.WaitForExit(Platform.CloseWaitMs)) { pr.Kill(true); pr.WaitForExit(5000); }
                }
                catch { }
            }
            bool gone = true;
            foreach (var pr in procs) { try { pr.Refresh(); if (!pr.HasExited) gone = false; } catch { } pr.Dispose(); }
            return gone;
        }

        // The folder Claude really uses for the profile, or null if it doesn't exist yet.
        public static string RealFolder(Profile p)
        {
            string dir = DataDirOf(p);
            string copy = Platform.PrivateCopies(dir).Find(Directory.Exists);
            if (copy != null && dir != DefaultDir) dir = copy;
            return Directory.Exists(dir) ? dir : null;
        }

        public static void OpenFolder(string dir) { Platform.OpenFolder(dir); }

        // Makes a "Claude (name)" shortcut and returns its name.
        public static string CreateShortcut(Profile p)
        {
            string safe = Regex.Replace(p.name, "[\\\\/:*?\"<>|]", "").Trim();
            string name = "Claude (" + safe + ")";
            Platform.CreateShortcut(name, IsDefault(p) ? null : p.dataDir);
            return name;
        }
    }
}
