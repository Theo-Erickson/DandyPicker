using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace DandyPicker
{
    static partial class Platform
    {
        public const string Name = "Windows";
        public const string KeyOwner = "your Windows account's key";
        public const string ShortcutLabel = "Desktop shortcut", ShortcutPlace = "It's on your desktop as ";
        public const string TitleNote = "";
        public const string ClaudeCli = "claude.cmd";
        public static readonly bool CanUpdate = true;
        public const int CloseWaitMs = 3000;

        public const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
        public static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

        static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Where profiles.json, settings.json and the logs go: next to the .exe.
        public static readonly string StateDir = AppContext.BaseDirectory;
        // Where Claude's data folders go.
        public static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        public static string ClaudePath { get { return Path.Combine(LocalAppData, @"Microsoft\WindowsApps\claude-desktop.exe"); } }
        public static bool ClaudeFound { get { return File.Exists(ClaudePath); } }

        // ---------- one DandyPicker at a time ----------

        [DllImport("user32.dll")] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        // Holds the single-instance lock until disposed. Null if DandyPicker is already open, whose
        // window is brought forward instead.
        public static IDisposable TakeInstance()
        {
            bool first;
            var mutex = new Mutex(true, "DandyPicker.SingleInstance", out first);
            if (first) return mutex;
            mutex.Dispose();
            IntPtr h = FindWindow(null, Program.Title);
            if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
            return null;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr owner, string text, string title, uint type);

        // Says something when DandyPicker has no window of its own to say it in.
        public static void Alert(string text) { MessageBoxW(IntPtr.Zero, text, Program.Title, 0x30); }

        // Calls 'show' when another copy is started. Not needed here: that copy finds the window itself.
        public static void OnSecondInstance(Action show) { }

        // ---------- running-instance detection ----------

        // Each live Claude Desktop main process's id and data dir. 'known' (the profiles' folders)
        // isn't needed on Windows: the command line says which folder it is.
        public static Dictionary<int, string> RunningClaudes(string defaultDir, IEnumerable<string> known)
        {
            var set = new Dictionary<int, string>();
            try
            {
                using (var q = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process WHERE Name='Claude.exe' OR Name='claude-desktop.exe'"))
                {
                    foreach (ManagementObject pr in q.Get())
                    {
                        string cmd = pr["CommandLine"] as string;
                        string exe = pr["ExecutablePath"] as string;
                        if (string.IsNullOrEmpty(cmd) || cmd.Contains("--type=")) continue;     // Chromium child process
                        if (exe == null || exe.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) < 0) continue; // Claude Code CLI etc.
                        var m = Regex.Match(cmd, "--user-data-dir=(?:\"([^\"]+)\"|(\\S+))");
                        string dir = !m.Success ? defaultDir : (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                        set[(int)(uint)pr["ProcessId"]] = Trim(dir);
                    }
                }
            }
            catch { }
            return set;
        }

        // Each open chat runs a Claude Code process that resumes (or starts) its transcript.
        public static List<OpenChat> OpenChats(ICollection<string> dataDirs)
        {
            var list = new List<OpenChat>();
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
                        // The path may be the package's private copy, so only the folder's name counts.
                        var exe = Regex.Match(cmd, @"Roaming[\\/]([^\\/]+)[\\/]claude-code[\\/]", RegexOptions.IgnoreCase);
                        list.Add(new OpenChat
                        {
                            Transcript = id.Groups[1].Value,
                            DataDir = exe.Success ? dataDirs.LastOrDefault(d => SamePath(Path.GetFileName(d), exe.Groups[1].Value)) : null,
                        });
                    }
                }
            }
            catch { }
            return list;
        }

        // ---------- starting and closing Claude ----------

        public static void StartClaude(string dataDir, string link)
        {
            var args = new List<string>();
            if (dataDir != null) args.Add("--user-data-dir=\"" + dataDir + "\"");
            if (link != null) args.Add("\"" + link + "\"");
            Process.Start(new ProcessStartInfo(ClaudePath, string.Join(" ", args))
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            });
        }

        public static void AskToClose(Process p) { p.CloseMainWindow(); }

        // ---------- folders and files ----------

        // Claude is a packaged (MSIX) app, so Windows may keep a profile's files in the package's
        // private copy of AppData instead of the real folder. These are where that copy would be.
        public static List<string> PrivateCopies(string dataDir)
        {
            var list = new List<string>();
            try
            {
                foreach (var pk in Directory.GetDirectories(Path.Combine(LocalAppData, "Packages"), "Claude_*"))
                {
                    var roaming = Path.Combine(pk, "LocalCache", "Roaming");
                    if (Directory.Exists(roaming)) list.Add(Path.Combine(roaming, Path.GetFileName(Trim(dataDir))));
                }
            }
            catch { }
            return list;
        }

        public static void OpenFolder(string dir) { Process.Start("explorer.exe", "\"" + dir + "\""); }

        // Shows the file in its folder, selected.
        public static void Reveal(string file) { Process.Start("explorer.exe", "/select,\"" + file + "\""); }

        // Makes 'name' on the desktop, which opens the Claude with this data folder (null: the default).
        public static void CreateShortcut(string name, string dataDir)
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name + ".lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic lnk = shell.CreateShortcut(path);
            lnk.TargetPath = ClaudePath;
            if (dataDir != null) lnk.Arguments = "--user-data-dir=\"" + dataDir + "\"";
            lnk.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string icon = Path.Combine(AppContext.BaseDirectory, "claude.ico");
            if (File.Exists(icon)) lnk.IconLocation = icon;
            lnk.Save();
        }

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

        public static bool HardLink(string newFile, string existingFile) { return CreateHardLink(newFile, existingFile, IntPtr.Zero); }

        // The same for two names of one file (hard links). Null if it can't be read.
        public static string FileIdentity(string path)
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

        // Windows' own SQLite.
        public static void InitSqlite() { SQLitePCL.Batteries_V2.Init(); }

        // ---------- Claude's encryption ----------

        // The profile's key, kept in "Local State" and protected by Windows for this user.
        public static byte[] ReadKey(string localState)
        {
            if (!File.Exists(localState)) throw new Exception("Couldn't find this profile's Local State file.");
            string text;
            using (var s = new FileStream(localState, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(s)) text = r.ReadToEnd();
            using (var doc = JsonDocument.Parse(text))
            {
                string b64 = doc.RootElement.GetProperty("os_crypt").GetProperty("encrypted_key").GetString();
                byte[] blob = Convert.FromBase64String(b64);
                if (blob.Length < 5 || Encoding.ASCII.GetString(blob, 0, 5) != "DPAPI") throw new Exception("This profile's cookie key is in a format DandyPicker doesn't know.");
                return ProtectedData.Unprotect(blob.Skip(5).ToArray(), null, DataProtectionScope.CurrentUser);
            }
        }

        // Decrypts a value that starts with v10 or v11 (AES-256-GCM). Null if it's too short to be one.
        public static byte[] Decrypt(byte[] value, byte[] key)
        {
            if (value.Length < 3 + 12 + 16) return null;
            byte[] nonce = value.Skip(3).Take(12).ToArray();
            byte[] cipher = value.Skip(15).Take(value.Length - 15 - 16).ToArray();
            byte[] tag = value.Skip(value.Length - 16).ToArray();
            byte[] plain = new byte[cipher.Length];
            using (var gcm = new AesGcm(key, 16)) gcm.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
    }
}
