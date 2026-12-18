namespace ESDeckPC
{
    partial class UC_ThemePreview
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Component Designer generated code

        private void InitializeComponent()
        {
            this.grpTheme = new System.Windows.Forms.GroupBox();
            this.cmbTheme = new System.Windows.Forms.ComboBox();
            this.grpTheme.SuspendLayout();
            this.SuspendLayout();
            //
            // grpTheme
            //
            this.grpTheme.Controls.Add(this.cmbTheme);
            this.grpTheme.Dock = System.Windows.Forms.DockStyle.Fill;
            this.grpTheme.ForeColor = System.Drawing.Color.FromArgb(((int)(((byte)(210)))), ((int)(((byte)(210)))), ((int)(((byte)(210)))));
            this.grpTheme.Location = new System.Drawing.Point(0, 0);
            this.grpTheme.Name = "grpTheme";
            this.grpTheme.Size = new System.Drawing.Size(180, 76);
            this.grpTheme.TabIndex = 0;
            this.grpTheme.TabStop = false;
            this.grpTheme.Text = "Theme preview";
            //
            // cmbTheme
            //
            this.cmbTheme.BackColor = System.Drawing.Color.FromArgb(((int)(((byte)(45)))), ((int)(((byte)(45)))), ((int)(((byte)(48)))));
            this.cmbTheme.DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList;
            this.cmbTheme.FlatStyle = System.Windows.Forms.FlatStyle.Flat;
            this.cmbTheme.ForeColor = System.Drawing.Color.FromArgb(((int)(((byte)(220)))), ((int)(((byte)(220)))), ((int)(((byte)(220)))));
            this.cmbTheme.FormattingEnabled = true;
            this.cmbTheme.Location = new System.Drawing.Point(8, 33);
            this.cmbTheme.Name = "cmbTheme";
            this.cmbTheme.Size = new System.Drawing.Size(164, 22);
            this.cmbTheme.TabIndex = 0;
            //
            // UC_ThemePreview
            //
            this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 14F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.BackColor = System.Drawing.Color.FromArgb(((int)(((byte)(28)))), ((int)(((byte)(28)))), ((int)(((byte)(28)))));
            this.Controls.Add(this.grpTheme);
            this.Font = new System.Drawing.Font("Consolas", 9F);
            this.Margin = new System.Windows.Forms.Padding(4);
            this.Name = "UC_ThemePreview";
            this.Size = new System.Drawing.Size(180, 76);
            this.grpTheme.ResumeLayout(false);
            this.ResumeLayout(false);

        }

        #endregion

        private System.Windows.Forms.GroupBox grpTheme;
        private System.Windows.Forms.ComboBox cmbTheme;
    }
}
