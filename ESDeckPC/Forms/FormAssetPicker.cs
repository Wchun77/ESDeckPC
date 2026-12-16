using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ESDeckPC
{
    /// <summary>
    /// Thumbnail picker for one assets folder (side_icons, backgrounds,
    /// icons): every image shown, filter by name, double-click or OK to pick.
    /// "Other file..." still opens a normal file dialog for a file elsewhere.
    /// Use Pick(); it falls back to the file dialog when the folder isn't
    /// known (no config opened from the SD card yet).
    ///
    /// The window opens right away: the file list is read every time (new /
    /// removed files show up), thumbnails not made yet start as a blank tile
    /// and are filled in from a background thread. Made thumbnails are kept
    /// for as long as the app runs (ThumbCache), so opening again doesn't read
    /// the SD card again -- a file whose size or time changed is made again.
    /// </summary>
    public partial class FormAssetPicker : Form
    {
        private readonly string _dir;
        private readonly string _filter;          // OpenFileDialog filter for "Other file..."
        private readonly List<string> _names = new List<string>();
        private string _result;

        private readonly Size _thumb;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private List<string> _todo;   // paths whose thumbnail is made in the background, started once shown

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref Point lParam);
        private const int LVM_SETICONSPACING = 0x1000 + 53;
        private const int LVM_GETORIGIN = 0x1000 + 41;
        private const int LVM_SCROLL = 0x1000 + 20;

        private int _spacing;   // last LVM_SETICONSPACING value (cy << 16 | cx), 0 = not set yet

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int v = 1;
            DwmSetWindowAttribute(Handle, 20, ref v, sizeof(int));
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SetWindowTheme(lvAssets.Handle, "DarkMode_Explorer", null);   // dark scroll bar, themed selection
            FitColumns();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            lvAssets.Focus();   // selection drawn as active, not the gray "no focus" look
            if (_todo != null && _todo.Count > 0) StartThumbnails(_todo);   // needs the window handle (BeginInvoke)
            _todo = null;
        }

        /// <summary>
        /// Spread the columns over the whole width: as many cells of at least
        /// the thumbnail + room for the name as fit, then share out what's left
        /// (LargeIcon's fixed spacing otherwise leaves a strip on the right).
        /// The width always leaves room for the vertical scroll bar: going by
        /// ClientSize instead made the column count flip whenever the bar came
        /// or went, which re-arranged, which brought / removed the bar again --
        /// the flicker after clearing the filter.
        /// </summary>
        private void FitColumns()
        {
            if (!lvAssets.IsHandleCreated) return;
            int avail = lvAssets.Width - SystemInformation.BorderSize.Width * 2 - SystemInformation.VerticalScrollBarWidth;
            int min = Math.Max(_thumb.Width + 28, 110);
            int cols = Math.Max(1, avail / min);
            int cx = avail / cols, cy = _thumb.Height + 44;
            int spacing = (cy << 16) | (cx & 0xFFFF);
            if (spacing == _spacing) return;   // nothing to re-arrange
            _spacing = spacing;
            SendMessage(lvAssets.Handle, LVM_SETICONSPACING, IntPtr.Zero, (IntPtr)spacing);
            lvAssets.ArrangeIcons();
        }

        /// <summary>Scroll the view back to its top-left corner.</summary>
        private void ScrollToOrigin()
        {
            if (!lvAssets.IsHandleCreated || lvAssets.Items.Count == 0) return;
            var origin = Point.Empty;
            SendMessage(lvAssets.Handle, LVM_GETORIGIN, IntPtr.Zero, ref origin);
            if (origin.X != 0 || origin.Y != 0)
                SendMessage(lvAssets.Handle, LVM_SCROLL, (IntPtr)(-origin.X), (IntPtr)(-origin.Y));
        }

        private FormAssetPicker(string title, string dir, string[] patterns, string fileFilter, Size thumb, string current)
        {
            InitializeComponent();
            StyleDarkButtons();
            Text = title;
            _dir = dir;
            _filter = fileFilter;
            _thumb = thumb;
            lblFolder.Text = dir;

            var images = new ImageList { ImageSize = thumb, ColorDepth = ColorDepth.Depth32Bit };
            lvAssets.LargeImageList = images;
            _todo = new List<string>();   // paths without a usable cached thumbnail
            var blank = BlankTile(thumb);
            foreach (var path in patterns.SelectMany(p => Directory.GetFiles(dir, p)).Distinct(StringComparer.OrdinalIgnoreCase)
                                         .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(path);
                var cached = ThumbCache.Get(path, thumb);
                // The ImageList may hold on to these until its handle exists:
                // cached and blank bitmaps are never disposed.
                images.Images.Add(name, cached ?? blank);
                if (cached == null) _todo.Add(path);
                _names.Add(name);
            }
            Fill("");
            SelectName(current);

            txtFilter.TextChanged += (s, e) => Fill(txtFilter.Text.Trim());
            lvAssets.ItemActivate += (s, e) => Accept();
            lvAssets.Resize += (s, e) => FitColumns();   // the control's own size, not its client area (see FitColumns)
            lvAssets.SelectedIndexChanged += (s, e) => btnOk.Enabled = lvAssets.SelectedItems.Count > 0;
            btnOk.Click += (s, e) => Accept();
            btnOther.Click += BtnOther_Click;
            btnOk.Enabled = lvAssets.SelectedItems.Count > 0;
        }

        // ------------------------------------------------------------------
        // Background thumbnails
        // ------------------------------------------------------------------

        /// <summary>Make the missing thumbnails off the UI thread, each put in as it's done.</summary>
        private void StartThumbnails(List<string> paths)
        {
            var token = _cts.Token;
            var size = _thumb;
            Task.Run(() =>
            {
                foreach (var path in paths)
                {
                    if (token.IsCancellationRequested) return;
                    var bmp = ThumbCache.Make(path, size);   // cached; the cache owns it
                    try
                    {
                        BeginInvoke((Action)(() => SetThumb(Path.GetFileName(path), bmp)));
                    }
                    catch (InvalidOperationException) { return; }   // window already closed (ObjectDisposedException too)
                }
            }, token);
        }

        private void SetThumb(string name, Bitmap bmp)
        {
            if (IsDisposed || _cts.IsCancellationRequested) return;
            var images = lvAssets.LargeImageList;
            int idx = images?.Images.IndexOfKey(name) ?? -1;
            if (idx < 0) return;
            images.Images[idx] = bmp;    // copied into the ImageList, key kept
            var it = lvAssets.Items[name];
            if (it != null) lvAssets.RedrawItems(it.Index, it.Index, true);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _cts.Cancel();   // the thread stops after the thumbnail it's on (still cached)
            base.OnFormClosed(e);
        }

        private static readonly Dictionary<Size, Bitmap> _blanks = new Dictionary<Size, Bitmap>();

        /// <summary>Placeholder tile, one per thumbnail size, kept (never disposed).</summary>
        private static Bitmap BlankTile(Size size)
        {
            if (_blanks.TryGetValue(size, out var bmp)) return bmp;
            bmp = new Bitmap(size.Width, size.Height);
            using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(0x2a, 0x2a, 0x2a));
            _blanks[size] = bmp;
            return bmp;
        }

        /// <summary>
        /// Thumbnails made so far, for as long as the app runs: by path and
        /// thumbnail size, valid while the file's size and write time are the
        /// same. Thread-safe (the picker's background thread fills it).
        /// </summary>
        private static class ThumbCache
        {
            private sealed class Entry
            {
                public long Length;
                public DateTime WriteTime;
                public Bitmap Bmp;
            }

            private static readonly Dictionary<string, Entry> _map =
                new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            private static readonly object _lock = new object();

            private static string Key(string path, Size size) => $"{size.Width}x{size.Height}|{path}";

            private static bool Stat(string path, out long length, out DateTime writeTime)
            {
                try
                {
                    var fi = new FileInfo(path);
                    length = fi.Length;
                    writeTime = fi.LastWriteTimeUtc;
                    return true;
                }
                catch
                {
                    length = 0;
                    writeTime = DateTime.MinValue;
                    return false;
                }
            }

            /// <summary>The cached thumbnail if the file hasn't changed, else null.</summary>
            public static Bitmap Get(string path, Size size)
            {
                if (!Stat(path, out long len, out DateTime t)) return null;
                lock (_lock)
                {
                    return _map.TryGetValue(Key(path, size), out var e) && e.Length == len && e.WriteTime == t
                        ? e.Bmp : null;
                }
            }

            /// <summary>Make (or reuse) the thumbnail and keep it. The cache owns the bitmap: don't dispose it.</summary>
            public static Bitmap Make(string path, Size size)
            {
                var hit = Get(path, size);
                if (hit != null) return hit;

                Stat(path, out long len, out DateTime t);   // before reading: a file still being copied changes after
                var bmp = Thumbnail(path, size);
                // A thumbnail this replaces (the file changed) isn't disposed: a
                // picker's ImageList may still refer to it. Rare and small.
                lock (_lock)
                    _map[Key(path, size)] = new Entry { Length = len, WriteTime = t, Bmp = bmp };
                return bmp;
            }
        }

        private void Fill(string filter)
        {
            // Keep the selection if it's still in the filtered list.
            string selected = lvAssets.SelectedItems.Count > 0 ? lvAssets.SelectedItems[0].Name : null;

            // Back to the top first: the view keeps its scroll position across
            // Clear(), so after scrolling down (or opening with the current file
            // further down the list) a short filtered list sat above the visible
            // area -- count shown, list empty.
            ScrollToOrigin();

            lvAssets.BeginUpdate();
            lvAssets.Items.Clear();
            foreach (var n in _names)
                if (filter.Length == 0 || n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                    lvAssets.Items.Add(new ListViewItem(n, n) { Name = n });
            lvAssets.EndUpdate();
            ScrollToOrigin();
            lblCount.Text = $"{lvAssets.Items.Count} / {_names.Count}";

            SelectName(selected);
            btnOk.Enabled = lvAssets.SelectedItems.Count > 0;
        }

        private void SelectName(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            var it = lvAssets.Items[name];
            if (it == null) return;
            it.Selected = true;
            it.Focused = true;
            it.EnsureVisible();
        }

        private void Accept()
        {
            if (lvAssets.SelectedItems.Count == 0) return;
            _result = Path.Combine(_dir, lvAssets.SelectedItems[0].Name);
            DialogResult = DialogResult.OK;
        }

        private void BtnOther_Click(object sender, EventArgs e)
        {
            string picked = BrowseFile(this, Text, _filter, _dir);
            if (picked == null) return;
            _result = picked;
            DialogResult = DialogResult.OK;
        }

        /// <summary>The image fitted (aspect kept) on a dark tile the size of the thumbnail.</summary>
        private static Bitmap Thumbnail(string path, Size size)
        {
            var bmp = new Bitmap(size.Width, size.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(0x2a, 0x2a, 0x2a));
                try
                {
                    using (var ms = new MemoryStream(File.ReadAllBytes(path)))
                    using (var img = Image.FromStream(ms, false, false))
                    {
                        float k = Math.Min(1f, Math.Min((float)size.Width / img.Width, (float)size.Height / img.Height));
                        int w = Math.Max(1, (int)(img.Width * k)), h = Math.Max(1, (int)(img.Height * k));
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
                    }
                }
                catch
                {
                    using (var pen = new Pen(Color.OrangeRed, 2))
                    {
                        g.DrawLine(pen, 8, 8, size.Width - 8, size.Height - 8);
                        g.DrawLine(pen, size.Width - 8, 8, 8, size.Height - 8);
                    }
                }
            }
            return bmp;
        }

        private static string BrowseFile(IWin32Window owner, string title, string filter, string dir)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = title;
                dlg.Filter = filter;
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.FileName : null;
            }
        }

        private void StyleDarkButtons()
        {
            foreach (var btn in new[] { btnOk, btnCancel, btnOther })
            {
                btn.BackColor = Color.FromArgb(55, 55, 58);
                btn.ForeColor = Color.FromArgb(220, 220, 220);
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 80);
                btn.Font = new Font("Consolas", 8.5f);
            }
        }

        // ------------------------------------------------------------------
        // Entry points
        // ------------------------------------------------------------------

        /// <summary>
        /// Full path of the picked file, or null if cancelled. dir = the
        /// assets folder (null / missing: plain file dialog instead).
        /// patterns e.g. "*.png" or "*.jpg;*.jpeg".
        /// </summary>
        public static string Pick(IWin32Window owner, string title, string dir, string patterns, Size thumb, string current)
        {
            var pats = patterns.Split(';');
            string filter = $"Image ({patterns})|{patterns}";
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return BrowseFile(owner, title, filter, null);
            using (var dlg = new FormAssetPicker(title, dir, pats, filter, thumb, current))
                return dlg.ShowDialog(owner) == DialogResult.OK ? dlg._result : null;
        }

        public static readonly Size SideIconThumb = new Size(64, 64);
        public static readonly Size BackgroundThumb = new Size(150, 100);
        public static readonly Size IconThumb = new Size(80, 80);
    }
}
