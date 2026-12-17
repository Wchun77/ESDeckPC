using System.Drawing;
using System.IO;

namespace ESDeckPC
{
    /// <summary>
    /// Loading an image without keeping its file open. new Bitmap(path) /
    /// Image.FromFile keep the file locked for as long as the Bitmap lives
    /// (until it's disposed or garbage-collected), and a file left open on
    /// the SD card stops Finish &amp; Restart from ejecting it.
    /// </summary>
    public static class ImageFiles
    {
        /// <summary>A Bitmap with its own copy of the pixels; the file is closed again. Throws like new Bitmap(path).</summary>
        public static Bitmap Load(string path)
        {
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (var img = Image.FromStream(ms))
                return new Bitmap(img);
        }
    }
}
