// DandyPicker
// Runs several Claude Desktop instances side by side, each with its own data
// folder (and therefore its own signed-in account), via Electron's
// --user-data-dir switch. Profiles live in profiles.json next to the .exe.
// Removing a profile here never deletes its data folder.
//
// Build with build.cmd (needs the .NET 10 SDK).

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DandyPicker
{
    class App : Application
    {
        public override void Initialize() { AppTheme.Init(this); }
    }

    static class Program
    {
        public const string Title = "DandyPicker";

        // --demo-usage: show made-up usage, without reading any sign-in (for trying the look).
        public static bool DemoUsage;

        public static string LogPath { get { return Path.Combine(AppContext.BaseDirectory, "dandypicker-error.log"); } }

        static bool restart;

        // Closes DandyPicker and starts the .exe again (after an update). The new copy starts once
        // this one has let go of the single-instance lock.
        public static void Restart(Window main)
        {
            restart = true;
            main.Close();
        }

        [DllImport("user32.dll")] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr owner, string text, string title, uint type);

        [STAThread]
        static void Main(string[] args)
        {
            DemoUsage = Array.IndexOf(args, "--demo-usage") >= 0;
            string link = Links.FromArgs(args);                  // Windows started us to open a claude:// link
            if (link == null && Links.IsLinkStart(args)) return;   // ...but not one that's safe to pass on
            bool first;
            using (var mutex = new Mutex(true, "DandyPicker.SingleInstance", out first))
            {
                if (!first)
                {
                    // Already open: bring that window forward instead of opening a second one.
                    IntPtr h = FindWindow(null, Title);
                    if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
                    if (link != null && !Links.SendToOpen(link))
                        MessageBoxW(IntPtr.Zero, "The DandyPicker that's open didn't take the claude:// link. Close it, then click the link again.", Title, 0x30);
                    return;
                }

                AppBuilder.Configure<App>()
                    .UsePlatformDetect()
                    .With(new Win32PlatformOptions { OverlayPopups = true })
                    .SetupWithoutStarting();
                Updater.CleanUp();   // the .exe an update moved aside
                Dispatcher.UIThread.UnhandledException += (s, e) =>
                {
                    Report(e.Exception);
                    e.Handled = true;
                };
                try
                {
                    var w = new MainWindow(link);
                    var done = new CancellationTokenSource();
                    w.Closed += delegate { done.Cancel(); };
                    Links.Listen(l => Dispatcher.UIThread.Post(() => w.LinkArrived(l)), done.Token);
                    w.Show();
                    Dispatcher.UIThread.MainLoop(done.Token);
                }
                catch (Exception e)
                {
                    Report(e);
                }
            }
            if (restart)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = true }); } catch { }
            }
        }

        // Anything unexpected: write it to the log and say where, so it can be fixed.
        public static void Report(Exception e)
        {
            try { File.AppendAllText(LogPath, DateTime.Now + "\n" + e + "\n\n"); } catch { }
            try { Dialogs.Info(null, "Something went wrong", e.Message + "\n\nDetails were saved to:\n" + LogPath); } catch { }
        }
    }
}
