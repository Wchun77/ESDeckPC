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
    /// Mix editor: config\mix\&lt;name&gt;.json, a sidebar of pages of any kind
    /// that the file holds itself (see MixConfig) -- Deck pages with their
    /// buttons, Monitor pages, the Clock, Media, Touchpad. Each page is edited
    /// with its own mode's panel and previewed with its own renderer; images
    /// come from the SD card's assets folders.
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
        // Null = unknown -- images can't be listed or previewed.
        private string _root = null;

        private UC_SideIconField _ucSideIcon = null;
        private UC_PageNameField _ucName = null;              // Deck / Monitor pages, above the Side Icon field
        private UC_MonitorSettingsPanel _ucSettings = null;   // same bg_image-only panel Monitor uses
        private readonly MonitorSettingsCfg _settingsProxy = new MonitorSettingsCfg();
        private bool _settingsBound = false;
        private UC_MediaBgPanel _ucBg = null;                 // Deck / Media / Touchpad page background
        private UC_MonitorPageSettings _ucMonPage = null;
        private UC_MonitorClockSettings _ucClock = null;
        private DeckPageEditing _deckEditing;

        private MixPage _selected = null;        // page shown, null when Settings (or nothing)
        private bool _settingsSelected = false;
        private bool _binding = false;           // filling the panel: don't write back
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
            ucTheme.ThemeChanged += (s, e) => RefreshSidebar();   // preview only, nothing saved
            sideView.ItemClick += SideView_ItemClick;
            sideView.ItemMenu += SideView_ItemMenu;
            sideView.ItemMoved += SideView_ItemMoved;
            sideView.AddClick += (s, e) => ShowAddMenu(Cursor.Position);

            _ucSideIcon = new UC_SideIconField { Dock = DockStyle.Top };
            _ucSideIcon.Changed += SideIcon_Changed;
            _ucName = new UC_PageNameField { Dock = DockStyle.Top };
            _ucName.Changed += PageName_Changed;

            // Deck pages: the same button editing as the Deck editor, buttons
            // move between this Mix's Deck pages.
            _deckEditing = new DeckPageEditing(this, deckPreview, DeckPages, CurrentDeckIndex,
                                               () => BgDir, () => IconsDir);
            _deckEditing.PagesChanged += (s, e) => { RefreshSidebar(); UpdateDeckStatus(); };
            deckPreview.DragOutside += DeckPreview_DragOutside;

            _root = EsDeckDrive.FindRoot();   // images can be picked right away
            ShowSettingsPage();

            _dirty = new EditorDirtyTracker(this, () => _cfg, TitleText, ReadUiIntoConfig);
            _dirty.MarkSaved();
        }

        // ------------------------------------------------------------------
        // Sidebar (sideView): the ESP's Mix sidebar as the page list.
        //   click        page / gear -> its settings
        //   drag         reorder
        //   "+"          add a page (choose its type)
        //   right click  Delete / Add Page
        // Deck / Monitor page names are edited in the Page name field, the
        // same as in the Deck / Monitor editors. Media / Touchpad have no
        // name of their own: the sidebar shows the type.
        // A Deck button dragged out of the preview onto another Deck page
        // moves there.
        // ------------------------------------------------------------------

        private void RefreshSidebar()
        {
            // Theme preview: the theme's icon where there is one, else the
            // config's. The ESP keys a Mix page by its sidebar text (ui_mix.c).
            ucTheme.SetSideIconsDir(SideIconsDir);
            var items = _cfg.Pages
                .Select(p => new SidebarItem(ucTheme.PageIcon(p.SideIcon, p.Label), p.Label))
                .ToList();
            int sel = _settingsSelected || _selected == null ? -1 : _cfg.Pages.IndexOf(_selected);
            sideView.AllowAdd = _cfg.Pages.Count < MixConfig.MaxPages;
            sideView.SetItems(items, ucTheme.GearIcon(_cfg.Settings.SideIcon),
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
            foreach (var item in AddPageItems()) miAdd.DropDownItems.Add(item);
            cms.Items.Add(miAdd);
            cms.Show(e.ScreenPoint);
        }

        private void SideView_ItemMoved(object sender, SidebarMoveEventArgs e)
        {
            var page = _cfg.Pages[e.From];
            _cfg.Pages.RemoveAt(e.From);
            _cfg.Pages.Insert(e.To, page);
            if (_selected?.Type == MixPage.TypeDeck) _deckEditing.SyncMoveTargets();   // Deck page order changed
            RefreshSidebar();
        }

        private void SideIcon_Changed(object sender, EventArgs e)
        {
            if (_binding) return;
            string name = _ucSideIcon.FileName;
            if (_settingsSelected) _cfg.Settings.SideIcon = name;
            else if (_selected != null) _selected.SideIcon = name;
            RefreshSidebar();
        }

        private void PageName_Changed(object sender, EventArgs e)
        {
            var page = _selected;
            if (_binding || _settingsSelected || page == null) return;
            if (page.Deck != null) page.Deck.Name = _ucName.PageName;
            else if (page.Monitor != null) page.Monitor.Name = _ucName.PageName;
            else return;

            _binding = true;   // its button shows the name when there's no icon
            try { _ucSideIcon.Bind(page.SideIcon, SideIconsDir, page.Label); }
            finally { _binding = false; }
            if (page.Deck != null) _deckEditing.SyncMoveTargets();   // names in the preview's Move to Page menu
            RefreshSidebar();
        }

        /// <summary>Show uc in the properties panel with the Side Icon field
        /// above it, and the Page name field above that when pageName isn't
        /// null (Deck / Monitor pages).</summary>
        private void HostPanel(Control uc, string sideIcon, string fallbackText, string pageName = null)
        {
            pnlSettingsHost.SuspendLayout();
            pnlSettingsHost.Controls.Clear();
            if (uc != null) pnlSettingsHost.Controls.Add(uc);
            pnlSettingsHost.Controls.Add(_ucSideIcon);   // added later = docked earlier = higher up
            if (pageName != null) pnlSettingsHost.Controls.Add(_ucName);
            pnlSettingsHost.ResumeLayout();
            _binding = true;
            try
            {
                _ucSideIcon.Bind(sideIcon ?? "", SideIconsDir, fallbackText);
                if (pageName != null) _ucName.Bind(pageName);
            }
            finally { _binding = false; }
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

        private bool HasClock => _cfg.Pages.Any(p => p.Type == MixPage.TypeClock);

        // One Media and one Touchpad per Mix: a second one would be the same
        // page again (their only setting is the background).
        private bool HasMedia => _cfg.Pages.Any(p => p.Type == MixPage.TypeMedia);
        private bool HasTouchpad => _cfg.Pages.Any(p => p.Type == MixPage.TypeTouchpad);

        private List<ToolStripItem> AddPageItems()
        {
            bool room = _cfg.Pages.Count < MixConfig.MaxPages;
            ToolStripMenuItem Item(string text, string type, bool enabled = true)
            {
                var mi = new ToolStripMenuItem(text) { Enabled = room && enabled, ForeColor = ColMenuFore };
                mi.Click += (s, e) => AddPage(type);
                return mi;
            }
            return new List<ToolStripItem>
            {
                Item("Deck Page", MixPage.TypeDeck),
                Item("Monitor Page", MixPage.TypeMonitor),
                Item("Clock", MixPage.TypeClock, !HasClock),   // one Clock look per Mix (ui_mix.h)
                Item("Media", MixPage.TypeMedia, !HasMedia),
                Item("Touchpad", MixPage.TypeTouchpad, !HasTouchpad),
                new ToolStripSeparator(),
                ImportItem(room),
            };
        }

        private ToolStripMenuItem ImportItem(bool room)
        {
            var mi = new ToolStripMenuItem("Import from Configs...") { Enabled = room, ForeColor = ColMenuFore };
            mi.Click += (s, e) => ImportPages();
            return mi;
        }

        /// <summary>Copy pages of the other modes' configs on the SD card into this Mix.</summary>
        private void ImportPages()
        {
            if (_root == null)
            {
                MessageBox.Show(this, "SD card folder unknown -- open a Mix from config\\mix on the card, " +
                                "or put the ESDeck in Storage Mode.", "Import Pages",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dlg = new FormMixImport(_root, MixConfig.MaxPages - _cfg.Pages.Count, HasClock, HasMedia, HasTouchpad))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result.Count == 0) return;
                ReadUiIntoConfig();
                _cfg.Pages.AddRange(dlg.Result);
                ShowEntry(dlg.Result[0]);
                SetStatus($"Imported {dlg.Result.Count} page(s)");
            }
        }

        private void ShowAddMenu(Point screenPoint)
        {
            var cms = BuildDarkMenu();
            cms.Items.AddRange(AddPageItems().ToArray());
            cms.Show(screenPoint);
        }

        private void AddPage(string type)
        {
            if (_cfg.Pages.Count >= MixConfig.MaxPages)
            {
                MessageBox.Show(this, $"Maximum of {MixConfig.MaxPages} pages reached.",
                               "Limit reached", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            MixPage page;
            switch (type)
            {
                case MixPage.TypeDeck:
                case MixPage.TypeMonitor:
                {
                    string name = FormPageNamePrompt.Show(this, "New page", $"Page {_cfg.Pages.Count + 1}");
                    if (string.IsNullOrWhiteSpace(name)) return;
                    page = type == MixPage.TypeDeck ? MixPage.NewDeck(name) : MixPage.NewMonitor(name);
                    break;
                }
                case MixPage.TypeClock:
                    if (HasClock) return;
                    page = MixPage.NewClock();
                    break;
                case MixPage.TypeMedia:
                    if (HasMedia) return;
                    page = MixPage.NewMedia();
                    break;
                default:
                    if (HasTouchpad) return;
                    page = MixPage.NewTouchpad();
                    break;
            }
            _cfg.Pages.Add(page);
            ShowEntry(page);
        }

        private void DeletePage(MixPage page)
        {
            var result = MessageBox.Show(this, $"Delete page \"{page.Label}\"?",
                                         "Confirm delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result != DialogResult.Yes) return;

            ReadUiIntoConfig();
            int idx = _cfg.Pages.IndexOf(page);
            _cfg.Pages.Remove(page);
            if (_selected == page)
            {
                _selected = null;   // don't let ReadUiIntoConfig write the panel into the deleted page
                if (_cfg.Pages.Count > 0) ShowEntry(_cfg.Pages[Math.Min(idx, _cfg.Pages.Count - 1)]);
                else ShowSettingsPage();
            }
            else
            {
                if (_selected?.Type == MixPage.TypeDeck) _deckEditing.SyncMoveTargets();
                RefreshSidebar();
            }
        }

        // ------------------------------------------------------------------
        // Entry switching -- a page / Settings, each with its own panel and
        // the Side Icon field above it:
        //   Deck / Media / Touchpad  background (Deck: buttons in the preview)
        //   Monitor                  background + cells (Monitor's own panel)
        //   Clock                    Monitor's Clock panel
        // ------------------------------------------------------------------

        private void ShowEntry(MixPage page)
        {
            ReadUiIntoConfig();
            _selected = page;
            _settingsSelected = false;

            switch (page.Type)
            {
                case MixPage.TypeMonitor:
                    if (_ucMonPage == null)
                    {
                        _ucMonPage = new UC_MonitorPageSettings { Dock = DockStyle.Top };
                        _ucMonPage.PreviewInvalidated += (s, e) => RefreshPreview();
                    }
                    HostPanel(_ucMonPage, page.SideIcon, page.Label, page.Monitor.Name ?? "");
                    _ucMonPage.ApplyConfig(page.Monitor, BgDir);
                    break;

                case MixPage.TypeClock:
                    if (_ucClock == null)
                    {
                        _ucClock = new UC_MonitorClockSettings { Dock = DockStyle.Top };
                        _ucClock.PreviewInvalidated += (s, e) => RefreshPreview();
                    }
                    HostPanel(_ucClock, page.SideIcon, page.Label);
                    _ucClock.ApplyConfig(page.Clock, BgDir, ClockFontsDir);
                    break;

                case MixPage.TypeDeck:
                case MixPage.TypeMedia:
                case MixPage.TypeTouchpad:
                    if (_ucBg == null)
                    {
                        _ucBg = new UC_MediaBgPanel { Dock = DockStyle.Top };
                        _ucBg.PreviewInvalidated += (s, e) => RefreshPreview();
                    }
                    HostPanel(_ucBg, page.SideIcon, page.Label, page.Deck != null ? page.Deck.Name ?? "" : null);
                    _ucBg.ApplyConfig(PageBg(page), BgDir, MixPage.TypeName(page.Type) + " Background");
                    break;

                default:   // unknown type: side icon only
                    HostPanel(null, page.SideIcon, page.Label);
                    break;
            }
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

        private static string PageBg(MixPage p) => p.Deck?.BgImage ?? p.Plain?.BgImage ?? "";

        private static void SetPageBg(MixPage p, string bg)
        {
            if (p.Deck != null) p.Deck.BgImage = bg ?? "";
            else if (p.Plain != null) p.Plain.BgImage = bg ?? "";
        }

        // ------------------------------------------------------------------
        // Deck pages -- DeckPageEditing works on this Mix's Deck pages only.
        // ------------------------------------------------------------------

        private IList<DeckPage> DeckPages() =>
            _cfg.Pages.Where(p => p.Deck != null).Select(p => p.Deck).ToList();

        private int CurrentDeckIndex() =>
            _settingsSelected || _selected?.Deck == null ? -1 : DeckPages().IndexOf(_selected.Deck);

        private void DeckPreview_DragOutside(object sender, DeckDragOutsideEventArgs e)
        {
            int from = CurrentDeckIndex();
            Point pt = sideView.PointToClient(e.ScreenPoint);
            int hit = sideView.ClientRectangle.Contains(pt) ? sideView.HitTest(pt) : EspSidebarRenderer.HitNone;
            int to = hit >= 0 && hit < _cfg.Pages.Count && _cfg.Pages[hit].Deck != null
                     ? DeckPages().IndexOf(_cfg.Pages[hit].Deck) : -1;
            e.Accept = from >= 0 && to >= 0 && _deckEditing.CanMoveTo(from, to);
            if (e.Accept && e.Released) _deckEditing.MoveButton(from, e.ButtonIndex, to);
        }

        private void UpdateDeckStatus()
        {
            var page = _settingsSelected ? null : _selected?.Deck;
            if (page != null)
                SetStatus($"Deck: {page.Name}  |  {page.Buttons.Count}/{DeckPreviewPanel.MaxButtons} buttons" + BgNote(page.BgImage));
        }

        private string BgNote(string bg) =>
            !string.IsNullOrEmpty(bg) && BgDir != null && !File.Exists(Path.Combine(BgDir, bg))
                ? "  [bg image not found on disk]" : "";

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
                _selected = null;
                _settingsBound = false;
                _cfg = new MixConfig();
                _jsonPath = dlg.FileName;
                ResolveRootFromJsonPath();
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
                    if (cfg.Pages == null) cfg.Pages = new List<MixPage>();
                    cfg.Pages.RemoveAll(p => p == null);

                    _selected = null;          // nothing of the old file is written back
                    _settingsBound = false;
                    _cfg = cfg;
                    _jsonPath = dlg.FileName;
                    ResolveRootFromJsonPath();
                    if (_cfg.Pages.Count > 0) ShowEntry(_cfg.Pages[0]);
                    else ShowSettingsPage();
                    UpdateJsonPathLabel();
                    _dirty.MarkSaved();

                    int unknown = _cfg.Pages.Count(p => p.Unknown != null);
                    if (unknown > 0)
                        MessageBox.Show(this,
                            $"{unknown} page(s) have no known \"type\" (an older Mix file, made before " +
                            "Mix kept its own pages?). They're kept as they are, but the device leaves them out.",
                            "Mix Editor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
                SetStatus($"Saved: {Path.GetFileName(_jsonPath)}");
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
        // Preview -- each page drawn by its own mode's renderer; a Deck page
        // is the Deck editor's interactive preview.
        // ------------------------------------------------------------------

        private void RefreshPreview()
        {
            ReadUiIntoConfig();
            RefreshSidebar();

            if (_settingsSelected)
            {
                ShowBitmap(MonitorPageRenderer.RenderBackgroundOnly(_ucSettings?.BgBitmap));
                SetStatus("Settings" + BgNote(_cfg.Settings.BgImage));
                return;
            }
            if (_selected == null)
            {
                ShowBitmap(TouchpadPreviewRenderer.RenderNoPreview("Add a page with + on the sidebar"));
                SetStatus("");
                return;
            }

            switch (_selected.Type)
            {
                case MixPage.TypeDeck:
                    deckPreview.AllowButtons = true;
                    _deckEditing.SyncMoveTargets();
                    deckPreview.SetPage(_selected.Deck, BgDir, IconsDir);
                    deckPreview.Visible = true;
                    picPreview.Visible = false;
                    UpdateDeckStatus();
                    return;

                case MixPage.TypeMonitor:
                    ShowBitmap(MonitorPageRenderer.Render(_selected.Monitor, _ucMonPage?.BgBitmap));
                    SetStatus($"Monitor: {_selected.Monitor.Name}" + BgNote(_selected.Monitor.BgImage));
                    return;

                case MixPage.TypeClock:
                    ShowBitmap(MonitorClockRenderer.Render(_selected.Clock, _ucClock?.FontTime, _ucClock?.FontSec,
                                                           _ucClock?.FontDate, _ucClock?.BgBitmap));
                    SetStatus("Clock" + BgNote(_selected.Clock.BgImage));
                    return;

                case MixPage.TypeMedia:
                    ShowBitmap(MediaPreviewRenderer.Render(_ucBg?.BgBitmap));
                    SetStatus("Media" + BgNote(_selected.Plain.BgImage));
                    return;

                case MixPage.TypeTouchpad:
                    ShowBitmap(TouchpadPreviewRenderer.Render(_ucBg?.BgBitmap));
                    SetStatus("Touchpad" + BgNote(_selected.Plain.BgImage));
                    return;

                default:
                    ShowBitmap(TouchpadPreviewRenderer.RenderNoPreview($"Unknown page type \"{_selected.Type}\""));
                    SetStatus("The device leaves this page out");
                    return;
            }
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

        private void SetStatus(string msg) => lblStatus.Text = msg;

        // ------------------------------------------------------------------
        // Config <-> UI sync: the shown panel back into its page / Settings
        // ------------------------------------------------------------------

        private void ReadUiIntoConfig()
        {
            if (_settingsSelected)
            {
                if (_ucSettings == null || !_settingsBound) return;
                _ucSettings.ReadConfig(_settingsProxy);
                _cfg.Settings.BgImage = _settingsProxy.BgImage;
                return;
            }
            var page = _selected;
            if (page == null) return;
            switch (page.Type)
            {
                case MixPage.TypeMonitor:
                    if (_ucMonPage != null && _ucMonPage.BoundPage == page.Monitor) _ucMonPage.ReadConfig(page.Monitor);
                    break;
                case MixPage.TypeClock:
                    _ucClock?.ReadConfig(page.Clock);
                    break;
                case MixPage.TypeDeck:
                case MixPage.TypeMedia:
                case MixPage.TypeTouchpad:
                    if (_ucBg != null) SetPageBg(page, _ucBg.ReadBgImage());
                    break;
            }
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
