using System.IO;
using ESDeckPC.Properties;

namespace ESDeckPC
{
    /// <summary>
    /// Where the importers' Load / Browse dialogs start: the folder the last
    /// source file came from, kept in the user settings so it survives a
    /// restart. Needed because Windows' own "last folder" memory is shared
    /// with the Save dialogs, which point at the SD card -- after one save,
    /// the next Load would start on the card instead of the originals.
    /// One folder for images (Bg / Icon / Side Icon importers share it),
    /// one for videos (Boot Animation), one for firmware images (Firmware
    /// Update -- usually the ESP-IDF build folder), one for saved device
    /// logs (Device > Save Log).
    /// </summary>
    internal static class SourceDirs
    {
        public static string Image => Read(() => Settings.Default.LastImageSourceDir);
        public static string Video => Read(() => Settings.Default.LastVideoSourceDir);
        public static string Firmware => Read(() => Settings.Default.LastFirmwareDir);
        public static string Log => Read(() => Settings.Default.LastLogDir);

        // A broken settings file must never take a Load button down with it:
        // without a remembered folder Windows just picks its own.
        private static string Read(System.Func<string> get)
        {
            try { return Existing(get()); }
            catch { return ""; }
        }

        public static void RememberImage(string file) => Remember(file, dir => Settings.Default.LastImageSourceDir = dir);
        public static void RememberVideo(string file) => Remember(file, dir => Settings.Default.LastVideoSourceDir = dir);
        public static void RememberFirmware(string file) => Remember(file, dir => Settings.Default.LastFirmwareDir = dir);
        public static void RememberLog(string file) => Remember(file, dir => Settings.Default.LastLogDir = dir);

        private static void Remember(string file, System.Action<string> set)
        {
            string dir = Path.GetDirectoryName(file);
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                set(dir);
                Settings.Default.Save();
            }
            catch { /* settings file not writable: just don't remember */ }
        }

        private static string Existing(string dir) =>
            !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : "";
    }
}
