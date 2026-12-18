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
    /// Mix editor > Import Pages: every page of the other modes' configs on
    /// the SD card (config\deck, monitor, media, touchpad), check the ones to
    /// copy into the Mix. The copies are the Mix's own -- editing them later
    /// doesn't touch the original config, and the other way round.
    /// </summary>
    public partial class FormMixImport : Form
    {
        private readonly int _room;      // pages the Mix still has room for
        private readonly bool _hasClock; // the Mix already has a Clock (one per Mix)
        private readonly bool _hasMedia; // ... a Media page (one per Mix)
        private readonly bool _hasTouchpad; // ... a Touchpad page (one per Mix)

        /// <summary>The checked pages, in list order (set on Import).</summary>
        public List<MixPage> Result { get; } = new List<MixPage>();

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int v = 1;
            DwmSetWindowAttribute(Handle, 20, ref v, sizeof(int));
        }

        /// <param name="root">SD card root (holds config\).</param>
        /// <param name="room">How many more pages fit in the Mix.</param>
        public FormMixImport(string root, int room, bool hasClock, bool hasMedia, bool hasTouchpad)
        {
            InitializeComponent();
            _room = room;
            _hasClock = hasClock;
            _hasMedia = hasMedia;
            _hasTouchpad = hasTouchpad;

            foreach (var btn in new[] { btnOk, btnCancel })
            {
                btn.BackColor = Color.FromArgb(55, 55, 58);
                btn.ForeColor = Color.FromArgb(220, 220, 220);
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
            }

            Fill(root);
            tvPages.AfterCheck += TvPages_AfterCheck;
            btnOk.Click += BtnOk_Click;
            UpdateCount();
        }

        // ------------------------------------------------------------------
        // List: one node per config file, its pages under it (Media /
        // Touchpad files are one page each, the file node itself). Each page
        // node's Tag is a factory for a fresh MixPage.
        // ------------------------------------------------------------------

        private void Fill(string root)
        {
            tvPages.BeginUpdate();
            AddMode(root, "deck", "Deck", path =>
            {
                var cfg = Load<DeckConfig>(path);
                return cfg?.Pages?.Select(p => (p.Name ?? "", (Func<MixPage>)(() =>
                    new MixPage { Type = MixPage.TypeDeck, Deck = Copy(p) }))).ToList();
            });
            AddMode(root, "monitor", "Monitor", path =>
            {
                var cfg = Load<MonitorConfig>(path);
                if (cfg == null) return null;
                var list = new List<(string, Func<MixPage>)>();
                if (cfg.Clock != null)
                    list.Add(("Clock", () => new MixPage { Type = MixPage.TypeClock, Clock = Copy(cfg.Clock) }));
                foreach (var p in cfg.Pages ?? new List<MonitorPageCfg>())
                {
                    var page = p;
                    list.Add((page.Name ?? "", () => new MixPage { Type = MixPage.TypeMonitor, Monitor = Copy(page) }));
                }
                return list;
            });
            AddMode(root, "media", "Media", path =>
            {
                var cfg = Load<MediaConfig>(path);
                return cfg == null ? null : new List<(string, Func<MixPage>)>
                {
                    (null, () => new MixPage { Type = MixPage.TypeMedia, Plain = new MixPlainPage { BgImage = cfg.BgImage ?? "" } })
                };
            });
            AddMode(root, "touchpad", "Touchpad", path =>
            {
                var cfg = Load<TouchpadConfig>(path);
                return cfg == null ? null : new List<(string, Func<MixPage>)>
                {
                    (null, () => new MixPage { Type = MixPage.TypeTouchpad, Plain = new MixPlainPage { BgImage = cfg.BgImage ?? "" } })
                };
            });
            tvPages.ExpandAll();
            if (tvPages.Nodes.Count > 0) tvPages.Nodes[0].EnsureVisible();
            tvPages.EndUpdate();

            if (tvPages.Nodes.Count == 0)
                tvPages.Nodes.Add(new TreeNode("(no configs found on the SD card)") { ForeColor = Color.Gray });
        }

        /// <summary>
        /// A node per config file of one mode. pages(path) gives (name, make)
        /// per page; a single page with a null name is the file node itself.
        /// </summary>
        private void AddMode(string root, string folder, string title,
                             Func<string, List<(string Name, Func<MixPage> Make)>> pages)
        {
            if (string.IsNullOrEmpty(root)) return;
            var dir = Path.Combine(root, "config", folder);
            if (!Directory.Exists(dir)) return;
            string[] files;
            try { files = Directory.GetFiles(dir, "*.json"); }
            catch { return; }

            foreach (var path in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var list = pages(path);
                if (list == null || list.Count == 0) continue;
                var fileNode = new TreeNode($"{title} / {Path.GetFileName(path)}");
                if (list.Count == 1 && list[0].Name == null)
                {
                    fileNode.Tag = list[0].Make;   // the file is the page
                }
                else
                {
                    fileNode.ForeColor = Color.FromArgb(150, 150, 150);
                    foreach (var (name, make) in list)
                        fileNode.Nodes.Add(new TreeNode(name) { Tag = make });
                }
                tvPages.Nodes.Add(fileNode);
            }
        }

        private static T Load<T>(string path) where T : class
        {
            try { return JsonConvert.DeserializeObject<T>(File.ReadAllText(path)); }
            catch { return null; }
        }

        /// <summary>Independent copy, so the Mix never shares objects with a loaded config.</summary>
        private static T Copy<T>(T o) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(o));

        // ------------------------------------------------------------------
        // Checking: a file node with pages under it checks / unchecks them all.
        // ------------------------------------------------------------------

        private bool _cascading;

        private void TvPages_AfterCheck(object sender, TreeViewEventArgs e)
        {
            if (_cascading) return;
            _cascading = true;
            try
            {
                foreach (TreeNode child in e.Node.Nodes) child.Checked = e.Node.Checked;
            }
            finally { _cascading = false; }
            UpdateCount();
        }

        private IEnumerable<TreeNode> CheckedPages()
        {
            foreach (TreeNode file in tvPages.Nodes)
            {
                if (file.Tag != null && file.Checked) yield return file;
                foreach (TreeNode page in file.Nodes)
                    if (page.Checked) yield return page;
            }
        }

        private void UpdateCount()
        {
            int n = CheckedPages().Count();
            lblCount.Text = $"{n} checked, room for {_room}";
            lblCount.ForeColor = n > _room ? Color.OrangeRed : Color.FromArgb(160, 160, 160);
            btnOk.Enabled = n > 0 && n <= _room;
        }

        private void BtnOk_Click(object sender, EventArgs e)
        {
            Result.Clear();
            // One Clock, one Media and one Touchpad per Mix: the first one
            // checked is taken (if the Mix has none yet), the rest left out.
            var single = new Dictionary<string, bool>
            {
                { MixPage.TypeClock, _hasClock },
                { MixPage.TypeMedia, _hasMedia },
                { MixPage.TypeTouchpad, _hasTouchpad },
            };
            var skipped = new Dictionary<string, int>();
            foreach (var node in CheckedPages())
            {
                var page = ((Func<MixPage>)node.Tag)();
                if (single.TryGetValue(page.Type, out bool taken))
                {
                    if (taken)
                    {
                        skipped.TryGetValue(page.Type, out int n);
                        skipped[page.Type] = n + 1;
                        continue;
                    }
                    single[page.Type] = true;
                }
                Result.Add(page);
            }
            if (skipped.Count > 0)
            {
                string list = string.Join("\n", skipped.Select(kv => $"{MixPage.TypeName(kv.Key)}: {kv.Value} page(s) left out"));
                MessageBox.Show(this, "A Mix has one Clock, one Media and one Touchpad:\n" + list,
                                "Import Pages", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            DialogResult = DialogResult.OK;
        }
    }
}
