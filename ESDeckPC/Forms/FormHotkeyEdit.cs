using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// Hotkeys > Add / Edit: record the key combination (click the box, press
    /// the keys), pick the action and, for actions on an ESDeck, which one.
    /// </summary>
    public partial class FormHotkeyEdit : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("user32.dll")]
        private static extern short GetKeyState(int vk);
        private const int VK_LWIN = 0x5B, VK_RWIN = 0x5C;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int value = 1;
            DwmSetWindowAttribute(this.Handle, 20, ref value, sizeof(int));
        }

        private sealed class ActionItem
        {
            public HotkeyAction Action;
            public HidReceiver.EspMode Mode;
            public override string ToString() => HotkeyBinding.ActionName(Action, Mode);
        }

        private sealed class TargetItem
        {
            public string Serial;   // "" = every device
            public string Label;
            public override string ToString() => Label;
        }

        private static readonly HidReceiver.EspMode[] Modes =
        {
            HidReceiver.EspMode.Deck, HidReceiver.EspMode.Monitor, HidReceiver.EspMode.Media,
            HidReceiver.EspMode.Touchpad, HidReceiver.EspMode.Canvas, HidReceiver.EspMode.Mix,
        };

        private int _mods;
        private int _key;

        /// <summary>The edited binding (valid once DialogResult is OK).</summary>
        public HotkeyBinding Result { get; private set; }

        public FormHotkeyEdit() : this(null, new List<KeyValuePair<string, string>>()) { }

        /// <param name="binding">null = a new one.</param>
        /// <param name="devices">serial -> name of the ESDecks to offer as targets.</param>
        public FormHotkeyEdit(HotkeyBinding binding, IList<KeyValuePair<string, string>> devices)
        {
            InitializeComponent();
            foreach (var b in new[] { btnOK, btnCancel })
                b.FlatAppearance.BorderColor = System.Drawing.Color.FromArgb(80, 80, 80);
            btnOK.Click += BtnOK_Click;
            cmbAction.SelectedIndexChanged += (s, e) => { UpdateTargetEnabled(); lblError.Text = ""; };

            // Actions: the modes one by one, Storage, then the rest
            var actions = new List<ActionItem>();
            foreach (var m in Modes) actions.Add(new ActionItem { Action = HotkeyAction.SwitchMode, Mode = m });
            actions.Add(new ActionItem { Action = HotkeyAction.StorageMode });
            actions.Add(new ActionItem { Action = HotkeyAction.FinishStorage });
            actions.Add(new ActionItem { Action = HotkeyAction.NextMode });
            actions.Add(new ActionItem { Action = HotkeyAction.PrevMode });
            actions.Add(new ActionItem { Action = HotkeyAction.FirmwareUpdate });
            foreach (var m in Modes) actions.Add(new ActionItem { Action = HotkeyAction.OpenEditor, Mode = m });
            actions.Add(new ActionItem { Action = HotkeyAction.OpenCurrentEditor });
            actions.Add(new ActionItem { Action = HotkeyAction.ToggleWindow });
            foreach (var a in actions) cmbAction.Items.Add(a);

            cmbTarget.Items.Add(new TargetItem { Serial = "", Label = "All devices" });
            foreach (var d in devices)
                cmbTarget.Items.Add(new TargetItem { Serial = d.Key, Label = string.IsNullOrEmpty(d.Value) ? "S/N " + d.Key : d.Value });

            var src = binding ?? new HotkeyBinding { Action = HotkeyAction.SwitchMode, Mode = HidReceiver.EspMode.Deck };
            _mods = src.Modifiers;
            _key = src.Key;
            ShowKeys();

            int ai = actions.FindIndex(a => a.Action == src.Action &&
                (a.Action == HotkeyAction.SwitchMode || a.Action == HotkeyAction.OpenEditor ? a.Mode == src.Mode : true));
            cmbAction.SelectedIndex = Math.Max(0, ai);

            int ti = 0;
            if (src.Target.Length > 0)
            {
                for (int i = 1; i < cmbTarget.Items.Count; i++)
                    if (string.Equals(((TargetItem)cmbTarget.Items[i]).Serial, src.Target, StringComparison.OrdinalIgnoreCase)) ti = i;
                if (ti == 0)   // a board not seen on this run: keep it selectable
                {
                    cmbTarget.Items.Add(new TargetItem { Serial = src.Target, Label = src.TargetText });
                    ti = cmbTarget.Items.Count - 1;
                }
            }
            cmbTarget.SelectedIndex = ti;
            UpdateTargetEnabled();
        }

        private void UpdateTargetEnabled()
        {
            var a = cmbAction.SelectedItem as ActionItem;
            cmbTarget.Enabled = a != null && new HotkeyBinding { Action = a.Action }.UsesDevice;
        }

        private void ShowKeys()
        {
            txtKey.Text = _key == 0 && _mods == 0 ? "" : HotkeyBinding.KeyName(_mods, _key);
        }

        // Record the combination while the box has the focus. ProcessCmdKey
        // also sees Alt combinations and Tab / arrows, which KeyDown on a
        // TextBox doesn't.
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!txtKey.Focused) return base.ProcessCmdKey(ref msg, keyData);

            Keys code = keyData & Keys.KeyCode;
            int mods = 0;
            if ((keyData & Keys.Control) != 0) mods |= HotkeyBinding.ModCtrl;
            if ((keyData & Keys.Alt) != 0) mods |= HotkeyBinding.ModAlt;
            if ((keyData & Keys.Shift) != 0) mods |= HotkeyBinding.ModShift;
            if (GetKeyState(VK_LWIN) < 0 || GetKeyState(VK_RWIN) < 0) mods |= HotkeyBinding.ModWin;

            bool modifierOnly = code == Keys.ControlKey || code == Keys.ShiftKey || code == Keys.Menu ||
                                code == Keys.LWin || code == Keys.RWin || code == Keys.None;
            _mods = mods;
            _key = modifierOnly ? 0 : (int)code;
            ShowKeys();
            lblError.Text = "";
            return true;   // nothing else gets the key (Esc / Enter included)
        }

        private static bool IsFunctionKey(int key) => key >= (int)Keys.F1 && key <= (int)Keys.F24;

        private void BtnOK_Click(object sender, EventArgs e)
        {
            if (_key == 0)
            {
                lblError.Text = "Press a key (with Ctrl / Alt / Shift / Win)";
                return;
            }
            if (_mods == 0 && !IsFunctionKey(_key))
            {
                lblError.Text = "Needs Ctrl / Alt / Shift / Win (F-keys may go alone)";
                return;
            }
            var a = (ActionItem)cmbAction.SelectedItem;
            var t = (TargetItem)cmbTarget.SelectedItem;
            var r = new HotkeyBinding { Modifiers = _mods, Key = _key, Action = a.Action, Mode = a.Mode };
            if (r.UsesDevice && t != null && t.Serial.Length > 0)
            {
                r.Target = t.Serial;
                r.TargetName = t.Label;
            }
            Result = r;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
