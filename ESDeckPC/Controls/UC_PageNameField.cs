using System;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// "Page name" field for the editors' properties panel, the same as the
    /// Deck editor's: type the name, the sidebar follows as you type.
    /// </summary>
    public partial class UC_PageNameField : UserControl
    {
        private bool _binding;

        /// <summary>Raised when the user edits the name (not on Bind).</summary>
        public event EventHandler Changed;

        public string PageName => txtPageName.Text;

        public UC_PageNameField()
        {
            InitializeComponent();
            txtPageName.TextChanged += (s, e) =>
            {
                if (!_binding) Changed?.Invoke(this, EventArgs.Empty);
            };
        }

        /// <summary>Show this page's name, without raising Changed.</summary>
        public void Bind(string name)
        {
            _binding = true;
            try { txtPageName.Text = name ?? ""; }
            finally { _binding = false; }
        }
    }
}
