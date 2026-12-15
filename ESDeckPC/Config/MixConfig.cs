using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace ESDeckPC
{
    // ------------------------------------------------------------------
    // Mix mode config -- config/mix/<name>.json on the SD card, mirrors
    // ESDeck's ui_mix.h. Pages aren't copied in: each entry refers to a
    // page of another mode's config (by file and page name), so editing
    // that page in its own editor shows up in Mix too.
    //
    //   mode      "deck" / "monitor" / "media" / "touchpad"
    //   config    file name under config/<mode>
    //   page      Deck / Monitor page name, "@clock" = Monitor's Clock;
    //             not used for Media / Touchpad (one page each)
    //   side_icon optional; empty = the page's own side icon
    // ------------------------------------------------------------------

    public class MixConfig
    {
        /// <summary>Must match MIX_MAX_PAGES in ui_mix.h.</summary>
        public const int MaxPages = 16;

        // Settings page's own bg_image/side_icon while in Mix
        [JsonProperty("settings")]
        public MixSettingsCfg Settings { get; set; } = new MixSettingsCfg();

        [JsonProperty("pages")]
        public List<MixPageCfg> Pages { get; set; } = new List<MixPageCfg>();
    }

    public class MixSettingsCfg
    {
        [JsonProperty("bg_image")]
        public string BgImage { get; set; } = "";

        // filename only, under assets/side_icons; empty = gear glyph
        [JsonProperty("side_icon")]
        public string SideIcon { get; set; } = "";
    }

    public class MixPageCfg
    {
        public const string ModeDeck = "deck";
        public const string ModeMonitor = "monitor";
        public const string ModeMedia = "media";
        public const string ModeTouchpad = "touchpad";
        public const string ClockPage = "@clock";

        public static readonly string[] Modes = { ModeDeck, ModeMonitor, ModeMedia, ModeTouchpad };

        [JsonProperty("mode")]
        public string Mode { get; set; } = ModeDeck;

        [JsonProperty("config")]
        public string Config { get; set; } = "";

        [JsonProperty("page", NullValueHandling = NullValueHandling.Ignore)]
        public string Page { get; set; }

        [JsonProperty("side_icon", NullValueHandling = NullValueHandling.Ignore)]
        public string SideIcon { get; set; }

        /// <summary>Deck / Monitor entries pick a page; Media / Touchpad are one page.</summary>
        [JsonIgnore]
        public bool HasPages => Mode == ModeDeck || Mode == ModeMonitor;
    }

    /// <summary>
    /// What a Mix entry refers to, read from the SD card (root = the card's
    /// root folder, the one holding config\ and assets\). Everything here
    /// tolerates missing / broken files: they just list nothing.
    /// </summary>
    public static class MixRefs
    {
        public static string ConfigDir(string root, string mode) =>
            string.IsNullOrEmpty(root) ? null : Path.Combine(root, "config", mode);

        public static string ConfigPath(string root, MixPageCfg p) =>
            string.IsNullOrEmpty(root) || string.IsNullOrEmpty(p?.Config) ? null
                : Path.Combine(root, "config", p.Mode ?? "", p.Config);

        /// <summary>*.json under config/&lt;mode&gt;, sorted.</summary>
        public static List<string> ListConfigs(string root, string mode)
        {
            var dir = ConfigDir(root, mode);
            if (dir == null || !Directory.Exists(dir)) return new List<string>();
            try
            {
                return Directory.GetFiles(dir, "*.json")
                                .Select(Path.GetFileName)
                                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                                .ToList();
            }
            catch { return new List<string>(); }
        }

        public static T Load<T>(string path) where T : class
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try { return JsonConvert.DeserializeObject<T>(File.ReadAllText(path)); }
            catch { return null; }
        }

        /// <summary>Page choices for a Deck / Monitor config ("@clock" first for
        /// Monitor); empty for Media / Touchpad or an unreadable file.</summary>
        public static List<string> ListPages(string root, MixPageCfg p)
        {
            var list = new List<string>();
            if (p == null) return list;
            if (p.Mode == MixPageCfg.ModeDeck)
            {
                var cfg = Load<DeckConfig>(ConfigPath(root, p));
                if (cfg?.Pages != null) list.AddRange(cfg.Pages.Select(x => x.Name ?? ""));
            }
            else if (p.Mode == MixPageCfg.ModeMonitor)
            {
                var cfg = Load<MonitorConfig>(ConfigPath(root, p));
                if (cfg != null)
                {
                    list.Add(MixPageCfg.ClockPage);
                    if (cfg.Pages != null) list.AddRange(cfg.Pages.Select(x => x.Name ?? ""));
                }
            }
            return list;
        }

        /// <summary>
        /// Same check the device makes: the file is there and (Deck / Monitor)
        /// has the page. null if fine, else why not.
        /// </summary>
        public static string Problem(string root, MixPageCfg p)
        {
            if (string.IsNullOrEmpty(root)) return "SD card folder unknown";
            if (string.IsNullOrEmpty(p.Config)) return "no config picked";
            if (!File.Exists(ConfigPath(root, p))) return $"{p.Config} not found";
            if (!p.HasPages) return null;
            if (string.IsNullOrEmpty(p.Page)) return "no page picked";
            if (!ListPages(root, p).Contains(p.Page)) return $"no page \"{p.Page}\" in {p.Config}";
            return null;
        }

        /// <summary>Sidebar text when there's no icon: page name / Clock / mode.</summary>
        public static string Label(MixPageCfg p)
        {
            if (p.Mode == MixPageCfg.ModeMedia) return "Media";
            if (p.Mode == MixPageCfg.ModeTouchpad) return "Touchpad";
            if (p.Page == MixPageCfg.ClockPage) return "Clock";
            return string.IsNullOrEmpty(p.Page) ? "?" : p.Page;
        }

        /// <summary>The side icon the device shows: the entry's own, else the
        /// referenced page's (Deck page / Monitor page / Monitor Clock).</summary>
        public static string EffectiveSideIcon(string root, MixPageCfg p)
        {
            if (!string.IsNullOrEmpty(p.SideIcon)) return p.SideIcon;
            if (p.Mode == MixPageCfg.ModeDeck)
            {
                var cfg = Load<DeckConfig>(ConfigPath(root, p));
                return cfg?.Pages?.FirstOrDefault(x => x.Name == p.Page)?.SideIcon ?? "";
            }
            if (p.Mode == MixPageCfg.ModeMonitor)
            {
                var cfg = Load<MonitorConfig>(ConfigPath(root, p));
                if (cfg == null) return "";
                if (p.Page == MixPageCfg.ClockPage) return cfg.Clock?.SideIcon ?? "";
                return cfg.Pages?.FirstOrDefault(x => x.Name == p.Page)?.SideIcon ?? "";
            }
            return "";
        }
    }
}
