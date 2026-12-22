using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DandyPicker
{
    static partial class Platform
    {
        public const string Name = "Linux";
        public const string KeyOwner = "the key in your desktop keyring";
        public const string ShortcutLabel = "Add to app menu", ShortcutPlace = "It's in your app menu as ";
        public const string TitleNote = " · X11 sessions only";
        public static readonly bool CanUpdate = false;   // the updater fetches and builds the Windows .exe
        public const int CloseWaitMs = 8000;

        public const StringComparison PathComparison = StringComparison.Ordinal;
        public static readonly StringComparer PathComparer = StringComparer.Ordinal;

        static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Where Claude's data folders go: $XDG_CONFIG_HOME, or ~/.config.
        public static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        // Where profiles.json, settings.json and the logs go. The app itself may be somewhere
        // only root can write.
        public static readonly string StateDir = MakeDir(Path.Combine(AppData, "DandyPicker"));

        static string MakeDir(string dir)
        {
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        // ---------- finding programs ----------

        internal static string Find(string program)
        {
            var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
                .Concat(new[] { "/usr/bin", "/usr/local/bin", Path.Combine(Home, ".local", "bin") });   // an app menu's PATH can be short
            return dirs.Where(d => d.StartsWith('/')).Select(d => Path.Combine(d, program)).FirstOrDefault(File.Exists);
        }

        // DANDYPICKER_CLAUDE points at a Claude Desktop that isn't on the PATH, such as an AppImage.
        public static string ClaudePath
        {
            get
            {
                var set = Environment.GetEnvironmentVariable("DANDYPICKER_CLAUDE");
                return !string.IsNullOrEmpty(set) ? set : Find("claude-desktop") ?? "/usr/bin/claude-desktop";
            }
        }
        public static bool ClaudeFound { get { return File.Exists(ClaudePath); } }

        public static string ClaudeCli { get { return Find("claude") ?? "claude"; } }

        // Starts a program that outlives DandyPicker, even one started from a terminal.
        static void StartDetached(string program, params string[] args)
        {
            string setsid = Find("setsid");
            var psi = new ProcessStartInfo(setsid ?? program) { UseShellExecute = false, WorkingDirectory = Home };
            if (setsid != null) { psi.ArgumentList.Add("--fork"); psi.ArgumentList.Add(program); }
            foreach (var a in args) psi.ArgumentList.Add(a);
            using (Process.Start(psi)) { }
        }

        // ---------- one DandyPicker at a time ----------

        static string PipeName { get { return "dandypicker-" + Environment.UserName; } }

        // Holds the single-instance lock until disposed. Null if DandyPicker is already open, which
        // is asked to come forward instead.
        public static IDisposable TakeInstance()
        {
            try { return new FileStream(Path.Combine(StateDir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                try { using (var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly)) c.Connect(2000); } catch { }
                return null;
            }
        }

        // Says something when DandyPicker has no window of its own to say it in.
        public static void Alert(string text)
        {
            Console.Error.WriteLine(text);
            try { StartDetached("notify-send", "--app-name=DandyPicker", "DandyPicker", text); } catch { }
        }

        // Calls 'show' (on a background thread) when another copy is started.
        public static void OnSecondInstance(Action show)
        {
            Task.Run(async () =>
            {
                try
                {
                    while (true)
                        using (var s = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                        {
                            await s.WaitForConnectionAsync();
                            show();
                        }
                }
                catch { }
            });
        }

        // ---------- running-instance detection ----------

        // Each live Claude Desktop main process's id and data dir. Claude rewrites its command line, so
        // a folder with a space in it can't be read back from there. Instead, each data folder in use
        // has a SingletonLock link to "<computer>-<process id>", which is what Claude itself goes by.
        public static Dictionary<int, string> RunningClaudes(string defaultDir, IEnumerable<string> known)
        {
            var set = new Dictionary<int, string>();
            foreach (var dir in known.Append(defaultDir).Select(Trim).Distinct())
            {
                try
                {
                    string to = new FileInfo(Path.Combine(dir, "SingletonLock")).LinkTarget;
                    int pid;
                    if (to == null || !int.TryParse(to.Substring(to.LastIndexOf('-') + 1), out pid)) continue;
                    // A crash leaves the link behind, and its process id may be something else's by now.
                    if (string.Join(" ", CommandLine(pid)).Contains("claude", StringComparison.OrdinalIgnoreCase)) set[pid] = dir;
                }
                catch { }
            }
            return set;
        }

        static string[] CommandLine(int pid)
        {
            try { return File.ReadAllText("/proc/" + pid + "/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries); }
            catch { return new string[0]; }
        }

        static int ParentOf(int pid)
        {
            try
            {
                // "pid (name) state parent ...": the name can have spaces and brackets of its own
                string s = File.ReadAllText("/proc/" + pid + "/stat");
                return int.Parse(s.Substring(s.LastIndexOf(')') + 2).Split(' ')[1]);
            }
            catch { return 0; }
        }

        // Each open chat runs a Claude Code process that resumes (or starts) its transcript, somewhere
        // below the Claude it belongs to.
        public static List<OpenChat> OpenChats(ICollection<string> dataDirs)
        {
            var list = new List<OpenChat>();
            var claudes = RunningClaudes(Path.Combine(AppData, "Claude"), dataDirs);
            string[] procs;
            try { procs = Directory.GetDirectories("/proc"); } catch { return list; }
            foreach (var d in procs)
            {
                int pid;
                if (!int.TryParse(Path.GetFileName(d), out pid)) continue;
                string cmd = string.Join(" ", CommandLine(pid));
                if (!cmd.Contains("claude")) continue;
                var id = Regex.Match(cmd, "--(?:resume|session-id)[= ]([0-9a-f-]{36})");
                if (!id.Success) continue;
                string dir = null;
                for (int up = pid, i = 0; up > 1 && i < 20 && dir == null; up = ParentOf(up), i++) claudes.TryGetValue(up, out dir);
                list.Add(new OpenChat { Transcript = id.Groups[1].Value, DataDir = dir });
            }
            return list;
        }

        // ---------- starting and closing Claude ----------

        public static void StartClaude(string dataDir, string link)
        {
            var args = new List<string>();
            if (dataDir != null) args.Add("--user-data-dir=" + dataDir);
            if (link != null) args.Add(link);
            StartDetached(ClaudePath, args.ToArray());
        }

        [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);
        const int SIGTERM = 15;

        public static void AskToClose(Process p) { kill(p.Id, SIGTERM); }

        // ---------- folders and files ----------

        public static List<string> PrivateCopies(string dataDir) { return new List<string>(); }

        public static void OpenFolder(string dir) { StartDetached("xdg-open", dir); }

        // Shows the file in its folder, selected if the file manager can; else just opens the folder.
        public static void Reveal(string file)
        {
            try
            {
                var psi = new ProcessStartInfo("dbus-send") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "--session", "--print-reply", "--reply-timeout=3000", "--dest=org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                                          "org.freedesktop.FileManager1.ShowItems", "array:string:" + new Uri(file).AbsoluteUri.Replace(",", "%2C"), "string:" }) psi.ArgumentList.Add(a);
                using (var p = Process.Start(psi))
                    if (p.WaitForExit(4000) && p.ExitCode == 0) return;
            }
            catch { }
            OpenFolder(Path.GetDirectoryName(file));
        }

        // Adds 'name' to the app menu, which opens the Claude with this data folder (null: the default).
        public static void CreateShortcut(string name, string dataDir)
        {
            string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "applications");
            Directory.CreateDirectory(apps);
            string file = "dandypicker-" + Regex.Replace(name, "[^A-Za-z0-9_-]+", "-").Trim('-') + ".desktop";
            string exec = ExecArg(ClaudePath) + (dataDir != null ? " " + ExecArg("--user-data-dir=" + dataDir) : "");
            File.WriteAllText(Path.Combine(apps, file),
                "[Desktop Entry]\nType=Application\nName=" + Value(name) + "\nComment=Claude Desktop, opened by DandyPicker\n" +
                "Exec=" + Value(exec) + "\nIcon=claude-desktop\nTerminal=false\nCategories=Utility;Development;\n", new UTF8Encoding(false));
        }

        // A .desktop file's Exec value for running 'program' with these arguments.
        internal static string DesktopExec(string program, params string[] args) { return Value(string.Join(" ", args.Prepend(program).Select(ExecArg))); }

        // One argument of a .desktop file's Exec line, quoted as the Desktop Entry spec asks.
        static string ExecArg(string s) { return "\"" + Regex.Replace(s, "([\"`$\\\\])", "\\$1").Replace("%", "%%") + "\""; }
        // ...and then any value in the file has its own escapes.
        static string Value(string s) { return s.Replace("\\", "\\\\").Replace("\n", " "); }

        [DllImport("libc", SetLastError = true)] static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string made);
        [DllImport("libc", SetLastError = true)] static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buf);

        public static bool HardLink(string newFile, string existingFile) { return link(existingFile, newFile) == 0; }

        // The same for two names of one file (hard links). Null if it can't be read.
        public static string FileIdentity(string path)
        {
            var b = new byte[256];   // struct statx, laid out the same on every processor
            const int AT_FDCWD = -100;
            const uint STATX_INO = 0x100;
            if (statx(AT_FDCWD, path, 0, STATX_INO, b) != 0) return null;
            return BitConverter.ToUInt32(b, 136) + ":" + BitConverter.ToUInt32(b, 140) + ":" + BitConverter.ToUInt64(b, 32);
        }

        // The system's own SQLite. Its plain name, libsqlite3.so, only comes with developer packages on
        // most distros, so ask for the name every install has.
        public static void InitSqlite() { sqlite.Value.ToString(); }
        static readonly Lazy<bool> sqlite = new Lazy<bool>(() =>
        {
            NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
                (name, assembly, path) => name == "sqlite3" ? NativeLibrary.Load("libsqlite3.so.0") : IntPtr.Zero);
            SQLitePCL.Batteries_V2.Init();
            return true;
        });

        // ---------- Claude's encryption ----------
        //
        // As in Chromium on Linux: AES-128-CBC with a key made from a password. Values that start with
        // v11 use a password kept in the desktop keyring; v10 is for when there's no keyring, and its
        // password is the same everywhere.

        // The key is looked up when a value needs it: there's nothing in the profile's folder to read.
        public static byte[] ReadKey(string localState) { return new byte[0]; }

        public static byte[] Decrypt(byte[] value, byte[] key)
        {
            if (value.Length < 3 + 16 || (value.Length - 3) % 16 != 0) return null;
            string password = value[2] == (byte)'0' ? "peanuts" : KeyringPassword();
            byte[] k = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Encoding.ASCII.GetBytes("saltysalt"), 1, HashAlgorithmName.SHA1, 16);
            using (var aes = Aes.Create())
            {
                aes.Key = k;
                return aes.DecryptCbc(value.AsSpan(3), Enumerable.Repeat((byte)' ', 16).ToArray());
            }
        }

        [DllImport("libsecret-1.so.0")] static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
        [DllImport("libsecret-1.so.0")] static extern void secret_password_free(IntPtr password);
        [DllImport("libglib-2.0.so.0")] static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
        [DllImport("libglib-2.0.so.0")] static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
        [DllImport("libglib-2.0.so.0")] static extern void g_hash_table_unref(IntPtr table);
        [DllImport("libglib-2.0.so.0")] static extern void g_error_free(IntPtr error);

        // Claude's password in the keyring (GNOME Keyring, or anything else that speaks Secret Service).
        static string KeyringPassword()
        {
            IntPtr found, error, table = IntPtr.Zero;
            IntPtr k = Marshal.StringToCoTaskMemUTF8("application"), v = Marshal.StringToCoTaskMemUTF8("Claude");
            try
            {
                IntPtr glib = NativeLibrary.Load("libglib-2.0.so.0");
                table = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
                g_hash_table_insert(table, k, v);
                found = secret_password_lookupv_sync(IntPtr.Zero, table, IntPtr.Zero, out error);
            }
            catch (DllNotFoundException) { throw new Exception("Reading Claude's key needs libsecret, which isn't installed."); }
            finally
            {
                if (table != IntPtr.Zero) g_hash_table_unref(table);
                Marshal.FreeCoTaskMem(k); Marshal.FreeCoTaskMem(v);
            }
            if (error != IntPtr.Zero)
            {
                g_error_free(error);
                throw new Exception("Couldn't read Claude's key: your desktop keyring didn't answer.");
            }
            if (found == IntPtr.Zero) throw new Exception("Claude's key isn't in your desktop keyring. DandyPicker can read GNOME Keyring, but not KDE Wallet yet.");
            try { return Marshal.PtrToStringUTF8(found); }
            finally { secret_password_free(found); }
        }
    }
}
