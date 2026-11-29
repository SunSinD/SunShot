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

using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX
{
    public static class OCRHelper
    {
        private static readonly PaddleOCREngineService PaddleService = new PaddleOCREngineService();
        private static IWindowsOCRBackend windowsBackend = new WindowsOCREngine();

        internal static IWindowsOCRBackend WindowsBackend
        {
            get => windowsBackend;
            set => windowsBackend = value ?? new WindowsOCREngine();
        }

        public static bool IsSupported => true;

        public static bool IsWindowsOcrSupported => WindowsBackend.IsSupported;

        public static OCRLanguage[] AvailableLanguages => WindowsBackend.GetAvailableLanguages();

        public static void ThrowIfNotSupported()
        {
            // Built-in PaddleOCR works offline on all supported Windows versions (Windows 10 2004+ x64).
        }

        public static Task<OCRResult> Recognize(Bitmap bmp, OCROptions options = null, CancellationToken cancellationToken = default)
        {
            if (bmp == null) throw new ArgumentNullException(nameof(bmp));

            OCROptions snapshot = options?.CloneSnapshot() ?? new OCROptions();

            if (snapshot.Engine == OCREngine.WindowsOCR)
            {
                return WindowsBackend.RecognizeAsync(bmp, snapshot.Language, snapshot.ScaleFactor, cancellationToken);
            }

            return PaddleService.RecognizeAsync(bmp, snapshot, cancellationToken);
        }

        public static async Task<string> OCR(Bitmap bmp, OCROptions options, CancellationToken cancellationToken = default)
        {
            OCROptions snapshot = options?.CloneSnapshot() ?? new OCROptions();
            OCRResult result = await Recognize(bmp, snapshot, cancellationToken).ConfigureAwait(false);
            return result.GetText(snapshot.SingleLine, snapshot.SeparateParagraphs);
        }

        public static async Task<string> OCR(Bitmap bmp, string languageTag = "en", float scaleFactor = 1f, bool singleLine = false)
        {
            OCROptions options = new OCROptions
            {
                Engine = OCREngine.PaddleOCR,
                Language = languageTag,
                ScaleFactor = scaleFactor,
                SingleLine = singleLine,
                SeparateParagraphs = true
            };

            return await OCR(bmp, options).ConfigureAwait(false);
        }

        public static void WarmupInBackground(OCROptions options = null)
        {
            OCROptions snapshot = options?.CloneSnapshot() ?? new OCROptions();
            if (snapshot.Engine == OCREngine.PaddleOCR)
            {
                _ = PaddleService.WarmupAsync(snapshot);
            }
        }

        public static void Shutdown()
        {
            PaddleService.Shutdown();
        }
    }
}
