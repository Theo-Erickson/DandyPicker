// DandyPicker
// Runs several Claude Desktop instances side by side, each with its own data
// folder (and therefore its own signed-in account), via Electron's
// --user-data-dir switch. Profiles live in profiles.json (in Platform.StateDir).
// Removing a profile here never deletes its data folder.
//
// Build with build.cmd, or build.sh on Linux (needs the .NET 10 SDK).

using System;
using System.IO;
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

        public static string LogPath { get { return Path.Combine(Platform.StateDir, "dandypicker-error.log"); } }

        static bool restart;

        // Closes DandyPicker and starts the .exe again (after an update). The new copy starts once
        // this one has let go of the single-instance lock.
        public static void Restart(Window main)
        {
            restart = true;
            main.Close();
        }


        [STAThread]
        static void Main(string[] args)
        {
            DemoUsage = Array.IndexOf(args, "--demo-usage") >= 0;
            string link = Links.FromArgs(args);                  // we were started to open a claude:// link
            if (link == null && Links.IsLinkStart(args)) return;   // ...but not one that's safe to pass on
            using (var instance = Platform.TakeInstance())
            {
                if (instance == null)   // already open, and brought forward
                {
                    if (link != null && !Links.SendToOpen(link))
                        Platform.Alert("The DandyPicker that's open didn't take the claude:// link. Close it, then click the link again.");
                    return;
                }

                AppBuilder.Configure<App>()
                    .UsePlatformDetect()
                    // A Linux system can have no fonts at all, and Avalonia won't start without a default.
                    .With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = OperatingSystem.IsLinux() ? Ui.UiFont.ToString() : null })
                    .With(new Win32PlatformOptions { OverlayPopups = true })
                    .With(new X11PlatformOptions { OverlayPopups = true, WmClass = "dandypicker" })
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
                    Platform.OnSecondInstance(() => Dispatcher.UIThread.Post(() =>
                    {
                        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                        w.Activate();
                    }));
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
