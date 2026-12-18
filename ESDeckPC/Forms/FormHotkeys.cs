using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// ESDeckPC > Hotkeys...: the user's global hotkeys (switch mode, Storage,
    /// firmware update, open an editor, show / hide this window). Edits a
    /// copy; OK hands it back (FormM saves it to the user settings and
    /// registers it).
    /// </summary>
    public partial class FormHotkeys : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

        private static readonly System.Drawing.Color HeaderBack = System.Drawing.Color.FromArgb(55, 55, 58);
        private static readonly System.Drawing.Color HeaderFore = System.Drawing.Color.FromArgb(210, 210, 210);
        private static readonly System.Drawing.Color HeaderLine = System.Drawing.Color.FromArgb(80, 80, 80);
        private static readonly System.Drawing.Color RowSelBack = System.Drawing.Color.FromArgb(0x00, 0x55, 0xcc);   // same blue as the sidebar's selection
        private static readonly System.Drawing.Color RowSelFore = System.Drawing.Color.White;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int value = 1;
            DwmSetWindowAttribute(this.Handle, 20, ref value, sizeof(int));
        }

        private readonly List<HotkeyBinding> _list = new List<HotkeyBinding>();
        private readonly IList<KeyValuePair<string, string>> _devices;
        private readonly List<HotkeyBinding> _failed;   // refused by Windows last time: shown red

        /// <summary>The edited list (valid once DialogResult is OK).</summary>
        public List<HotkeyBinding> Result => _list;

        public FormHotkeys() : this(new List<HotkeyBinding>(), new List<KeyValuePair<string, string>>(), null) { }

        /// <param name="current">The hotkeys now (copied, not changed).</param>
        /// <param name="devices">serial -> name of the ESDecks to offer as targets.</param>
        /// <param name="failed">Ones Windows refused last time (marked in the list).</param>
        public FormHotkeys(IEnumerable<HotkeyBinding> current, IList<KeyValuePair<string, string>> devices,
                           ICollection<HotkeyBinding> failed)
        {
            InitializeComponent();
            foreach (var b in new[] { btnAdd, btnEdit, btnDelete, btnUp, btnDown, btnOK, btnCancel })
                b.FlatAppearance.BorderColor = System.Drawing.Color.FromArgb(80, 80, 80);
            _devices = devices;
            _failed = failed != null ? failed.ToList() : new List<HotkeyBinding>();
            foreach (var b in current) _list.Add(b.Clone());

            btnAdd.Click += (s, e) => EditItem(-1);
            btnEdit.Click += (s, e) => EditItem(SelectedIndex);
            btnDelete.Click += (s, e) => DeleteItem(SelectedIndex);
            btnUp.Click += (s, e) => MoveItem(SelectedIndex, -1);
            btnDown.Click += (s, e) => MoveItem(SelectedIndex, +1);
            lvHotkeys.DoubleClick += (s, e) => EditItem(SelectedIndex);
            lvHotkeys.SelectedIndexChanged += (s, e) => UpdateButtons();
            btnOK.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };

            // Dark list: Windows draws the column header white and the
            // selected row with dark text whatever the ListView's colors, so
            // both are drawn here (OwnerDraw). The last column fills the rest
            // of the width, else the header shows a white strip after it.
            lvHotkeys.DrawColumnHeader += LvHotkeys_DrawColumnHeader;
            lvHotkeys.DrawItem += (s, e) => { };   // rows: cell by cell in DrawSubItem
            lvHotkeys.DrawSubItem += LvHotkeys_DrawSubItem;
            lvHotkeys.HandleCreated += (s, e) => SetWindowTheme(lvHotkeys.Handle, "DarkMode_Explorer", null);   // dark scrollbar
            lvHotkeys.Resize += (s, e) => FillLastColumn();
            FillLastColumn();

            RefreshList(-1);
        }

        private void FillLastColumn()
        {
            colDevice.Width = -2;   // LVSCW_AUTOSIZE_USEHEADER: the last column takes the rest of the width
        }

        private static void LvHotkeys_DrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var back = new System.Drawing.SolidBrush(HeaderBack))
                e.Graphics.FillRectangle(back, e.Bounds);
            using (var line = new System.Drawing.Pen(HeaderLine))
            {
                e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 3, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
            }
            var r = new System.Drawing.Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, e.Font, r, HeaderFore,
                                  TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }

        private void LvHotkeys_DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            bool sel = e.Item.Selected;
            using (var back = new System.Drawing.SolidBrush(sel ? RowSelBack : lvHotkeys.BackColor))
                e.Graphics.FillRectangle(back, e.Bounds);
            // the row's own color: OrangeRed for a hotkey that isn't active
            var fore = sel ? RowSelFore : e.Item.ForeColor;
            var r = new System.Drawing.Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, lvHotkeys.Font, r, fore,
                                  TextFormatFlags.VerticalCenter | TextFormatFlags.Left |
                                  TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private int SelectedIndex => lvHotkeys.SelectedIndices.Count > 0 ? lvHotkeys.SelectedIndices[0] : -1;

        private void UpdateButtons()
        {
            int i = SelectedIndex;
            btnEdit.Enabled = btnDelete.Enabled = i >= 0;
            btnUp.Enabled = i > 0;
            btnDown.Enabled = i >= 0 && i < _list.Count - 1;
        }

        private void RefreshList(int select)
        {
            lvHotkeys.BeginUpdate();
            lvHotkeys.Items.Clear();
            foreach (var b in _list)
            {
                var item = new ListViewItem(b.KeyText);
                item.SubItems.Add(b.ActionText);
                item.SubItems.Add(b.TargetText);
                if (_failed.Any(f => f.Modifiers == b.Modifiers && f.Key == b.Key))   // the list holds copies
                {
                    item.ForeColor = System.Drawing.Color.OrangeRed;
                    item.ToolTipText = "Taken by another program -- not active";
                }
                lvHotkeys.Items.Add(item);
            }
            lvHotkeys.EndUpdate();
            if (select >= 0 && select < lvHotkeys.Items.Count)
            {
                lvHotkeys.Items[select].Selected = true;
                lvHotkeys.Items[select].EnsureVisible();
            }
            if (_failed.Count > 0)
                lblInfo.Text = "Red: taken by another program, not active -- pick other keys.";
            UpdateButtons();
        }

        private void EditItem(int idx)
        {
            using (var dlg = new FormHotkeyEdit(idx >= 0 ? _list[idx] : null, _devices))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var r = dlg.Result;
                int dup = _list.FindIndex(b => b.Modifiers == r.Modifiers && b.Key == r.Key);
                if (dup >= 0 && dup != idx)
                {
                    MessageBox.Show(this, $"{r.KeyText} is already used for \"{_list[dup].ActionText}\".",
                                    "Hotkeys", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (idx >= 0) _list[idx] = r;
                else { _list.Add(r); idx = _list.Count - 1; }
                RefreshList(idx);
            }
        }

        /// <summary>Order is the user's own: kept as listed (also in the settings).</summary>
        private void MoveItem(int idx, int step)
        {
            int to = idx + step;
            if (idx < 0 || to < 0 || to >= _list.Count) return;
            var b = _list[idx];
            _list.RemoveAt(idx);
            _list.Insert(to, b);
            RefreshList(to);
            lvHotkeys.Focus();   // keep the selection visible for the next move
        }

        private void DeleteItem(int idx)
        {
            if (idx < 0) return;
            _list.RemoveAt(idx);
            RefreshList(Math.Min(idx, _list.Count - 1));
        }
    }
}
