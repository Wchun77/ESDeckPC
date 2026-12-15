using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json;

namespace ESDeckPC
{
    /// <summary>
    /// Mix editor: arranges pages taken from the other modes' configs into one
    /// sidebar (config\mix\&lt;name&gt;.json, see MixConfig). It only picks and
    /// orders pages -- their content is edited in their own editors, and the
    /// preview here draws each page with that mode's own renderer, read from
    /// the SD card at the time.
    /// </summary>
    public partial class FormMixEditor : Form
    {
        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------

        private string _jsonPath = null;
        private MixConfig _cfg = new MixConfig();

        // SD card root (holds config\ and assets\): from _jsonPath when it is
        // "...\config\mix\xxx.json", else the ESDeck drive in Storage Mode.
        // Null = unknown -- nothing to list or preview.
        private string _root = null;

        private UC_MixPageSettings _ucPage = null;
        private UC_MonitorSettingsPanel _ucSettings = null;   // same bg_image-only panel Monitor uses
        private readonly MonitorSettingsCfg _settingsProxy = new MonitorSettingsCfg();
        private bool _settingsBound = false;
        private UC_SideIconField _ucSideIcon = null;

        private MixPageCfg _selected = null;     // entry shown, null when Settings (or nothing)
        private bool _settingsSelected = false;
        private Bitmap _previewBmp = null;
        private EditorDirtyTracker _dirty;

        private static readonly Color ColMenuBack = Color.FromArgb(45, 45, 48);
        private static readonly Color ColMenuFore = Color.FromArgb(220, 220, 220);

        private string BgDir => _root == null ? null : Path.Combine(_root, "assets", "backgrounds");
        private string IconsDir => _root == null ? null : Path.Combine(_root, "assets", "icons");
        private string SideIconsDir => _root == null ? null : Path.Combine(_root, "assets", "side_icons");
        private string ClockFontsDir => _root == null ? null : Path.Combine(_root, "assets", "fonts", "bin", "clock");

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr,
                                                        ref int attrValue, int attrSize);
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int v = 1;
            DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE,
                                  ref v, sizeof(int));
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SetWindowTheme(pnlSettingsHost.Handle, "DarkMode_Explorer", null);
        }

        // ------------------------------------------------------------------
        // Constructor
        // ------------------------------------------------------------------

        public FormMixEditor()
        {
            InitializeComponent();
            StyleDarkButtons();

            btnJsonNew.Click += BtnJsonNew_Click;
            btnJsonOpen.Click += BtnJsonOpen_Click;
            btnJsonSave.Click += BtnJsonSave_Click;
            btnJsonSaveAs.Click += BtnJsonSaveAs_Click;

            sideView.FixedLeading = 0;
            sideView.ItemClick += SideView_ItemClick;
            sideView.ItemMenu += SideView_ItemMenu;
            sideView.ItemMoved += SideView_ItemMoved;
            sideView.AddClick += (s, e) => AddNewPage();

            _ucSideIcon = new UC_SideIconField { Dock = DockStyle.Top };
            _ucSideIcon.Changed += SideIcon_Changed;

            _root = EsDeckDrive.FindRoot();   // a new config can pick pages right away
            ShowSettingsPage();

            _dirty = new EditorDirtyTracker(this, () => _cfg, TitleText, ReadUiIntoConfig);
            _dirty.MarkSaved();
        }

        // ------------------------------------------------------------------
        // Sidebar (sideView): the ESP's Mix sidebar as the page list.
        //   click        page / gear -> its settings
        //   drag         reorder
        //   "+"          add a page (until MixConfig.MaxPages)
        //   right click  Delete / Add Page
        // ------------------------------------------------------------------

        private void RefreshSidebar()
        {
            var items = _cfg.Pages
                .Select(p => new SidebarItem(EspSidebarRenderer.Resolve(SideIconsDir, MixRefs.EffectiveSideIcon(_root, p)),
                                             MixRefs.Label(p)))
                .ToList();
            int sel = _settingsSelected || _selected == null ? -1 : _cfg.Pages.IndexOf(_selected);
            sideView.AllowAdd = _cfg.Pages.Count < MixConfig.MaxPages;
            sideView.SetItems(items, EspSidebarRenderer.Resolve(SideIconsDir, _cfg.Settings.SideIcon),
                              sel, _settingsSelected);
        }

        private void SideView_ItemClick(object sender, int idx)
        {
            if (idx == EspSidebarRenderer.HitGear) ShowSettingsPage();
            else if (idx >= 0 && idx < _cfg.Pages.Count) ShowEntry(_cfg.Pages[idx]);
        }

        private void SideView_ItemMenu(object sender, SidebarMenuEventArgs e)
        {
            var cms = BuildDarkMenu();
            if (e.Index >= 0 && e.Index < _cfg.Pages.Count)
            {
                var page = _cfg.Pages[e.Index];
                var miDelete = new ToolStripMenuItem("Delete");
                miDelete.Click += (s, ev) => DeletePage(page);
                cms.Items.Add(miDelete);
                cms.Items.Add(new ToolStripSeparator());
            }
            var miAdd = new ToolStripMenuItem("Add Page") { Enabled = _cfg.Pages.Count < MixConfig.MaxPages };
            miAdd.Click += (s, ev) => AddNewPage();
            cms.Items.Add(miAdd);
            cms.Show(e.ScreenPoint);
        }

        private void SideView_ItemMoved(object sender, SidebarMoveEventArgs e)
        {
            var page = _cfg.Pages[e.From];
            _cfg.Pages.RemoveAt(e.From);
            _cfg.Pages.Insert(e.To, page);
            RefreshSidebar();
        }

        private void SideIcon_Changed(object sender, EventArgs e)
        {
            string name = _ucSideIcon.FileName;
            if (_settingsSelected) _cfg.Settings.SideIcon = name;
            else if (_selected != null) _selected.SideIcon = string.IsNullOrEmpty(name) ? null : name;
            RefreshSidebar();
        }

        /// <summary>Show uc in the properties panel with the Side Icon field above it.</summary>
        private void HostPanel(Control uc, string sideIcon, string fallbackText)
        {
            pnlSettingsHost.SuspendLayout();
            pnlSettingsHost.Controls.Clear();
            pnlSettingsHost.Controls.Add(uc);
            pnlSettingsHost.Controls.Add(_ucSideIcon);   // added last = docked first = on top
            pnlSettingsHost.ResumeLayout();
            _ucSideIcon.Bind(sideIcon, SideIconsDir, fallbackText);
        }

        private ContextMenuStrip BuildDarkMenu()
        {
            return new ContextMenuStrip
            {
                BackColor = ColMenuBack,
                ForeColor = ColMenuFore,
                Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()),
            };
        }

        private sealed class DarkMenuColors : ProfessionalColorTable
        {
            public override Color MenuItemSelected => Color.FromArgb(80, 30, 30);
            public override Color MenuItemSelectedGradientBegin => Color.FromArgb(80, 30, 30);
            public override Color MenuItemSelectedGradientEnd => Color.FromArgb(80, 30, 30);
            public override Color MenuItemBorder => Color.FromArgb(100, 100, 100);
            public override Color MenuBorder => Color.FromArgb(80, 80, 80);
            public override Color ToolStripDropDownBackground => Color.FromArgb(45, 45, 48);
            public override Color ImageMarginGradientBegin => Color.FromArgb(45, 45, 48);
            public override Color ImageMarginGradientMiddle => Color.FromArgb(45, 45, 48);
            public override Color ImageMarginGradientEnd => Color.FromArgb(45, 45, 48);
        }

        // ------------------------------------------------------------------
        // Add / Delete page
        // ------------------------------------------------------------------

        private void AddNewPage()
        {
            if (_cfg.Pages.Count >= MixConfig.MaxPages)
            {
                MessageBox.Show(this, $"Maximum of {MixConfig.MaxPages} pages reached.",
                               "Limit reached", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Default: the first Deck page found, adjusted in the panel.
            var page = new MixPageCfg { Mode = MixPageCfg.ModeDeck };
            page.Config = MixRefs.ListConfigs(_root, page.Mode).FirstOrDefault() ?? "";
            page.Page = MixRefs.ListPages(_root, page).FirstOrDefault();
            _cfg.Pages.Add(page);
            ShowEntry(page);
        }

        private void DeletePage(MixPageCfg page)
        {
            var result = MessageBox.Show(this, $"Remove \"{MixRefs.Label(page)}\" from this Mix?\n\n" +
                                         "(Only the reference -- the page stays in its own config.)",
                                         "Confirm delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result != DialogResult.Yes) return;

            _cfg.Pages.Remove(page);
            if (_selected == page)
            {
                _selected = null;
                if (_cfg.Pages.Count > 0) ShowEntry(_cfg.Pages[0]);
                else ShowSettingsPage();
            }
            else
                RefreshSidebar();
        }

        // ------------------------------------------------------------------
        // Entry switching -- a page / Settings, each with its own panel and
        // the Side Icon field above it.
        // ------------------------------------------------------------------

        private void ShowEntry(MixPageCfg page)
        {
            ReadUiIntoConfig();
            _selected = page;
            _settingsSelected = false;

            if (_ucPage == null)
            {
                _ucPage = new UC_MixPageSettings { Dock = DockStyle.Top };
                _ucPage.Changed += (s, e) =>
                {
                    if (_selected != null) _ucSideIcon.Bind(_selected.SideIcon ?? "", SideIconsDir, MixRefs.Label(_selected));
                    RefreshPreview();
                };
            }

            HostPanel(_ucPage, page.SideIcon ?? "", MixRefs.Label(page));
            _ucPage.Bind(page, _root);
            RefreshPreview();
        }

        private void ShowSettingsPage()
        {
            ReadUiIntoConfig();
            _selected = null;
            _settingsSelected = true;

            if (_ucSettings == null)
            {
                _ucSettings = new UC_MonitorSettingsPanel { Dock = DockStyle.Top };
                _ucSettings.PreviewInvalidated += (s, e) => RefreshPreview();
            }

            HostPanel(_ucSettings, _cfg.Settings.SideIcon, "Settings");
            _settingsProxy.BgImage = _cfg.Settings.BgImage;
            _settingsProxy.SideIcon = _cfg.Settings.SideIcon;
            _ucSettings.ApplyConfig(_settingsProxy, BgDir);
            _settingsBound = true;
            RefreshPreview();
        }

        // ------------------------------------------------------------------
        // JSON handlers
        // ------------------------------------------------------------------

        // File dialogs start in the current file's folder, else in the SD
        // card's config\mix (created if missing -- older firmware doesn't
        // make it), else Windows' default.
        private string DialogDir()
        {
            if (!string.IsNullOrEmpty(_jsonPath)) return Path.GetDirectoryName(_jsonPath);
            var root = _root ?? EsDeckDrive.FindRoot();
            if (root == null) return null;
            var dir = Path.Combine(root, "config", "mix");
            try { Directory.CreateDirectory(dir); }
            catch { return root; }
            return dir;
        }

        private void BtnJsonNew_Click(object sender, EventArgs e)
        {
            if (!_dirty.ConfirmDiscard(SaveInteractive)) return;
            using (var dlg = new SaveFileDialog())
            {
                dlg.Title = "New mix JSON";
                dlg.Filter = "JSON files (*.json)|*.json";
                dlg.FileName = "mix.json";
                dlg.InitialDirectory = DialogDir() ?? "";
                if (dlg.ShowDialog() != DialogResult.OK) return;
                _cfg = new MixConfig();
                _jsonPath = dlg.FileName;
                ResolveRootFromJsonPath();
                _settingsBound = false;
                ShowSettingsPage();
                UpdateJsonPathLabel();
                _dirty.MarkSaved();
            }
        }

        private void BtnJsonOpen_Click(object sender, EventArgs e)
        {
            if (!_dirty.ConfirmDiscard(SaveInteractive)) return;
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Open mix JSON";
                dlg.Filter = "JSON files (*.json)|*.json";
                dlg.InitialDirectory = DialogDir() ?? "";
                if (dlg.ShowDialog() != DialogResult.OK) return;
                try
                {
                    var cfg = JsonConvert.DeserializeObject<MixConfig>(
                                  File.ReadAllText(dlg.FileName)) ?? new MixConfig();
                    if (cfg.Settings == null) cfg.Settings = new MixSettingsCfg();
                    if (cfg.Pages == null) cfg.Pages = new List<MixPageCfg>();
                    _cfg = cfg;
                    _jsonPath = dlg.FileName;
                    ResolveRootFromJsonPath();
                    _settingsBound = false;
                    _selected = null;
                    if (_cfg.Pages.Count > 0) ShowEntry(_cfg.Pages[0]);
                    else ShowSettingsPage();
                    UpdateJsonPathLabel();
                    _dirty.MarkSaved();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Failed to open JSON:\n{ex.Message}",
                                   "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void BtnJsonSave_Click(object sender, EventArgs e) => SaveInteractive();

        private void BtnJsonSaveAs_Click(object sender, EventArgs e)
        {
            if (!PromptForSavePath()) return;
            SaveToCurrentPath();
        }

        private bool PromptForSavePath()
        {
            using (var dlg = new SaveFileDialog())
            {
                dlg.Title = "Save mix JSON";
                dlg.Filter = "JSON files (*.json)|*.json";
                dlg.FileName = !string.IsNullOrEmpty(_jsonPath) ? Path.GetFileName(_jsonPath) : "mix.json";
                dlg.InitialDirectory = DialogDir() ?? "";
                if (dlg.ShowDialog() != DialogResult.OK) return false;

                _jsonPath = dlg.FileName;
                ResolveRootFromJsonPath();
                UpdateJsonPathLabel();
                return true;
            }
        }

        private bool SaveToCurrentPath()
        {
            try
            {
                ReadUiIntoConfig();
                File.WriteAllText(_jsonPath,
                    JsonConvert.SerializeObject(_cfg, Formatting.Indented));
                int bad = _cfg.Pages.Count(p => MixRefs.Problem(_root, p) != null);
                SetStatus(bad == 0 ? $"Saved: {Path.GetFileName(_jsonPath)}"
                                   : $"Saved: {Path.GetFileName(_jsonPath)} -- {bad} page(s) the device will leave out");
                _dirty.MarkSaved();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Save failed:\n{ex.Message}",
                               "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        /// <summary>Save (asking for a path the first time). Button, Ctrl+S, and the unsaved-changes prompt.</summary>
        private bool SaveInteractive()
        {
            if (string.IsNullOrEmpty(_jsonPath) && !PromptForSavePath()) return false;
            return SaveToCurrentPath();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S))
            {
                SaveInteractive();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!e.Cancel && !_dirty.ConfirmDiscard(SaveInteractive)) e.Cancel = true;
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------------
        // Preview -- each page drawn by its own mode's renderer, from the
        // referenced config as it is on the card right now.
        // ------------------------------------------------------------------

        private void RefreshPreview()
        {
            ReadUiIntoConfig();
            RefreshSidebar();

            if (_settingsSelected)
            {
                ShowBitmap(MonitorPageRenderer.RenderBackgroundOnly(_ucSettings?.BgBitmap));
                SetStatus("Settings");
                return;
            }
            if (_selected == null)
            {
                ShowBitmap(TouchpadPreviewRenderer.RenderNoPreview("Add a page with + on the sidebar"));
                SetStatus("");
                return;
            }

            string problem = MixRefs.Problem(_root, _selected);
            if (problem != null)
            {
                ShowBitmap(TouchpadPreviewRenderer.RenderNoPreview(problem));
                SetStatus($"Not shown on the device: {problem}");
                return;
            }

            string path = MixRefs.ConfigPath(_root, _selected);
            Bitmap bmp = null;
            switch (_selected.Mode)
            {
                case MixPageCfg.ModeDeck:
                {
                    var page = MixRefs.Load<DeckConfig>(path)?.Pages?.FirstOrDefault(x => x.Name == _selected.Page);
                    if (page != null)
                    {
                        deckPreview.SetPage(page, BgDir, IconsDir);
                        deckPreview.Visible = true;
                        picPreview.Visible = false;
                        SetStatus($"Deck: {_selected.Config} / {_selected.Page}");
                        return;
                    }
                    break;
                }
                case MixPageCfg.ModeMonitor:
                {
                    var cfg = MixRefs.Load<MonitorConfig>(path);
                    if (cfg == null) break;
                    if (_selected.Page == MixPageCfg.ClockPage)
                    {
                        using (var bg = LoadBg(cfg.Clock.BgImage))
                        using (var ft = LoadFont(cfg.Clock.FontTime))
                        using (var fs = LoadFont(cfg.Clock.FontSec))
                        using (var fd = LoadFont(cfg.Clock.FontDate))
                            bmp = MonitorClockRenderer.Render(cfg.Clock, ft, fs, fd, bg);
                    }
                    else
                    {
                        var page = cfg.Pages?.FirstOrDefault(x => x.Name == _selected.Page);
                        if (page != null)
                            using (var bg = LoadBg(page.BgImage))
                                bmp = MonitorPageRenderer.Render(page, bg);
                    }
                    break;
                }
                case MixPageCfg.ModeMedia:
                {
                    var cfg = MixRefs.Load<MediaConfig>(path);
                    if (cfg != null)
                        using (var bg = LoadBg(cfg.BgImage))
                            bmp = MediaPreviewRenderer.Render(bg);
                    break;
                }
                case MixPageCfg.ModeTouchpad:
                {
                    var cfg = MixRefs.Load<TouchpadConfig>(path);
                    if (cfg != null)
                        using (var bg = LoadBg(cfg.BgImage))
                            bmp = TouchpadPreviewRenderer.Render(bg);
                    break;
                }
            }

            ShowBitmap(bmp ?? TouchpadPreviewRenderer.RenderNoPreview("Cannot read " + _selected.Config));
            SetStatus(_selected.HasPages ? $"{_selected.Mode}: {_selected.Config} / {MixRefs.Label(_selected)}"
                                         : $"{_selected.Mode}: {_selected.Config}");
        }

        private void ShowBitmap(Bitmap bmp)
        {
            deckPreview.Visible = false;
            picPreview.Visible = true;
            picPreview.Image = null;  // detach before dispose
            _previewBmp?.Dispose();
            _previewBmp = bmp;
            picPreview.Image = _previewBmp;
        }

        /// <summary>Copy of a background (the file isn't kept open), null if none.</summary>
        private Bitmap LoadBg(string name)
        {
            if (BgDir == null || string.IsNullOrEmpty(name)) return null;
            var p = Path.Combine(BgDir, name);
            if (!File.Exists(p)) return null;
            try
            {
                using (var tmp = new Bitmap(p))
                    return new Bitmap(tmp);
            }
            catch { return null; }
        }

        private FontBinLoader LoadFont(string name)
        {
            if (ClockFontsDir == null || string.IsNullOrEmpty(name)) return null;
            var p = Path.Combine(ClockFontsDir, name);
            if (!File.Exists(p)) return null;
            try { return FontBinLoader.Load(p); }
            catch { return null; }
        }

        private void SetStatus(string msg) => lblStatus.Text = msg;

        // ------------------------------------------------------------------
        // Config <-> UI sync (the page panel writes straight into its entry)
        // ------------------------------------------------------------------

        private void ReadUiIntoConfig()
        {
            if (_ucSettings == null || !_settingsBound) return;
            _ucSettings.ReadConfig(_settingsProxy);
            _cfg.Settings.BgImage = _settingsProxy.BgImage;
        }

        // ------------------------------------------------------------------
        // Dark styling (cannot go inside InitializeComponent)
        // ------------------------------------------------------------------

        private void StyleDarkButtons()
        {
            var darkBg = Color.FromArgb(55, 55, 58);
            var darkBorder = Color.FromArgb(80, 80, 80);
            var lightFg = Color.FromArgb(220, 220, 220);
            var font = new Font("Consolas", 8.5f);

            foreach (var btn in new[] { btnJsonNew, btnJsonOpen, btnJsonSave, btnJsonSaveAs })
            {
                btn.BackColor = darkBg;
                btn.ForeColor = lightFg;
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderColor = darkBorder;
                btn.Font = font;
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private string TitleText() =>
            _jsonPath != null ? $"Mix Editor - {Path.GetFileName(_jsonPath)}" : "Mix Editor";

        private void UpdateJsonPathLabel()
        {
            lblJsonPath.Text = _jsonPath != null ? Path.GetFileName(_jsonPath) : "(no file)";
            _dirty?.RefreshTitle();
        }

        /// <summary>
        /// SD card layout: {root}\config\mix\xxx.json next to {root}\config\deck\
        /// etc. and {root}\assets\. A file elsewhere keeps the previous root
        /// (the ESDeck drive, if it was found).
        /// </summary>
        private void ResolveRootFromJsonPath()
        {
            if (string.IsNullOrEmpty(_jsonPath)) return;
            var mixDir = Path.GetDirectoryName(_jsonPath);
            if (string.IsNullOrEmpty(mixDir) ||
                !string.Equals(Path.GetFileName(mixDir), "mix", StringComparison.OrdinalIgnoreCase))
                return;
            var configDir = Path.GetDirectoryName(mixDir);
            if (string.IsNullOrEmpty(configDir) ||
                !string.Equals(Path.GetFileName(configDir), "config", StringComparison.OrdinalIgnoreCase))
                return;
            var root = Path.GetDirectoryName(configDir);
            if (!string.IsNullOrEmpty(root)) _root = root;
        }

        // ------------------------------------------------------------------
        // Cleanup
        // ------------------------------------------------------------------

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _previewBmp?.Dispose();
            base.OnFormClosed(e);
        }
    }
}
