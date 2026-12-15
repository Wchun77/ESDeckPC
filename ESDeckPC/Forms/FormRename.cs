using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// Device > Rename...: the name an ESDeck shows on its own screen and
    /// under which ESDeckPC lists it. Same rule as the firmware (see
    /// HidReceiver.IsValidDeviceName): ASCII, 1..16 chars. Leading /
    /// trailing spaces are trimmed instead of rejected.
    /// </summary>
    public partial class FormRename : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int value = 1;
            DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
        }

        /// <summary>The accepted name (valid once DialogResult is OK).</summary>
        public string DeviceName { get; private set; }

        public FormRename() : this("", "") { }

        public FormRename(string currentName, string serial)
        {
            InitializeComponent();
            txtName.Text = currentName ?? "";
            if (!string.IsNullOrEmpty(serial))
                Text = $"Rename ESDeck (S/N {serial})";
            txtName.SelectAll();
        }

        private void txtName_TextChanged(object sender, EventArgs e)
        {
            lblError.Text = "";
        }

        private void btnOK_Click(object sender, EventArgs e)
        {
            string name = txtName.Text.Trim();
            if (name.Length == 0)
            {
                lblError.Text = "Name can't be empty";
                return;
            }
            if (!HidReceiver.IsValidDeviceName(name))
            {
                lblError.Text = "Only English letters, digits and symbols";
                return;
            }
            DeviceName = name;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
