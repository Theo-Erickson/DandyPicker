namespace DandyPicker
{
    // The titles of each running profile's Claude windows. How they're set is in
    // WindowTitles.Windows.cs and WindowTitles.Linux.cs.
    static partial class WindowTitles
    {
        public static string TitleOf(Profile p)
        {
            return string.IsNullOrWhiteSpace(p.windowTitle) ? "Claude (" + p.name + ")" : p.windowTitle.Trim();
        }
    }
}
