#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Sdcb.SimdPaddleOCR;
using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace ShareX
{
    internal static class OCRBitmapAdapter
    {
        public const long MaxImagePixels = 40_000_000;

        public delegate T PixelSpanHandler<out T>(ReadOnlySpan<byte> pixels, int width, int height, int stride, ImagePixelFormat format);

        public static T WithPixelBuffer<T>(Bitmap source, PixelSpanHandler<T> handler)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (handler == null) throw new ArgumentNullException(nameof(handler));

            int width = source.Width;
            int height = source.Height;

            if (width <= 0 || height <= 0)
            {
                throw new ArgumentException("Image must have positive dimensions.", nameof(source));
            }

            long pixelCount = (long)width * height;
            if (pixelCount > MaxImagePixels)
            {
                throw new InvalidOperationException($"Image is too large for OCR ({width}x{height} exceeds the {MaxImagePixels:N0} pixel limit).");
            }

            Bitmap working = null;
            bool ownsWorking = false;

            try
            {
                if (NeedsNormalization(source))
                {
                    working = FlattenToOpaqueBgra32(source);
                    ownsWorking = true;
                }
                else
                {
                    working = source;
                }

                PixelFormat lockFormat = working.PixelFormat == PixelFormat.Format24bppRgb
                    ? PixelFormat.Format24bppRgb
                    : PixelFormat.Format32bppArgb;

                ImagePixelFormat ocrFormat = lockFormat == PixelFormat.Format24bppRgb
                    ? ImagePixelFormat.Bgr24
                    : ImagePixelFormat.Bgra32;

                Rectangle rect = new Rectangle(0, 0, working.Width, working.Height);
                BitmapData data = working.LockBits(rect, ImageLockMode.ReadOnly, lockFormat);

                try
                {
                    if (data.Stride > 0)
                    {
                        long byteLength = (long)data.Stride * working.Height;
                        if (byteLength > int.MaxValue)
                        {
                            throw new InvalidOperationException("Image buffer exceeds supported size.");
                        }

                        unsafe
                        {
                            ReadOnlySpan<byte> span = new ReadOnlySpan<byte>((byte*)data.Scan0, (int)byteLength);
                            return handler(span, working.Width, working.Height, data.Stride, ocrFormat);
                        }
                    }

                    // Negative stride (bottom-up DIB): copy into a top-down buffer because Sdcb rejects negative strides.
                    int absStride = Math.CheckedAbs(data.Stride);
                    long topDownBytes = (long)absStride * working.Height;
                    if (topDownBytes > int.MaxValue)
                    {
                        throw new InvalidOperationException("Image buffer exceeds supported size.");
                    }

                    byte[] topDown = new byte[(int)topDownBytes];
                    unsafe
                    {
                        byte* basePtr = (byte*)data.Scan0;
                        for (int y = 0; y < working.Height; y++)
                        {
                            // For negative stride, Scan0 points to the first scan line (top row in memory is y=0, step by data.Stride)
                            byte* srcRow = basePtr + (long)y * data.Stride;
                            new ReadOnlySpan<byte>(srcRow, absStride).CopyTo(topDown.AsSpan(y * absStride, absStride));
                        }
                    }

                    return handler(topDown, working.Width, working.Height, absStride, ocrFormat);
                }
                finally
                {
                    working.UnlockBits(data);
                }
            }
            finally
            {
                if (ownsWorking)
                {
                    working?.Dispose();
                }
            }
        }

        private static bool NeedsNormalization(Bitmap bitmap)
        {
            PixelFormat pf = bitmap.PixelFormat;
            if (pf == PixelFormat.Format24bppRgb || pf == PixelFormat.Format32bppRgb)
            {
                return false;
            }

            // Indexed, 16-bit, 48-bit, 64-bit, or alpha-bearing formats (32bppArgb / 32bppPArgb)
            // must be normalized/flattened so transparent areas don't carry black/garbage RGB under zero alpha.
            return true;
        }

        private static Bitmap FlattenToOpaqueBgra32(Bitmap source)
        {
            Color background = ChooseOpaqueBackground(source);
            Bitmap flat = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);

            try
            {
                using (Graphics g = Graphics.FromImage(flat))
                {
                    g.Clear(background);
                    g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
                    g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
                }

                return flat;
            }
            catch
            {
                flat.Dispose();
                throw;
            }
        }

        private static Color ChooseOpaqueBackground(Bitmap source)
        {
            bool mayHaveAlpha = (source.PixelFormat & PixelFormat.Alpha) != 0 ||
                                (source.PixelFormat & PixelFormat.PAlpha) != 0;

            if (!mayHaveAlpha && (source.PixelFormat & PixelFormat.Indexed) != 0)
            {
                try
                {
                    Color[] entries = source.Palette?.Entries;
                    if (entries != null)
                    {
                        for (int i = 0; i < entries.Length; i++)
                        {
                            if (entries[i].A < 250)
                            {
                                mayHaveAlpha = true;
                                break;
                            }
                        }
                    }
                }
                catch
                {
                    mayHaveAlpha = false;
                }
            }

            if (!mayHaveAlpha)
            {
                return Color.White;
            }

            // Sample up to ~2000 pixels across the image to check if transparent pixels exist
            // and whether visible foreground pixels are light (e.g. white text on transparent background).
            int stepX = Math.Max(1, source.Width / 45);
            int stepY = Math.Max(1, source.Height / 45);
            bool hasTransparency = false;
            double luminanceSum = 0;
            int opaqueSamples = 0;

            for (int y = 0; y < source.Height; y += stepY)
            {
                for (int x = 0; x < source.Width; x += stepX)
                {
                    Color c = source.GetPixel(x, y);
                    if (c.A < 250)
                    {
                        hasTransparency = true;
                    }
                    else
                    {
                        luminanceSum += (0.299 * c.R) + (0.587 * c.G) + (0.114 * c.B);
                        opaqueSamples++;
                    }
                }
            }

            if (hasTransparency && opaqueSamples > 0 && (luminanceSum / opaqueSamples) > 190.0)
            {
                return Color.FromArgb(30, 30, 30);
            }

            return Color.White;
        }

        internal static byte[] CopyBottomUpToTopDown(ReadOnlySpan<byte> raw, int width, int height, int negativeStride)
        {
            int absStride = Math.CheckedAbs(negativeStride);
            long topDownBytes = (long)absStride * height;
            if (topDownBytes > int.MaxValue)
            {
                throw new InvalidOperationException("Image buffer exceeds supported size.");
            }

            byte[] topDown = new byte[(int)topDownBytes];
            for (int y = 0; y < height; y++)
            {
                // For a contiguous bottom-up buffer where row 0 is at the end (height - 1 - y)
                int srcOffset = (height - 1 - y) * absStride;
                raw.Slice(srcOffset, absStride).CopyTo(topDown.AsSpan(y * absStride, absStride));
            }
            return topDown;
        }

        private static class Math
        {
            public static int Max(int a, int b) => System.Math.Max(a, b);
            public static int CheckedAbs(int value)
            {
                if (value == int.MinValue) throw new OverflowException("Stride overflow.");
                return System.Math.Abs(value);
            }
        }
    }
}
