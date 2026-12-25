using ShareX;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

internal static class OCRRegressionChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await CheckBundledCpuInferenceAsync(check);
        await CheckPixelAdapterEdgeCasesAsync(check);
        await CheckWindowsBackendRoutingAsync(check);
        await CheckLifecycleAndIdleDisposalAsync(root, check);
        CheckStaWorkerBlockingCall(check);
    }

    private static async Task CheckBundledCpuInferenceAsync(Action<bool, string> check)
    {
        OCROptions cpuOpts = new OCROptions
        {
            Engine = OCREngine.PaddleOCR,
            UseGpu = false,
            SeparateParagraphs = true,
            SingleLine = false
        };

        // 1. Clear English + code + symbols (measures cold load + recognition)
        using (Bitmap englishCode = RenderLines(
            760, 160, Color.White, Color.Black, "Consolas", 20f,
            "const int port = 8080;",
            "SunShot OCR v0.2.0 works offline!"))
        {
            Stopwatch coldSw = Stopwatch.StartNew();
            OCRResult res = await OCRHelper.Recognize(englishCode, cpuOpts);
            coldSw.Stop();
            string text = res.GetText(singleLine: false, separateParagraphs: false);
            Console.WriteLine($"  [OCR cold CPU] {coldSw.ElapsedMilliseconds} ms (engine={res.EngineDisplayName}) -> {text.Replace(Environment.NewLine, " | ")}");
            check(res.EngineDisplayName == "PaddleOCR (CPU)", "default OCR explicitly runs on CPU");
            check(text.Contains("const int port = 8080;") && text.Contains("SunShot OCR v0.2.0 works offline!"),
                "bundled PP-OCRv6 small accurately reads English, code, and symbols");
        }

        // 2. French accents + ligature œ (warm latency)
        using (Bitmap french = RenderLines(
            820, 140, Color.White, Color.Black, "Segoe UI", 22f,
            "Été à Montréal : cœur, façade, garçon",
            "Noël, où es-tu ? Très bien !"))
        {
            Stopwatch warmSw = Stopwatch.StartNew();
            OCRResult res = await OCRHelper.Recognize(french, cpuOpts);
            warmSw.Stop();
            string text = res.GetText(singleLine: false, separateParagraphs: false);
            Console.WriteLine($"  [OCR warm CPU] {warmSw.ElapsedMilliseconds} ms -> {text.Replace(Environment.NewLine, " | ")}");
            check(text.Contains("Été") && text.Contains("Montréal") && text.Contains("façade") &&
                  text.Contains("garçon") && text.Contains("Noël") && text.Contains("où") && text.Contains("Très"),
                "bundled PP-OCRv6 small preserves French accents (É, à, é, ç, ë, ù, è)");
            check(text.Contains("cœur") || text.Contains("coeur"),
                "bundled PP-OCRv6 small reads French ligature cœur");
        }

        // 3. Multi-paragraph document + SingleLine toggle
        using (Bitmap multiPara = new Bitmap(760, 320, PixelFormat.Format32bppRgb))
        {
            using (Graphics g = Graphics.FromImage(multiPara))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using Font heading = new Font("Segoe UI", 26f, FontStyle.Bold);
                using Font body = new Font("Segoe UI", 14f, FontStyle.Regular);
                g.DrawString("Chapter One", heading, Brushes.Black, 24, 18);
                g.DrawString("First paragraph line one.", body, Brushes.Black, 24, 92);
                g.DrawString("First paragraph line two.", body, Brushes.Black, 24, 120);
                g.DrawString("Second paragraph after gap.", body, Brushes.Black, 24, 210);
            }

            OCRResult res = await OCRHelper.Recognize(multiPara, cpuOpts);
            string paraText = res.GetText(singleLine: false, separateParagraphs: true);
            string singleText = res.GetText(singleLine: true, separateParagraphs: true);
            string nl = Environment.NewLine;
            Console.WriteLine($"  [OCR paragraphs] {paraText.Replace(nl, "\\n")}");
            check(paraText.Contains("Chapter One") && paraText.Contains("First paragraph line one.") &&
                  paraText.Contains("Second paragraph after gap.") && paraText.Contains(nl + nl),
                "multi-paragraph screenshot separates paragraphs with blank lines");
            check(!singleText.Contains('\n') && singleText.Contains("Chapter One") && singleText.Contains("Second paragraph after gap."),
                "SingleLine flattens multi-paragraph OCR result cleanly");
        }

        // 4. Small UI text + narrow single-line crop (tests MinSideLength=64 upscale)
        using (Bitmap narrowCrop = RenderLines(
            360, 32, Color.White, Color.Black, "Segoe UI", 10f,
            "Download v0.2.0 (x64)"))
        {
            OCRResult res = await OCRHelper.Recognize(narrowCrop, cpuOpts);
            string text = res.GetText(singleLine: true);
            Console.WriteLine($"  [OCR narrow 32px] -> {text}");
            check(text.Contains("Download") && text.Contains("0.2.0"),
                "narrow 32px tall screenshot crop reads small UI text accurately");
        }

        // 5. Dark mode screenshot (light text on dark background)
        using (Bitmap darkTheme = RenderLines(
            640, 110, Color.FromArgb(30, 30, 30), Color.FromArgb(232, 232, 232), "Segoe UI", 18f,
            "Dark theme screenshot test 2026"))
        {
            OCRResult res = await OCRHelper.Recognize(darkTheme, cpuOpts);
            string text = res.GetText(singleLine: true);
            Console.WriteLine($"  [OCR dark theme] -> {text}");
            check(text.Contains("Dark theme screenshot test 2026"),
                "dark theme screenshot text reads accurately");
        }

        // 6. Transparent PNGs (both dark text and white text on transparent background)
        using (Bitmap darkOnTrans = RenderLines(
            600, 100, Color.Transparent, Color.Black, "Segoe UI", 20f,
            "Transparent dark text", pixelFormat: PixelFormat.Format32bppArgb))
        using (Bitmap lightOnTrans = RenderLines(
            600, 100, Color.Transparent, Color.White, "Segoe UI", 20f,
            "Transparent light text", pixelFormat: PixelFormat.Format32bppArgb))
        {
            string t1 = (await OCRHelper.Recognize(darkOnTrans, cpuOpts)).GetText(singleLine: true);
            string t2 = (await OCRHelper.Recognize(lightOnTrans, cpuOpts)).GetText(singleLine: true);
            Console.WriteLine($"  [OCR transparent] dark='{t1}' light='{t2}'");
            check(t1.Contains("Transparent dark text"), "dark text on transparent background flattens cleanly");
            check(t2.Contains("Transparent light text"), "white text on transparent background flattens cleanly onto dark canvas");
        }

        // 7. 180-degree rotated text (tests bundled TextLineOrientation CLS classifier)
        using (Bitmap upsideDown = RenderLines(
            640, 120, Color.White, Color.Black, "Segoe UI", 22f,
            "Upside down text check"))
        {
            upsideDown.RotateFlip(RotateFlipType.Rotate180FlipNone);
            OCRResult res = await OCRHelper.Recognize(upsideDown, cpuOpts);
            string text = res.GetText(singleLine: true);
            Console.WriteLine($"  [OCR 180 deg] -> {text}");
            check(text.Contains("Upside down text check"),
                "180-degree rotated text is corrected by TextLineOrientation classifier");
        }

        long privateMb = Process.GetCurrentProcess().PrivateMemorySize64 / (1024 * 1024);
        Console.WriteLine($"  [OCR metrics] Process private memory after warm CPU inference: {privateMb} MB");
    }

    private static async Task CheckPixelAdapterEdgeCasesAsync(Action<bool, string> check)
    {
        OCROptions cpuOpts = new OCROptions { Engine = OCREngine.PaddleOCR, UseGpu = false };

        // 24bppRgb + 32bppPArgb
        using (Bitmap bmp24 = RenderLines(500, 90, Color.White, Color.Black, "Segoe UI", 18f, "Format 24bpp check", pixelFormat: PixelFormat.Format24bppRgb))
        using (Bitmap bmpPArgb = RenderLines(500, 90, Color.White, Color.Black, "Segoe UI", 18f, "Format PArgb check", pixelFormat: PixelFormat.Format32bppPArgb))
        {
            string r24 = (await OCRHelper.Recognize(bmp24, cpuOpts)).GetText(singleLine: true);
            string rP = (await OCRHelper.Recognize(bmpPArgb, cpuOpts)).GetText(singleLine: true);
            check(r24.Contains("Format 24bpp check"), "24bppRgb bitmap adapts cleanly");
            check(rP.Contains("Format PArgb check"), "32bppPArgb bitmap adapts cleanly");
        }

        // 8bpp indexed bitmap with transparent palette + white foreground flattens onto dark background
        using (Bitmap indexedWhiteOnTrans = new Bitmap(360, 80, PixelFormat.Format8bppIndexed))
        {
            ColorPalette pal = indexedWhiteOnTrans.Palette;
            pal.Entries[0] = Color.FromArgb(0, 0, 0, 0);
            pal.Entries[1] = Color.FromArgb(255, 255, 255, 255);
            indexedWhiteOnTrans.Palette = pal;

            using Bitmap mask = RenderLines(360, 80, Color.Black, Color.White, "Segoe UI", 20f, "Indexed OK");
            BitmapData dst = indexedWhiteOnTrans.LockBits(new Rectangle(0, 0, 360, 80), ImageLockMode.WriteOnly, PixelFormat.Format8bppIndexed);
            try
            {
                byte[] row = new byte[dst.Stride];
                for (int y = 0; y < 80; y++)
                {
                    Array.Clear(row, 0, row.Length);
                    for (int x = 0; x < 360; x++)
                    {
                        if (mask.GetPixel(x, y).R > 128) row[x] = 1;
                    }
                    Marshal.Copy(row, 0, dst.Scan0 + y * dst.Stride, dst.Stride);
                }
            }
            finally
            {
                indexedWhiteOnTrans.UnlockBits(dst);
            }

            string idxText = (await OCRHelper.Recognize(indexedWhiteOnTrans, cpuOpts)).GetText(singleLine: true);
            Console.WriteLine($"  [OCR indexed transparent white] -> {idxText}");
            check(idxText.Contains("Indexed OK"), "8bpp indexed bitmap with transparent palette preserves white text");
        }

        // Tiny 2x2 image
        using (Bitmap tiny = new Bitmap(2, 2, PixelFormat.Format32bppRgb))
        {
            OCRResult tinyRes = await OCRHelper.Recognize(tiny, cpuOpts);
            check(tinyRes != null, "tiny 2x2 bitmap handles gracefully");
        }

        // Exception inside pixel handler still unlocks bitmap cleanly
        using (Bitmap unlockTest = new Bitmap(32, 32, PixelFormat.Format24bppRgb))
        {
            bool threw = false;
            try
            {
                OCRBitmapAdapter.WithPixelBuffer<int>(unlockTest, (_, _, _, _, _) => throw new InvalidOperationException("boom"));
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            // Re-locking proves previous LockBits was unlocked in finally
            BitmapData data = unlockTest.LockBits(new Rectangle(0, 0, 32, 32), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            unlockTest.UnlockBits(data);
            check(threw, "OCRBitmapAdapter unlocks bitmap cleanly when handler throws");
        }
    }

    private static async Task CheckWindowsBackendRoutingAsync(Action<bool, string> check)
    {
        IWindowsOCRBackend original = OCRHelper.WindowsBackend;
        try
        {
            MockWindowsBackend mock = new MockWindowsBackend();
            OCRHelper.WindowsBackend = mock;

            using Bitmap img = new Bitmap(100, 40, PixelFormat.Format32bppRgb);
            OCROptions winOpts = new OCROptions
            {
                Engine = OCREngine.WindowsOCR,
                Language = "ru-RU",
                ScaleFactor = 2.5f
            };

            OCRResult winRes = await OCRHelper.Recognize(img, winOpts);
            check(mock.LastLanguage == "ru-RU" && Math.Abs(mock.LastScale - 2.5f) < 0.01f && winRes.GetText() == "Привет мир",
                "WindowsOCR selection routes language and scale factor to Windows backend");

            winOpts.Language = "  ";
            winOpts.ScaleFactor = float.NaN;
            await OCRHelper.Recognize(img, winOpts);
            check(mock.LastLanguage == "en" && mock.LastScale == 2f,
                "Windows OCR receives normalized language and scale from the shared entry point");

            mock.ShouldFail = true;
            bool failed = false;
            try
            {
                await OCRHelper.Recognize(img, winOpts);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("PaddleOCR"))
            {
                failed = true;
            }
            check(failed, "WindowsOCR failure surfaces explicit error mentioning PaddleOCR instead of silently switching");
        }
        finally
        {
            OCRHelper.WindowsBackend = original;
        }
    }

    private static async Task CheckLifecycleAndIdleDisposalAsync(string root, Action<bool, string> check)
    {
        using PaddleOCREngineService service = new PaddleOCREngineService(idleTimeout: TimeSpan.FromMilliseconds(450));
        using Bitmap sample = RenderLines(520, 90, Color.White, Color.Black, "Segoe UI", 18f, "Lifecycle check 123");

        // Custom invalid folder falls back cleanly with notice and still recognizes text
        OCROptions badCustom = new OCROptions
        {
            Engine = OCREngine.PaddleOCR,
            UseGpu = false,
            CustomModelFolder = Path.Combine(root, "does-not-exist")
        };

        OCRResult fallbackRes = await service.RecognizeAsync(sample, badCustom);
        check(fallbackRes.GetText(singleLine: true).Contains("Lifecycle check 123") && !string.IsNullOrWhiteSpace(fallbackRes.Notice),
            "invalid custom model folder falls back to built-in model with notice");
        check(service.IsLoaded, "engine stays loaded immediately after recognition");

        // Concurrent requests serialize safely
        OCROptions normalOpts = new OCROptions { Engine = OCREngine.PaddleOCR, UseGpu = false };
        Task<OCRResult> t1 = service.RecognizeAsync(sample, normalOpts);
        Task<OCRResult> t2 = service.RecognizeAsync(sample, normalOpts);
        OCRResult[] both = await Task.WhenAll(t1, t2);
        check(both.All(r => r.GetText(singleLine: true).Contains("Lifecycle check 123")),
            "concurrent OCR requests complete safely");

        // Cancelled token before execution rejects cleanly
        using CancellationTokenSource preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        bool cancelled = false;
        try
        {
            await service.RecognizeAsync(sample, normalOpts, preCancelled.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        check(cancelled, "pre-cancelled OCR request throws OperationCanceledException");

        // Idle timeout disposes engine, then next request reloads cleanly
        await Task.Delay(900);
        check(!service.IsLoaded, "idle timeout disposes cached PaddleOCR engine to release memory");

        OCRResult reloaded = await service.RecognizeAsync(sample, normalOpts);
        check(service.IsLoaded && reloaded.GetText(singleLine: true).Contains("Lifecycle check 123"),
            "engine reloads cleanly after idle disposal");

        // Oversized image must not be treated as a GPU failure
        OCROptions gpuOpts = new OCROptions { Engine = OCREngine.PaddleOCR, UseGpu = true };
        string gpuEngineName = (await service.RecognizeAsync(sample, gpuOpts)).EngineDisplayName;
        using Bitmap oversized = new Bitmap(8000, 5001, PixelFormat.Format1bppIndexed);
        bool rejected = false;
        try
        {
            await service.RecognizeAsync(oversized, gpuOpts);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        OCRResult afterOversized = await service.RecognizeAsync(sample, gpuOpts);
        Console.WriteLine($"  [OCR GPU requested] {gpuEngineName} -> {afterOversized.EngineDisplayName}");
        check(rejected && afterOversized.EngineDisplayName == gpuEngineName,
            "oversized image is rejected without switching the engine to CPU");

        Task<OCRResult>[] pending = Enumerable.Range(0, 4).Select(_ => service.RecognizeAsync(sample, gpuOpts)).ToArray();
        service.Dispose();
        foreach (Task<OCRResult> request in pending)
        {
            try
            {
                await request;
            }
            catch (ObjectDisposedException)
            {
            }
        }
        service.Shutdown();
        service.Dispose();
        check(!service.IsLoaded, "OCR disposal safely drains concurrent work and repeated shutdown");
        bool disposed = false;
        try
        {
            await service.RecognizeAsync(sample, gpuOpts);
        }
        catch (ObjectDisposedException)
        {
            disposed = true;
        }
        check(disposed, "OCR requests after disposal are rejected cleanly");
    }

    private static void CheckStaWorkerBlockingCall(Action<bool, string> check)
    {
        using Bitmap sample = RenderLines(520, 90, Color.White, Color.Black, "Segoe UI", 18f, "STA worker test");
        string? output = null;
        Exception? error = null;

        Thread sta = new Thread(() =>
        {
            try
            {
                // Matches WorkerTask.DoOCR() blocking pattern on an STA thread with no WinForms message pump
                output = OCRHelper.OCR(sample, new OCROptions { Engine = OCREngine.PaddleOCR, UseGpu = false })
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        bool finished = sta.Join(TimeSpan.FromSeconds(20));

        check(finished && error == null && output != null && output.Contains("STA worker test"),
            "blocking OCR call on STA worker thread completes without deadlocking");
    }

    private static Bitmap RenderLines(
        int width,
        int height,
        Color background,
        Color foreground,
        string fontFamily,
        float fontSize,
        string line1,
        string? line2 = null,
        PixelFormat pixelFormat = PixelFormat.Format32bppRgb)
    {
        Bitmap bmp = new Bitmap(width, height, pixelFormat);
        using Graphics g = Graphics.FromImage(bmp);
        g.Clear(background);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.SmoothingMode = SmoothingMode.HighQuality;
        using Font font = new Font(fontFamily, fontSize, FontStyle.Regular);
        using SolidBrush brush = new SolidBrush(foreground);
        g.DrawString(line1, font, brush, 16, line2 == null ? Math.Max(2, (height - font.Height) / 2) : 18);
        if (line2 != null)
        {
            g.DrawString(line2, font, brush, 16, 18 + font.Height + 16);
        }
        return bmp;
    }

    private sealed class MockWindowsBackend : IWindowsOCRBackend
    {
        public bool IsSupported => true;
        public string? LastLanguage { get; private set; }
        public float LastScale { get; private set; }
        public bool ShouldFail { get; set; }

        public OCRLanguage[] GetAvailableLanguages() => new[] { new OCRLanguage("Russian", "ru-RU") };

        public Task<OCRResult> RecognizeAsync(Bitmap bmp, string languageTag, float scaleFactor, CancellationToken cancellationToken)
        {
            LastLanguage = languageTag;
            LastScale = scaleFactor;
            if (ShouldFail)
            {
                throw new InvalidOperationException("Windows OCR language pack missing; switch to PaddleOCR.");
            }
            return Task.FromResult(new OCRResult(
                new[] { new OCRTextRegion(new RectangleF(10, 10, 80, 20), "Привет мир", 1f) },
                "Windows OCR (Russian)",
                5));
        }
    }
}
