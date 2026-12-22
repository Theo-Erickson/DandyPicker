using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace DandyPicker
{
    // On Linux the app for a kind of link is a .desktop file named in mimeapps.list, and xdg-mime sets
    // it: no settings page to visit. Any app can set it, so Claude may take the links back (Reclaim).
    static partial class Links
    {
        const string DesktopFile = "dandypicker-links.desktop";
        const string Mime = "x-scheme-handler/" + Scheme;
        const string PreviousKey = "X-DandyPicker-Previous=";

        public static readonly bool NeedsSettings = false;
        public const string TurnOnNote = "Turn this off here before you remove DandyPicker, or Claude links may stop opening.";

        // A session id, as on Windows, differs between two copies started from different places.
        static string PipeScope { get { return Environment.UserName; } }

        static string AppsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "applications"); }
        }
        static string DesktopPath { get { return Path.Combine(AppsDir, DesktopFile); } }

        // Also run at every start while it's on, so the path stays right if DandyPicker moves.
        public static void Register()
        {
            string was = Default();
            if (was == DesktopFile || was.Length == 0) was = Previous();
            Directory.CreateDirectory(AppsDir);
            File.WriteAllText(DesktopPath,
                "[Desktop Entry]\nType=Application\nName=DandyPicker\nComment=Asks which Claude profile should open a link\n" +
                "Exec=" + Platform.DesktopExec(Environment.ProcessPath, Switch) + " %u\nTryExec=" + Environment.ProcessPath + "\nIcon=dandypicker\nTerminal=false\nNoDisplay=true\n" +
                // TryExec: desktops skip this file once DandyPicker is gone.
                "MimeType=" + Mime + ";\n" + PreviousKey + was + "\n", new UTF8Encoding(false));
            if (Default() != DesktopFile) XdgMime("default", DesktopFile, Mime);
            if (Default() != DesktopFile) throw new InvalidOperationException("Your desktop didn't accept DandyPicker as the app for claude:// links.");
        }

        // Gives the links back to the app that had them.
        public static void Unregister()
        {
            string was = Previous();
            if (was.Length > 0 && Default() == DesktopFile) XdgMime("default", was, Mime);
            File.Delete(DesktopPath);
        }

        // Takes the links again if Claude made itself the default, as apps can when they start.
        public static void Reclaim() { if (!IsDefault()) Register(); }

        public static bool IsDefault()
        {
            try { return File.Exists(DesktopPath) && Default() == DesktopFile; }
            catch { return false; }
        }

        // Only Windows has a page for this.
        public static void OpenWindowsSettings() { }

        static string Previous()
        {
            try { return File.ReadLines(DesktopPath).Where(l => l.StartsWith(PreviousKey)).Select(l => l.Substring(PreviousKey.Length).Trim()).FirstOrDefault() ?? ""; }
            catch (IOException) { return ""; }
        }

        static string Default() { return XdgMime("query", "default", Mime); }

        static string XdgMime(params string[] args)
        {
            string tool = Platform.Find("xdg-mime");
            if (tool == null) throw new InvalidOperationException("This needs xdg-mime. Install the xdg-utils package, then try again.");
            var psi = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi))
            {
                var text = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } throw new InvalidOperationException("xdg-mime didn't answer."); }
                return text.Result.Trim();
            }
        }
    }
}
