using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ESDeckPC
{
    /// <summary>
    /// The icon Windows shows for a file / folder (what Explorer draws), as a
    /// Deck button icon: 100 x 100 PNG with transparency, like the Icon
    /// Importer writes. Taken from the shell's "jumbo" image list (256 px),
    /// so a program with a big icon comes out sharp; one that only has small
    /// icons (old tools: 32 / 48 px) gets scaled up and looks soft.
    /// UI thread only (the shell image list is COM, STA).
    /// </summary>
    internal static class ShellIcon
    {
        public const int OutputSize = 100;   // FormIcoImporter.OutputW / H, ui_deck.c's icon area

        // ---- Win32 ----
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot, yHotspot;
            public IntPtr hbmMask, hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public short bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        private const uint SHGFI_SYSICONINDEX = 0x4000;
        private const int SHIL_EXTRALARGE = 2;   // 48 px
        private const int SHIL_JUMBO = 4;        // 256 px
        private const int ILD_TRANSPARENT = 0x1;
        private static Guid IID_IImageList = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO sfi, uint size, uint flags);
        [DllImport("shell32.dll", EntryPoint = "#727")]
        private static extern int SHGetImageList(int iImageList, ref Guid riid, out IntPtr ppv);
        [DllImport("comctl32.dll")]
        private static extern IntPtr ImageList_GetIcon(IntPtr himl, int i, int flags);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")]
        private static extern int GetObject(IntPtr h, int size, out BITMAP bm);
        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        /// <summary>The 100 x 100 icon of path, or null if Windows has none for it.</summary>
        public static Bitmap Get(string path)
        {
            Bitmap big = FromImageList(path, SHIL_JUMBO, out Rectangle used);
            // No 256 px icon: Windows puts the small one in the top-left
            // corner of a 256 canvas. Take the 48 px one instead and scale it.
            if (big != null && used.Right <= 64 && used.Bottom <= 64)
            {
                var small = FromImageList(path, SHIL_EXTRALARGE, out _);
                if (small != null) { big.Dispose(); big = small; }
            }
            if (big == null) return null;
            using (big) return Fit(big, OutputSize);
        }

        private static Bitmap FromImageList(string path, int list, out Rectangle used)
        {
            used = Rectangle.Empty;
            var sfi = new SHFILEINFO();
            if (SHGetFileInfo(path, 0, ref sfi, (uint)Marshal.SizeOf(sfi), SHGFI_SYSICONINDEX) == IntPtr.Zero)
                return null;
            if (SHGetImageList(list, ref IID_IImageList, out IntPtr himl) != 0 || himl == IntPtr.Zero)
                return null;   // the IImageList pointer doubles as the HIMAGELIST (documented)
            IntPtr hIcon = ImageList_GetIcon(himl, sfi.iIcon, ILD_TRANSPARENT);
            Marshal.Release(himl);
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                var bmp = IconToBitmap(hIcon);
                if (bmp != null) used = OpaqueBounds(bmp);
                return bmp;
            }
            finally { DestroyIcon(hIcon); }
        }

        /// <summary>HICON -> 32 bpp ARGB, alpha kept (Icon.ToBitmap / Bitmap.FromHicon
        /// lose it for many icons). Icons without alpha use their mask.</summary>
        private static Bitmap IconToBitmap(IntPtr hIcon)
        {
            if (!GetIconInfo(hIcon, out ICONINFO ii)) return null;
            try
            {
                if (ii.hbmColor == IntPtr.Zero) return null;   // monochrome icon: not worth it
                GetObject(ii.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out BITMAP bm);
                int w = bm.bmWidth, h = bm.bmHeight;
                if (w <= 0 || h <= 0) return null;

                byte[] color = ReadBits(ii.hbmColor, w, h);
                if (color == null) return null;

                bool hasAlpha = false;
                for (int i = 3; i < color.Length; i += 4)
                    if (color[i] != 0) { hasAlpha = true; break; }
                if (!hasAlpha)
                {
                    // no alpha channel: opaque where the mask is black
                    byte[] mask = ii.hbmMask != IntPtr.Zero ? ReadBits(ii.hbmMask, w, h) : null;
                    for (int i = 0; i < w * h; i++)
                        color[i * 4 + 3] = mask == null || mask[i * 4] == 0 ? (byte)255 : (byte)0;
                }

                var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                Marshal.Copy(color, 0, data.Scan0, color.Length);   // top-down BGRA, as asked of GetDIBits
                bmp.UnlockBits(data);
                return bmp;
            }
            finally
            {
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            }
        }

        private static byte[] ReadBits(IntPtr hbm, int w, int h)
        {
            var bi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h,   // top-down
                biPlanes = 1,
                biBitCount = 32,
            };
            var bits = new byte[w * h * 4];
            IntPtr hdc = GetDC(IntPtr.Zero);
            try { return GetDIBits(hdc, hbm, 0, (uint)h, bits, ref bi, 0) == h ? bits : null; }
            finally { ReleaseDC(IntPtr.Zero, hdc); }
        }

        private static Rectangle OpaqueBounds(Bitmap bmp)
        {
            int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new byte[data.Stride * bmp.Height];
            Marshal.Copy(data.Scan0, px, 0, px.Length);
            bmp.UnlockBits(data);
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                    if (px[y * data.Stride + x * 4 + 3] > 8)
                    {
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
            return maxX < 0 ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        }

        /// <summary>src scaled into a size x size transparent square, centered.</summary>
        private static Bitmap Fit(Bitmap src, int size)
        {
            var dst = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                float k = Math.Min((float)size / src.Width, (float)size / src.Height);
                float w = src.Width * k, h = src.Height * k;
                using (var ia = new ImageAttributes())
                {
                    ia.SetWrapMode(WrapMode.TileFlipXY);   // no dark fringe at the edges
                    g.DrawImage(src, new Rectangle((int)((size - w) / 2), (int)((size - h) / 2), (int)w, (int)h),
                                0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                }
            }
            return dst;
        }

        // ------------------------------------------------------------------
        // Dropped files -> button fields
        // ------------------------------------------------------------------

        /// <summary>A .lnk without arguments becomes its target (like the
        /// other launch buttons: a plain path); one with arguments stays the
        /// shortcut, so they're kept (launch hands it to Explorer).</summary>
        public static string ResolveShortcut(string path)
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
            try
            {
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return path;
                dynamic shell = Activator.CreateInstance(type);
                try
                {
                    dynamic lnk = shell.CreateShortcut(path);
                    string target = lnk.TargetPath as string;
                    string args = lnk.Arguments as string;
                    Marshal.FinalReleaseComObject(lnk);
                    if (string.IsNullOrEmpty(target) || !string.IsNullOrWhiteSpace(args)) return path;
                    if (!File.Exists(target) && !Directory.Exists(target)) return path;   // e.g. a store app
                    return target;
                }
                finally { Marshal.FinalReleaseComObject(shell); }
            }
            catch { return path; }
        }

        /// <summary>Button label for a dropped path: the file name without
        /// extension (a folder: its name, a drive: "C:"), cut to what the
        /// ESP keeps (UI_DECK_CONFIG_LABEL_LEN = 32 incl. NUL, UTF-8).</summary>
        public static string LabelFor(string originalPath)
        {
            string p = originalPath.TrimEnd('\\', '/');
            string name = Directory.Exists(originalPath) ? Path.GetFileName(p) : Path.GetFileNameWithoutExtension(p);
            if (string.IsNullOrEmpty(name)) name = p;   // drive root
            return CutUtf8(name, 31);
        }

        private static string CutUtf8(string s, int maxBytes)
        {
            while (Encoding.UTF8.GetByteCount(s) > maxBytes) s = s.Substring(0, s.Length - 1);
            return s;
        }

        /// <summary>
        /// Saves icon as a PNG in iconsDir named after label (ASCII letters,
        /// digits, - _ ; at most UI_DECK_CONFIG_ICON_LEN - 1 = 31 chars with
        /// ".png"). Same picture already there under that name: reused;
        /// another picture: name_2, name_3... Returns the file name.
        /// </summary>
        public static string SavePng(Bitmap icon, string iconsDir, string label)
        {
            var sb = new StringBuilder();
            foreach (char c in label)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                    sb.Append(c);
                else if (c == ' ' || c == '.')
                    sb.Append('_');
            }
            string stem = sb.ToString().Trim('_');
            if (stem.Length == 0) stem = "app";

            byte[] png;
            using (var ms = new MemoryStream())
            {
                icon.Save(ms, ImageFormat.Png);
                png = ms.ToArray();
            }

            Directory.CreateDirectory(iconsDir);
            for (int n = 1; n < 100; n++)
            {
                string suffix = n == 1 ? "" : "_" + n;
                string s = stem.Length > 27 - suffix.Length ? stem.Substring(0, 27 - suffix.Length) : stem;
                string file = s + suffix + ".png";
                string full = Path.Combine(iconsDir, file);
                if (!File.Exists(full))
                {
                    File.WriteAllBytes(full, png);
                    return file;
                }
                if (SameBytes(File.ReadAllBytes(full), png)) return file;
            }
            throw new IOException("too many icons named " + stem);
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
