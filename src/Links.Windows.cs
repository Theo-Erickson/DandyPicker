using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DandyPicker
{
    // Windows starts "DandyPicker.exe --link <url>" for each link once the user picks DandyPicker in
    // Windows' Default apps: Windows keeps that choice to itself, so it can't be made from here.
    static partial class Links
    {
        const string ProgId = App + "." + Scheme;
        const string ClassKey = @"Software\Classes\" + ProgId;
        const string AppKey = @"Software\" + App;
        const string CapabilitiesKey = AppKey + @"\Capabilities";
        const string RegisteredKey = @"Software\RegisteredApplications";

        public static readonly bool NeedsSettings = true;
        public const string TurnOnNote =
            "Windows wants you to confirm it: on the settings page that opens next, choose DandyPicker for CLAUDE.\n\n" +
            "Turn this off here before you delete DandyPicker.exe, or Claude links may stop opening.";

        static string PipeScope { get { return Process.GetCurrentProcess().SessionId.ToString(); } }

        // Windows won't let an app take links back by itself.
        public static void Reclaim() { }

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
