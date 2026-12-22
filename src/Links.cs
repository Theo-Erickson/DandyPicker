using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DandyPicker
{
    // Opening claude:// links. When the user turns it on, DandyPicker registers itself (for this
    // Windows user only) as an app that can open them. Windows then starts
    // "DandyPicker.exe --link <url>" for each one, once the user picks DandyPicker in Windows'
    // Default apps: Windows keeps that choice to itself, so it can't be made from here.
    // A second DandyPicker.exe hands its link to the one already open through a named pipe.
    static class Links
    {
        public const string Scheme = "claude";
        const string App = "DandyPicker";
        const string ProgId = App + "." + Scheme;
        const string ClassKey = @"Software\Classes\" + ProgId;
        const string AppKey = @"Software\" + App;
        const string CapabilitiesKey = AppKey + @"\Capabilities";
        const string RegisteredKey = @"Software\RegisteredApplications";
        const string Switch = "--link";
        const int MaxLength = 16000;

        static string PipeName { get { return App + ".Link." + Process.GetCurrentProcess().SessionId; } }

        // ---------- checking a link ----------

        // The link if it's safe to pass on, or null. Any website can send one, and it ends up on
        // Claude's command line: a quote, backslash or space could add switches there, and a real
        // URL has those percent-encoded.
        public static string Clean(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length > MaxLength || !text.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (char c in text)
                if (c <= ' ' || c > '~' || c == '"' || c == '\\') return null;
            return text;
        }

        // The link Windows started this .exe with, or null. Exactly "--link <url>": anything more
        // means the URL broke out of its quotes.
        public static string FromArgs(string[] args)
        {
            return args.Length == 2 && args[0] == Switch ? Clean(args[1]) : null;
        }

        public static bool IsLinkStart(string[] args) { return args.Length > 0 && args[0] == Switch; }

        // ---------- handing a link to the DandyPicker that's open ----------

        public static bool SendToOpen(string link)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly))
                {
                    pipe.Connect(5000);
                    var bytes = Encoding.UTF8.GetBytes(link);
                    pipe.Write(bytes, 0, bytes.Length);
                }
                return true;
            }
            catch { return false; }
        }

        // Calls 'got' (on a background thread) with each link another DandyPicker.exe sends.
        public static void Listen(Action<string> got, CancellationToken stop)
        {
            Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using (var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                        {
                            await pipe.WaitForConnectionAsync(stop);
                            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                            {
                                limit.CancelAfter(3000);
                                var buffer = new byte[MaxLength + 1];
                                int length = 0, n;
                                while (length < buffer.Length && (n = await pipe.ReadAsync(buffer.AsMemory(length), limit.Token)) > 0) length += n;
                                string link = Clean(Encoding.UTF8.GetString(buffer, 0, length));
                                if (link != null) got(link);
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch { try { await Task.Delay(500, stop); } catch { } }
                }
            });
        }

        // ---------- registering with Windows ----------

        // Also run at every start while it's on, so the path stays right if the .exe moves.
        public static void Register()
        {
            string exe = Environment.ProcessPath;
            using (var k = Registry.CurrentUser.CreateSubKey(ClassKey))
            {
                k.SetValue("", "Claude link");
                k.SetValue("URL Protocol", "");
                using (var a = k.CreateSubKey("Application")) a.SetValue("ApplicationName", App);
                using (var i = k.CreateSubKey("DefaultIcon")) i.SetValue("", "\"" + exe + "\",0");
                using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", "\"" + exe + "\" " + Switch + " \"%1\"");
            }
            using (var k = Registry.CurrentUser.CreateSubKey(CapabilitiesKey))
            {
                k.SetValue("ApplicationName", App);
                k.SetValue("ApplicationDescription", "Asks which Claude profile should open a link");
                using (var u = k.CreateSubKey("URLAssociations")) u.SetValue(Scheme, ProgId);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(RegisteredKey)) k.SetValue(App, CapabilitiesKey);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }

        public static void Unregister()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RegisteredKey, true)) k?.DeleteValue(App, false);
            Registry.CurrentUser.DeleteSubKeyTree(CapabilitiesKey, false);
            using (var k = Registry.CurrentUser.OpenSubKey(AppKey))
                if (k != null && k.SubKeyCount == 0 && k.ValueCount == 0) Registry.CurrentUser.DeleteSubKey(AppKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(ClassKey, false);
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }

        // Whether Windows opens claude:// links with DandyPicker right now.
        public static bool IsDefault()
        {
            uint n = 512;
            var id = new StringBuilder((int)n);
            return AssocQueryString(ASSOCF_IS_PROTOCOL, ASSOCSTR_PROGID, Scheme, null, id, ref n) == 0
                && string.Equals(id.ToString(), ProgId, StringComparison.OrdinalIgnoreCase);
        }

        // Windows' Default apps, at DandyPicker's page.
        public static void OpenWindowsSettings()
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + App) { UseShellExecute = true });
        }

        const int SHCNE_ASSOCCHANGED = 0x08000000;
        const uint ASSOCF_IS_PROTOCOL = 0x1000, ASSOCSTR_PROGID = 20;
        [DllImport("shell32.dll")] static extern void SHChangeNotify(int ev, uint flags, IntPtr a, IntPtr b);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
        static extern int AssocQueryString(uint flags, uint what, string assoc, string extra, StringBuilder result, ref uint length);
    }
}
