using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ESDeckPC
{
    // ------------------------------------------------------------------
    // Mix mode config -- config/mix/<name>.json on the SD card, mirrors
    // ESDeck's ui_mix.h. The file holds every page itself (it doesn't use
    // the other modes' configs); a page is that mode's own page object plus
    // "type":
    //
    //   deck      a Deck page       (name, bg_image, side_icon, buttons)
    //   monitor   a Monitor page    (name, bg_image, side_icon, cells)
    //   clock     Monitor's Clock   (bg_image, side_icon, fonts, colors...)
    //   media     Media player card (name, bg_image, side_icon)
    //   touchpad  Touchpad          (name, bg_image, side_icon)
    //
    // Images come from the SD card's assets folders, same as the other
    // modes. One Clock per Mix (the device shows a second one with the
    // first one's look).
    // ------------------------------------------------------------------

    public class MixConfig
    {
        /// <summary>Must match MIX_MAX_PAGES in ui_mix.h.</summary>
        public const int MaxPages = 16;

        // Settings page's own bg_image/side_icon while in Mix
        [JsonProperty("settings")]
        public MixSettingsCfg Settings { get; set; } = new MixSettingsCfg();

        [JsonProperty("pages")]
        public List<MixPage> Pages { get; set; } = new List<MixPage>();
    }

    public class MixSettingsCfg
    {
        [JsonProperty("bg_image")]
        public string BgImage { get; set; } = "";

        // filename only, under assets/side_icons; empty = gear glyph
        [JsonProperty("side_icon")]
        public string SideIcon { get; set; } = "";
    }

    /// <summary>Media / Touchpad page in a Mix: just its background.</summary>
    public class MixPlainPage
    {
        // empty = the type's name on the sidebar
        [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }

        [JsonProperty("bg_image")]
        public string BgImage { get; set; } = "";

        [JsonProperty("side_icon")]
        public string SideIcon { get; set; } = "";
    }

    /// <summary>
    /// One page of a Mix: Type plus the matching page object (the others
    /// stay null). Saved as that object's JSON with "type" first.
    /// </summary>
    [JsonConverter(typeof(MixPageConverter))]
    public class MixPage
    {
        public const string TypeDeck = "deck";
        public const string TypeMonitor = "monitor";
        public const string TypeClock = "clock";
        public const string TypeMedia = "media";
        public const string TypeTouchpad = "touchpad";

        public string Type { get; set; }

        public DeckPage Deck { get; set; }              // TypeDeck
        public MonitorPageCfg Monitor { get; set; }     // TypeMonitor
        public MonitorClockCfg Clock { get; set; }      // TypeClock
        public MixPlainPage Plain { get; set; }         // TypeMedia / TypeTouchpad

        /// <summary>A type this version doesn't know, kept as read so saving doesn't drop it.</summary>
        public JObject Unknown { get; set; }

        public static MixPage NewDeck(string name) =>
            new MixPage { Type = TypeDeck, Deck = new DeckPage { Name = name } };
        public static MixPage NewMonitor(string name) =>
            new MixPage { Type = TypeMonitor, Monitor = new MonitorPageCfg { Name = name } };
        public static MixPage NewClock() =>
            new MixPage { Type = TypeClock, Clock = new MonitorClockCfg() };
        public static MixPage NewMedia() =>
            new MixPage { Type = TypeMedia, Plain = new MixPlainPage() };
        public static MixPage NewTouchpad() =>
            new MixPage { Type = TypeTouchpad, Plain = new MixPlainPage() };

        public static string TypeName(string type)
        {
            switch (type)
            {
                case TypeDeck: return "Deck";
                case TypeMonitor: return "Monitor";
                case TypeClock: return "Clock";
                case TypeMedia: return "Media";
                case TypeTouchpad: return "Touchpad";
                default: return type ?? "?";
            }
        }

        /// <summary>Sidebar side icon (under assets/side_icons), "" = text.</summary>
        [JsonIgnore]
        public string SideIcon
        {
            get
            {
                if (Deck != null) return Deck.SideIcon ?? "";
                if (Monitor != null) return Monitor.SideIcon ?? "";
                if (Clock != null) return Clock.SideIcon ?? "";
                if (Plain != null) return Plain.SideIcon ?? "";
                return (string)Unknown?["side_icon"] ?? "";
            }
            set
            {
                if (Deck != null) Deck.SideIcon = value ?? "";
                else if (Monitor != null) Monitor.SideIcon = value ?? "";
                else if (Clock != null) Clock.SideIcon = value ?? "";
                else if (Plain != null) Plain.SideIcon = value ?? "";
            }
        }

        /// <summary>Sidebar text when there's no side icon (same rule as the device).</summary>
        [JsonIgnore]
        public string Label
        {
            get
            {
                string name = Deck?.Name ?? Monitor?.Name ?? Plain?.Name ?? (string)Unknown?["name"];
                return string.IsNullOrEmpty(name) ? TypeName(Type) : name;
            }
        }
    }

    internal class MixPageConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(MixPage);

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            var page = (MixPage)value;
            object content = (object)page.Deck ?? (object)page.Monitor ?? (object)page.Clock ?? page.Plain;
            JObject body = content != null ? JObject.FromObject(content, serializer)
                                           : (JObject)page.Unknown?.DeepClone() ?? new JObject();
            body.Remove("type");
            var o = new JObject();
            if (!string.IsNullOrEmpty(page.Type)) o["type"] = page.Type;
            foreach (var prop in body.Properties()) o.Add(prop.Name, prop.Value);
            o.WriteTo(writer);
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null) return null;
            var o = JObject.Load(reader);
            var page = new MixPage { Type = (string)o["type"] ?? "" };
            switch (page.Type)
            {
                case MixPage.TypeDeck:
                    page.Deck = o.ToObject<DeckPage>(serializer) ?? new DeckPage();
                    if (page.Deck.Buttons == null) page.Deck.Buttons = new List<DeckButton>();
                    break;
                case MixPage.TypeMonitor:
                    page.Monitor = o.ToObject<MonitorPageCfg>(serializer) ?? new MonitorPageCfg();
                    break;
                case MixPage.TypeClock:
                    page.Clock = o.ToObject<MonitorClockCfg>(serializer) ?? new MonitorClockCfg();
                    break;
                case MixPage.TypeMedia:
                case MixPage.TypeTouchpad:
                    page.Plain = o.ToObject<MixPlainPage>(serializer) ?? new MixPlainPage();
                    break;
                default:
                    page.Unknown = o;
                    break;
            }
            return page;
        }
    }
}
