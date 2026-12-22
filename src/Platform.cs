using System;
using System.Collections.Generic;
using System.IO;

namespace DandyPicker
{
    // What differs between Windows and Linux: finding and starting Claude, seeing which profiles are
    // running, folders, shortcuts, and how Claude's sign-in is encrypted. The rest of the app calls
    // Platform and doesn't need to know which one it's on. This file is shared; the other half is in
    // Platform.Windows.cs or Platform.Linux.cs, and only one of those is built (see DandyPicker.csproj).
    static partial class Platform
    {
        // A folder path without the slash at its end.
        public static string Trim(string dir) { return Path.TrimEndingDirectorySeparator(dir ?? ""); }

        public static bool SamePath(string a, string b) { return string.Equals(a, b, PathComparison); }

        // Whether 'path' is somewhere below 'dir'.
        public static bool IsUnder(string path, string dir)
        {
            return path.StartsWith(Trim(dir) + Path.DirectorySeparatorChar, PathComparison);
        }
    }

    // A Claude Code chat that's open in Claude: its transcript, and the data folder of the Claude
    // it's running in (null when that can't be told).
    class OpenChat
    {
        public string Transcript, DataDir;
    }
}
