using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ESDeckPC.Properties;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ESDeckPC
{
    /// <summary>What a global hotkey does (FormM.RunHotkey).</summary>
    public enum HotkeyAction
    {
        SwitchMode,         // Mode = the UI mode
        StorageMode,        // Storage Mode (asks first, same as the menu)
        FinishStorage,      // eject the card(s) in Storage Mode -> the board restarts
        NextMode,
        PrevMode,
        FirmwareUpdate,     // pick a .bin, update (several targets: one after another)
        OpenEditor,         // Mode = whose editor
        OpenCurrentEditor,  // the editor of the mode the device is in
        ToggleWindow,       // ESDeckPC's main window: show / back to the tray
    }

    /// <summary>One user hotkey, kept in the user settings (Settings.Hotkeys,
    /// a json list) -- each PC has its own.</summary>
    public sealed class HotkeyBinding
    {
        public const int ModAlt = 0x1, ModCtrl = 0x2, ModShift = 0x4, ModWin = 0x8;

        [JsonProperty("mods")] public int Modifiers;
        [JsonProperty("key")] public int Key;   // Keys / virtual-key code
        [JsonProperty("action"), JsonConverter(typeof(StringEnumConverter))] public HotkeyAction Action;
        [JsonProperty("mode"), JsonConverter(typeof(StringEnumConverter))] public HidReceiver.EspMode Mode;
        [JsonProperty("target")] public string Target = "";       // USB serial, "" = every device
        [JsonProperty("target_name")] public string TargetName = "";   // its name when picked, for the list

        /// <summary>Acts on ESDecks, so it has a target; the rest run on the PC only.</summary>
        [JsonIgnore]
        public bool UsesDevice => Action != HotkeyAction.OpenEditor && Action != HotkeyAction.ToggleWindow;

        [JsonIgnore]
        public string KeyText => KeyName(Modifiers, Key);

        [JsonIgnore]
        public string ActionText => ActionName(Action, Mode);

        [JsonIgnore]
        public string TargetText => !UsesDevice ? "" : Target.Length == 0 ? "All devices"
                                  : TargetName.Length > 0 ? TargetName : "S/N " + Target;

        public HotkeyBinding Clone() => (HotkeyBinding)MemberwiseClone();

        public static string KeyName(int mods, int key)
        {
            var parts = new List<string>();
            if ((mods & ModCtrl) != 0) parts.Add("Ctrl");
            if ((mods & ModAlt) != 0) parts.Add("Alt");
            if ((mods & ModShift) != 0) parts.Add("Shift");
            if ((mods & ModWin) != 0) parts.Add("Win");
            if (key != 0) parts.Add(KeyLabel((Keys)key));
            return string.Join("+", parts);
        }

        private static string KeyLabel(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num" + (k - Keys.NumPad0);
            switch (k)
            {
                case Keys.OemMinus: return "-";
                case Keys.Oemplus: return "=";
                case Keys.Oemcomma: return ",";
                case Keys.OemPeriod: return ".";
                case Keys.OemQuestion: return "/";
                case Keys.OemSemicolon: return ";";
                case Keys.OemQuotes: return "'";
                case Keys.OemOpenBrackets: return "[";
                case Keys.OemCloseBrackets: return "]";
                case Keys.OemPipe: return "\\";
                case Keys.Oemtilde: return "`";
                default: return k.ToString();
            }
        }

        public static string ActionName(HotkeyAction a, HidReceiver.EspMode mode)
        {
            switch (a)
            {
                case HotkeyAction.SwitchMode: return "Mode: " + mode;
                case HotkeyAction.StorageMode: return "Mode: Storage";
                case HotkeyAction.FinishStorage: return "Finish Storage & Restart";
                case HotkeyAction.NextMode: return "Next mode";
                case HotkeyAction.PrevMode: return "Previous mode";
                case HotkeyAction.FirmwareUpdate: return "Firmware Update...";
                case HotkeyAction.OpenEditor: return mode + " Editor";
                case HotkeyAction.OpenCurrentEditor: return "Editor of the current mode";
                case HotkeyAction.ToggleWindow: return "Show / hide ESDeckPC";
                default: return a.ToString();
            }
        }

        // ---- user settings ----

        public static List<HotkeyBinding> Load()
        {
            try
            {
                string json = Settings.Default.Hotkeys;
                if (string.IsNullOrWhiteSpace(json)) return new List<HotkeyBinding>();
                return JsonConvert.DeserializeObject<List<HotkeyBinding>>(json) ?? new List<HotkeyBinding>();
            }
            catch { return new List<HotkeyBinding>(); }   // broken setting: start empty rather than not start
        }

        public static bool Save(List<HotkeyBinding> list)
        {
            try
            {
                Settings.Default.Hotkeys = JsonConvert.SerializeObject(list);
                Settings.Default.Save();
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Registers the bindings with Windows (RegisterHotKey) on a window of its
    /// own and raises Pressed on the UI thread. A combination another program
    /// already holds can't be registered: Register returns those.
    /// </summary>
    internal sealed class GlobalHotkeys : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly Dictionary<int, HotkeyBinding> _byId = new Dictionary<int, HotkeyBinding>();
        private int _nextId = 1;

        public event Action<HotkeyBinding> Pressed;

        public GlobalHotkeys()
        {
            CreateHandle(new CreateParams());
        }

        /// <summary>Replaces every registration with list's. Returns the ones
        /// Windows refused (taken by another program, or twice in the list).</summary>
        public List<HotkeyBinding> Register(IEnumerable<HotkeyBinding> list)
        {
            UnregisterAll();
            var failed = new List<HotkeyBinding>();
            foreach (var b in list)
            {
                if (b.Key == 0) continue;
                int id = _nextId++;
                if (RegisterHotKey(Handle, id, b.Modifiers | MOD_NOREPEAT, b.Key))
                    _byId[id] = b;
                else
                    failed.Add(b);
            }
            return failed;
        }

        public void UnregisterAll()
        {
            foreach (int id in _byId.Keys) UnregisterHotKey(Handle, id);
            _byId.Clear();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && _byId.TryGetValue(m.WParam.ToInt32(), out HotkeyBinding b))
            {
                Pressed?.Invoke(b);
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            UnregisterAll();
            DestroyHandle();
        }
    }
}
