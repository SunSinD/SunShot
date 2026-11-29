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

using ShareX.HelpersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace ShareX
{
    internal interface IWindowsOCRBackend
    {
        bool IsSupported { get; }
        OCRLanguage[] GetAvailableLanguages();
        Task<OCRResult> RecognizeAsync(Bitmap bmp, string languageTag, float scaleFactor, CancellationToken cancellationToken);
    }

    internal sealed class WindowsOCREngine : IWindowsOCRBackend
    {
        private const string SupportedVersion = "10.0.18362.0";

        public bool IsSupported => Helpers.OSVersion >= new Version(SupportedVersion);

        public OCRLanguage[] GetAvailableLanguages()
        {
            if (!IsSupported)
            {
                return Array.Empty<OCRLanguage>();
            }

            try
            {
                return OcrEngine.AvailableRecognizerLanguages
                    .Select(x => new OCRLanguage(x.DisplayName, x.LanguageTag))
                    .OrderBy(x => x.DisplayName)
                    .ToArray();
            }
            catch
            {
                return Array.Empty<OCRLanguage>();
            }
        }

        public async Task<OCRResult> RecognizeAsync(Bitmap bmp, string languageTag, float scaleFactor, CancellationToken cancellationToken)
        {
            if (bmp == null) throw new ArgumentNullException(nameof(bmp));

            if (!IsSupported)
            {
                throw new InvalidOperationException($"Windows OCR requires Windows 10 {SupportedVersion} or newer. Switch to PaddleOCR for built-in offline OCR.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            (int targetWidth, int targetHeight) = ComputeTargetSize(bmp.Width, bmp.Height, scaleFactor);
            float scaleX = (float)targetWidth / bmp.Width;
            float scaleY = (float)targetHeight / bmp.Height;
            string requestedTag = string.IsNullOrWhiteSpace(languageTag) ? "en" : languageTag.Trim();

            return await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Stopwatch sw = Stopwatch.StartNew();

                Language language = ResolveLanguage(requestedTag);
                OcrEngine engine = OcrEngine.TryCreateFromLanguage(language)
                    ?? throw new InvalidOperationException(
                        $"Windows OCR could not initialize the \"{language.DisplayName}\" language pack. Install it in Windows Settings or switch to PaddleOCR.");

                Bitmap scaled = null;
                bool ownsScaled = false;
                try
                {
                    if (targetWidth != bmp.Width || targetHeight != bmp.Height)
                    {
                        scaled = ImageHelpers.ResizeImage(bmp, targetWidth, targetHeight);
                        ownsScaled = true;
                    }
                    else
                    {
                        scaled = bmp;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    using InMemoryRandomAccessStream stream = new InMemoryRandomAccessStream();
                    scaled.Save(stream.AsStream(), ImageFormat.Bmp);
                    stream.Seek(0);

                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
                    using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync().AsTask(cancellationToken).ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();
                    OcrResult winResult = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);

                    bool isCjk = language.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                                 language.LanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
                    bool isRtl = language.LayoutDirection == LanguageLayoutDirection.Rtl;

                    List<OCRTextRegion> regions = new List<OCRTextRegion>();

                    foreach (OcrLine line in winResult.Lines)
                    {
                        string text;
                        if (isCjk)
                        {
                            text = string.Concat(line.Words.Select(w => w.Text));
                        }
                        else if (isRtl)
                        {
                            text = string.Join(" ", line.Words.Reverse().Select(w => w.Text));
                        }
                        else
                        {
                            text = line.Text;
                        }

                        if (string.IsNullOrWhiteSpace(text)) continue;

                        RectangleF bounds = ComputeLineBounds(line, scaleX, scaleY);
                        regions.Add(new OCRTextRegion(bounds, text.Trim(), 1f, isRtl));
                    }

                    sw.Stop();
                    return new OCRResult(regions, $"Windows OCR ({language.DisplayName})", sw.ElapsedMilliseconds);
                }
                finally
                {
                    if (ownsScaled)
                    {
                        scaled?.Dispose();
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        private static Language ResolveLanguage(string requestedTag)
        {
            Language language;
            try
            {
                language = new Language(requestedTag);
            }
            catch
            {
                throw new InvalidOperationException(
                    $"\"{requestedTag}\" is not a valid Windows OCR language tag. Choose an installed language or switch to PaddleOCR.");
            }

            if (OcrEngine.IsLanguageSupported(language))
            {
                return language;
            }

            // Allow matching a base tag (e.g. "en" -> "en-US") only when the same primary language is installed.
            string primary = requestedTag.Split('-')[0];
            Language sameLanguageMatch = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(l =>
                l.LanguageTag.Equals(requestedTag, StringComparison.OrdinalIgnoreCase) ||
                l.LanguageTag.StartsWith(primary + "-", StringComparison.OrdinalIgnoreCase));

            if (sameLanguageMatch != null && OcrEngine.IsLanguageSupported(sameLanguageMatch))
            {
                return sameLanguageMatch;
            }

            throw new InvalidOperationException(
                $"Windows OCR language \"{language.DisplayName}\" ({requestedTag}) is not installed on this PC. Install the language pack in Windows Settings or switch to PaddleOCR.");
        }

        internal static (int Width, int Height) ComputeTargetSize(int width, int height, float requestedScale, uint? maxDimensionOverride = null)
        {
            if (width <= 0 || height <= 0) return (Math.Max(1, width), Math.Max(1, height));

            float scale = float.IsNaN(requestedScale) || float.IsInfinity(requestedScale)
                ? 2f
                : Math.Clamp(requestedScale, 1f, 4f);

            int maxDim = (int)Math.Min(int.MaxValue, maxDimensionOverride ?? GetMaxImageDimensionSafe());
            double maxScaleBySide = Math.Min((double)maxDim / width, (double)maxDim / height);
            double maxScaleByPixels = Math.Sqrt((double)OCRBitmapAdapter.MaxImagePixels / ((long)width * height));
            double safeMax = Math.Min(maxScaleBySide, maxScaleByPixels);
            double effectiveScale = Math.Min(scale, safeMax);

            int targetW = Math.Clamp((int)Math.Floor(width * effectiveScale), 1, maxDim);
            int targetH = Math.Clamp((int)Math.Floor(height * effectiveScale), 1, maxDim);
            return (targetW, targetH);
        }

        private static uint GetMaxImageDimensionSafe()
        {
            try
            {
                uint dim = OcrEngine.MaxImageDimension;
                return dim > 0 ? dim : 2600u;
            }
            catch
            {
                return 2600u;
            }
        }

        private static RectangleF ComputeLineBounds(OcrLine line, float scaleX, float scaleY)
        {
            if (line.Words == null || line.Words.Count == 0)
            {
                return RectangleF.Empty;
            }

            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;

            foreach (OcrWord word in line.Words)
            {
                Windows.Foundation.Rect r = word.BoundingRect;
                if (r.X < minX) minX = r.X;
                if (r.Y < minY) minY = r.Y;
                if (r.X + r.Width > maxX) maxX = r.X + r.Width;
                if (r.Y + r.Height > maxY) maxY = r.Y + r.Height;
            }

            float invX = scaleX > 0f ? 1f / scaleX : 1f;
            float invY = scaleY > 0f ? 1f / scaleY : 1f;
            return RectangleF.FromLTRB((float)(minX * invX), (float)(minY * invY), (float)(maxX * invX), (float)(maxY * invY));
        }
    }
}
