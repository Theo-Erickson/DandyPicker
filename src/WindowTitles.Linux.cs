using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DandyPicker
{
    // Retitles Claude's windows on X11. Update runs every few seconds, which also puts the title back
    // if Claude changes it. Under Wayland no app can see or rename another's windows, so there it
    // only reaches a Claude that's running through XWayland.
    static partial class WindowTitles
    {
        static IntPtr display;

        public static void Start()
        {
            try { if (display == IntPtr.Zero) display = XOpenDisplay(IntPtr.Zero); } catch (DllNotFoundException) { }
        }

        public static void Stop()
        {
            if (display != IntPtr.Zero) XCloseDisplay(display);
            display = IntPtr.Zero;
        }

        // Retitles the windows of these processes. Call on the UI thread.
        public static void Update(Dictionary<int, string> titlesByPid)
        {
            if (display == IntPtr.Zero || titlesByPid.Count == 0) return;
            foreach (var w in Longs(XDefaultRootWindow(display), "_NET_CLIENT_LIST"))
            {
                string title;
                var pid = Longs(w, "_NET_WM_PID");
                if (pid.Length == 0 || !titlesByPid.TryGetValue((int)pid[0], out title)) continue;
                if (Longs(w, "WM_TRANSIENT_FOR").Length > 0) continue;   // a dialog
                byte[] want = Encoding.UTF8.GetBytes(title);
                if (Read(w, "_NET_WM_NAME").SequenceEqual(want)) continue;
                IntPtr utf8 = Atom("UTF8_STRING");
                foreach (var name in new[] { "_NET_WM_NAME", "WM_NAME" }) XChangeProperty(display, w, Atom(name), utf8, 8, 0, want, want.Length);
            }
            XFlush(display);
        }

        static readonly Dictionary<string, IntPtr> atoms = new Dictionary<string, IntPtr>();

        static IntPtr Atom(string name)
        {
            IntPtr a;
            if (!atoms.TryGetValue(name, out a)) atoms[name] = a = XInternAtom(display, name, false);
            return a;
        }

        // A window property's bytes. Xlib gives 32-bit items as C longs, 8 bytes each here.
        static byte[] Read(IntPtr window, string property)
        {
            IntPtr type, items, left, data;
            int format;
            if (XGetWindowProperty(display, window, Atom(property), IntPtr.Zero, (IntPtr)4096, false, IntPtr.Zero, out type, out format, out items, out left, out data) != 0 || data == IntPtr.Zero)
                return new byte[0];
            var b = new byte[(int)items * (format == 32 ? IntPtr.Size : format / 8)];
            Marshal.Copy(data, b, 0, b.Length);
            XFree(data);
            return b;
        }

        static IntPtr[] Longs(IntPtr window, string property)
        {
            return MemoryMarshal.Cast<byte, IntPtr>(Read(window, property)).ToArray();
        }

        [DllImport("libX11.so.6")] static extern IntPtr XOpenDisplay(IntPtr name);
        [DllImport("libX11.so.6")] static extern int XCloseDisplay(IntPtr display);
        [DllImport("libX11.so.6")] static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport("libX11.so.6")] static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
        [DllImport("libX11.so.6")] static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr offset, IntPtr length, bool delete, IntPtr reqType,
            out IntPtr type, out int format, out IntPtr items, out IntPtr left, out IntPtr data);
        [DllImport("libX11.so.6")] static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type, int format, int mode, byte[] data, int count);
        [DllImport("libX11.so.6")] static extern int XFree(IntPtr data);
        [DllImport("libX11.so.6")] static extern int XFlush(IntPtr display);
    }
}
