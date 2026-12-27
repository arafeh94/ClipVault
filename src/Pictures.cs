using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;

namespace ClipVault
{
    /// <summary>The small copy of a picture that other devices get. The original stays where it was pinned. ClipVault for Android makes the same.</summary>
    static class Pictures
    {
        const int Longest = 1600;
        const long Quality = 50;
        const int Most = 370 * 1024; // with what is added to send it, under the 512 KB that one thing may have

        /// <summary>A JPEG, or null when it can't be made small enough.</summary>
        public static byte[] Small(string file)
        {
            using (var full = Image.FromFile(file))
                for (int longest = Longest; longest > 200; longest = longest * 3 / 4)
                {
                    double scale = Math.Min(1, (double)longest / Math.Max(full.Width, full.Height));
                    int w = Math.Max(1, (int)(full.Width * scale)), h = Math.Max(1, (int)(full.Height * scale));
                    using (var to = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                    using (var g = Graphics.FromImage(to))
                    using (var edges = new ImageAttributes())
                    using (var how = new EncoderParameters(1))
                    using (var ms = new MemoryStream())
                    {
                        g.Clear(Color.White); // JPEG has no transparency
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        edges.SetWrapMode(WrapMode.TileFlipXY); // otherwise the edges mix with nothing and get lighter
                        g.DrawImage(full, new Rectangle(0, 0, w, h), 0, 0, full.Width, full.Height, GraphicsUnit.Pixel, edges);
                        how.Param[0] = new EncoderParameter(Encoder.Quality, Quality);
                        to.Save(ms, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), how);
                        if (ms.Length <= Most) return ms.ToArray();
                    }
                }
            return null;
        }

        /// <summary>Writes a picture from another device as the PNG that everything here works with.</summary>
        public static Size ToPng(byte[] jpeg, string file)
        {
            using (var ms = new MemoryStream(jpeg))
            using (var from = Image.FromStream(ms)) { from.Save(file, ImageFormat.Png); return from.Size; }
        }
    }
}
