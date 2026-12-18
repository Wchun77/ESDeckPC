using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// "Theme preview" picker for the Deck / Monitor / Mix editors: shows the
    /// sidebar the way the ESP does with a side icon theme (ui_theme.h), for
    /// looking only -- nothing is saved, the json keeps its own side icons.
    ///   page button  &lt;theme&gt;_&lt;page name&gt;.png, else the config's side_icon
    ///   gear         &lt;theme&gt;_setting.png, else the config's side_icon
    /// A theme is any prefix with a &lt;prefix&gt;_setting.png in
    /// assets\side_icons; the list is read again each time it drops down.
    /// </summary>
    public partial class UC_ThemePreview : UserControl
    {
        private const string DefaultLabel = "(Default)";
        private const string MarkerSuffix = "_setting.png";

        private string _dir;
        private bool _filling;

        /// <summary>Raised when the user picks another theme (or the one in
        /// use disappeared on a rescan).</summary>
        public event EventHandler ThemeChanged;

        /// <summary>Theme being previewed, "" = Default.</summary>
        public string Theme { get; private set; } = "";

        public UC_ThemePreview()
        {
            InitializeComponent();
            cmbTheme.DropDown += (s, e) => Rescan(true);
            cmbTheme.SelectedIndexChanged += (s, e) =>
            {
                if (_filling) return;
                string t = SelectedTheme();
                if (t == Theme) return;
                Theme = t;
                ThemeChanged?.Invoke(this, EventArgs.Empty);
            };
            Rescan(false);
        }

        /// <summary>The editor's assets\side_icons (null = unknown). Cheap
        /// when unchanged, so the editors call it on every sidebar refresh.
        /// Doesn't raise ThemeChanged: the caller is redrawing anyway.</summary>
        public void SetSideIconsDir(string dir)
        {
            if (string.Equals(dir, _dir, StringComparison.OrdinalIgnoreCase)) return;
            _dir = dir;
            Rescan(false);
        }

        /// <summary>Icon file for a page button: the theme's one when it
        /// exists, else the config's side_icon (null = text).</summary>
        public string PageIcon(string sideIcon, string pageName) => Pick(pageName, sideIcon);

        /// <summary>Icon file for the gear: &lt;theme&gt;_setting.png, else the
        /// config's side_icon (null = glyph).</summary>
        public string GearIcon(string sideIcon) => Pick("setting", sideIcon);

        private string Pick(string key, string sideIcon)
        {
            if (Theme.Length > 0 && !string.IsNullOrEmpty(_dir) && !string.IsNullOrEmpty(key))
            {
                try
                {
                    string themed = Path.Combine(_dir, Theme + "_" + key + ".png");
                    if (File.Exists(themed)) return themed;
                }
                catch (ArgumentException) { /* name with characters a path can't hold: no themed icon */ }
            }
            return EspSidebarRenderer.Resolve(_dir, sideIcon);
        }

        private string SelectedTheme() =>
            cmbTheme.SelectedIndex > 0 ? (string)cmbTheme.SelectedItem : "";

        private void Rescan(bool raise)
        {
            var themes = Scan(_dir);
            _filling = true;
            try
            {
                cmbTheme.BeginUpdate();
                cmbTheme.Items.Clear();
                cmbTheme.Items.Add(DefaultLabel);
                foreach (var t in themes) cmbTheme.Items.Add(t);
                int idx = Theme.Length > 0 ? themes.FindIndex(t => string.Equals(t, Theme, StringComparison.OrdinalIgnoreCase)) + 1 : 0;
                cmbTheme.SelectedIndex = Math.Max(0, idx);
                cmbTheme.EndUpdate();
            }
            finally { _filling = false; }

            string now = SelectedTheme();
            if (now == Theme) return;
            Theme = now;   // the previewed theme is gone (other card / files removed): back to Default
            if (raise) ThemeChanged?.Invoke(this, EventArgs.Empty);
        }

        private static List<string> Scan(string dir)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(dir)) return list;
            try
            {
                if (!Directory.Exists(dir)) return list;
                foreach (var f in Directory.GetFiles(dir, "*" + MarkerSuffix))
                {
                    string name = Path.GetFileName(f);
                    if (name.Length <= MarkerSuffix.Length ||
                        !name.EndsWith(MarkerSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(name.Substring(0, name.Length - MarkerSuffix.Length));
                }
            }
            catch { /* unreadable folder: no themes */ }
            return list.Distinct(StringComparer.OrdinalIgnoreCase)
                       .OrderBy(t => t, StringComparer.Ordinal).ToList();
        }
    }
}
