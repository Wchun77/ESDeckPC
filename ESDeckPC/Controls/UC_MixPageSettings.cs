using System;
using System.Linq;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// Mix editor: what one Mix entry refers to -- mode, config file (listed
    /// from the SD card's config\&lt;mode&gt;) and, for Deck / Monitor, which
    /// page of it. Writes straight into the bound MixPageCfg.
    /// </summary>
    public partial class UC_MixPageSettings : UserControl
    {
        private MixPageCfg _page;
        private string _root;
        private bool _binding;

        /// <summary>Raised after the entry changed (mode / config / page).</summary>
        public event EventHandler Changed;

        public UC_MixPageSettings()
        {
            InitializeComponent();
            cmbMode.Items.AddRange(MixPageCfg.Modes.Cast<object>().ToArray());
            cmbMode.SelectedIndexChanged += CmbMode_SelectedIndexChanged;
            cmbConfig.SelectedIndexChanged += CmbConfig_SelectedIndexChanged;
            cmbPage.SelectedIndexChanged += CmbPage_SelectedIndexChanged;
        }

        /// <summary>root = the SD card folder holding config\ and assets\ (null = unknown).</summary>
        public void Bind(MixPageCfg page, string root)
        {
            _page = page;
            _root = root;
            _binding = true;
            try
            {
                cmbMode.SelectedItem = page.Mode;
                FillConfigs();
                FillPages();
            }
            finally
            {
                _binding = false;
            }
            UpdateProblem();
        }

        private void FillConfigs()
        {
            cmbConfig.Items.Clear();
            var names = MixRefs.ListConfigs(_root, _page.Mode);
            // Keep the current name selectable even if the file is gone, so
            // opening a config with a dangling reference doesn't silently change it.
            if (!string.IsNullOrEmpty(_page.Config) && !names.Contains(_page.Config))
                names.Insert(0, _page.Config);
            cmbConfig.Items.AddRange(names.Cast<object>().ToArray());
            cmbConfig.SelectedItem = string.IsNullOrEmpty(_page.Config) ? null : _page.Config;
        }

        private void FillPages()
        {
            cmbPage.Items.Clear();
            cmbPage.Enabled = _page.HasPages;
            if (!_page.HasPages) return;
            var names = MixRefs.ListPages(_root, _page);
            if (!string.IsNullOrEmpty(_page.Page) && !names.Contains(_page.Page))
                names.Insert(0, _page.Page);
            cmbPage.Items.AddRange(names.Cast<object>().ToArray());
            cmbPage.SelectedItem = string.IsNullOrEmpty(_page.Page) ? null : _page.Page;
        }

        private void CmbMode_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding || _page == null || !(cmbMode.SelectedItem is string mode) || mode == _page.Mode) return;
            _page.Mode = mode;
            _page.Config = MixRefs.ListConfigs(_root, mode).FirstOrDefault() ?? "";
            _page.Page = null;
            Refill();
        }

        private void CmbConfig_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding || _page == null || !(cmbConfig.SelectedItem is string cfg) || cfg == _page.Config) return;
            _page.Config = cfg;
            _page.Page = null;
            Refill();
        }

        private void CmbPage_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding || _page == null || !(cmbPage.SelectedItem is string page) || page == _page.Page) return;
            _page.Page = page;
            UpdateProblem();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Mode / config changed: relist, pick the first page by default.</summary>
        private void Refill()
        {
            _binding = true;
            try
            {
                FillConfigs();
                if (_page.HasPages && string.IsNullOrEmpty(_page.Page))
                    _page.Page = MixRefs.ListPages(_root, _page).FirstOrDefault();
                if (!_page.HasPages) _page.Page = null;
                FillPages();
            }
            finally
            {
                _binding = false;
            }
            UpdateProblem();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateProblem()
        {
            lblProblem.Text = _page == null ? "" : MixRefs.Problem(_root, _page) ?? "";
        }
    }
}
