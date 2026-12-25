using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using ShareX;
using ShareX.HelpersLib;

internal static class OCRChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        CheckLegacyProfileUpgrade(root, check);
        CheckNormalization(check);
        CheckFormattingAndParagraphs(check);
        CheckMultiColumnAndCjk(check);
        CheckYamlDictionaryParser(root, check);
        CheckCustomModelResolution(root, check);
        CheckLocalizedForms(check);
        CheckLanguageFallback(check);
        CheckPreviewInput(check);
    }

    private static void CheckLegacyProfileUpgrade(string root, Action<bool, string> check)
    {
        string profileDir = Path.Combine(root, "ocr-legacy-013");
        Directory.CreateDirectory(profileDir);
        string appPath = Path.Combine(profileDir, "ApplicationConfig.json");

        JObject legacyConfig = new JObject
        {
            ["ApplicationVersion"] = "0.1.3",
            ["DefaultTaskSettings"] = new JObject
            {
                ["CaptureSettings"] = new JObject
                {
                    ["OCROptions"] = new JObject
                    {
                        ["Language"] = "fr-CA",
                        ["ScaleFactor"] = 3.5f,
                        ["SingleLine"] = true,
                        ["Silent"] = true,
                        ["AutoCopy"] = true,
                        ["CloseWindowAfterOpeningServiceLink"] = true,
                        ["SelectedServiceLink"] = 1,
                        ["ServiceLinks"] = new JArray
                        {
                            new JObject { ["Name"] = "Custom A", ["URL"] = "https://example.com/a?q={0}" },
                            new JObject { ["Name"] = "Custom B", ["URL"] = "https://example.com/b?q={0}" }
                        }
                    }
                }
            }
        };

        File.WriteAllText(appPath, legacyConfig.ToString());
        ApplicationConfig loaded = ApplicationConfig.Load(appPath, fallbackSupport: false);
        OCROptions opts = loaded.DefaultTaskSettings.CaptureSettings.OCROptions;

        check(opts != null, "OCR 0.1.3 profile loads OCROptions");
        check(opts.Engine == OCREngine.PaddleOCR, "OCR 0.1.3 profile defaults Engine to PaddleOCR");
        check(opts.SeparateParagraphs, "OCR 0.1.3 profile defaults SeparateParagraphs to true");
        check(!opts.UseGpu, "OCR 0.1.3 profile defaults UseGpu to false");
        check(opts.CustomModelFolder == "", "OCR 0.1.3 profile defaults CustomModelFolder to empty");
        check(opts.Language == "fr-CA", "OCR 0.1.3 profile preserves Language");
        check(Math.Abs(opts.ScaleFactor - 3.5f) < 0.01f, "OCR 0.1.3 profile preserves ScaleFactor");
        check(opts.SingleLine && opts.Silent && opts.AutoCopy && opts.CloseWindowAfterOpeningServiceLink, "OCR 0.1.3 profile preserves boolean options");
        check(opts.ServiceLinks.Count == 2 && opts.ServiceLinks[1].Name == "Custom B" && opts.SelectedServiceLink == 1, "OCR 0.1.3 profile preserves custom ServiceLinks and selection");

        // Round-trip save and reload with new properties
        opts.Engine = OCREngine.WindowsOCR;
        opts.UseGpu = true;
        opts.SeparateParagraphs = false;
        opts.CustomModelFolder = @"C:\Models\Medium";
        opts.WindowWidth = 1020;
        opts.WindowHeight = 640;
        opts.SplitterDistance = 540;
        loaded.Save(appPath);

        ApplicationConfig reloaded = ApplicationConfig.Load(appPath, fallbackSupport: false);
        OCROptions r = reloaded.DefaultTaskSettings.CaptureSettings.OCROptions;
        check(r.Engine == OCREngine.WindowsOCR && r.UseGpu && !r.SeparateParagraphs && r.CustomModelFolder == @"C:\Models\Medium", "OCR new options round-trip through SettingsBase");
        check(r.WindowWidth == 1020 && r.WindowHeight == 640 && r.SplitterDistance == 540, "OCR window geometry round-trips");
    }

    private static void CheckNormalization(Action<bool, string> check)
    {
        OCROptions opts = new OCROptions
        {
            Engine = (OCREngine)999,
            Language = "  ",
            ScaleFactor = float.NaN,
            CustomModelFolder = "  C:\\test  ",
            ServiceLinks = null,
            SelectedServiceLink = 42,
            WindowWidth = -10,
            WindowHeight = -20,
            SplitterDistance = -5
        };

        opts.Normalize();
        check(opts.Engine == OCREngine.PaddleOCR, "invalid OCR engine normalizes to PaddleOCR");
        check(opts.Language == "en", "blank OCR language normalizes to en");
        check(Math.Abs(opts.ScaleFactor - 2f) < 0.01f, "NaN scale factor normalizes to 2.0");
        check(opts.CustomModelFolder == @"C:\test", "custom model folder is trimmed");
        check(opts.ServiceLinks != null && opts.ServiceLinks.Count == OCROptions.DefaultServiceLinks.Count, "null service links restore defaults");
        check(opts.SelectedServiceLink == 0, "out-of-range SelectedServiceLink resets to 0");
        check(opts.WindowWidth == 0 && opts.WindowHeight == 0 && opts.SplitterDistance == 0, "negative window geometry clamps to 0");

        opts.ScaleFactor = 99f;
        opts.Normalize();
        check(Math.Abs(opts.ScaleFactor - 4f) < 0.01f, "excessive scale factor clamps to 4.0");

        opts.ServiceLinks = new List<ServiceLink> { null, new ServiceLink("Custom", "https://example.com/?q={0}") };
        opts.SelectedServiceLink = 99;
        OCROptions snapshot = opts.CloneSnapshot();
        check(snapshot.ServiceLinks.Count == 1 && snapshot.SelectedServiceLink == 0 && opts.ServiceLinks.Count == 2,
            "OCR snapshot removes null links and normalizes selection without mutating saved options");
        snapshot.ServiceLinks[0].Name = "Changed";
        snapshot.ServiceLinks[0].URL = "https://example.org/{0}";
        snapshot.ServiceLinks.Clear();
        check(opts.ServiceLinks[1].Name == "Custom" && opts.ServiceLinks[1].URL == "https://example.com/?q={0}",
            "OCR snapshot isolates both the service list and mutable links");
        opts.ServiceLinks.Clear();
        opts.SelectedServiceLink = -1;
        check(opts.CloneSnapshot().SelectedServiceLink == 0, "OCR snapshot normalizes an empty service list selection");
        opts.ServiceLinks = null;
        check(opts.CloneSnapshot().ServiceLinks.Count == OCROptions.DefaultServiceLinks.Count && opts.ServiceLinks == null,
            "OCR snapshot restores null service defaults without mutating saved options");
    }

    private static void CheckFormattingAndParagraphs(Action<bool, string> check)
    {
        List<OCRTextRegion> regions = new List<OCRTextRegion>
        {
            // Heading (larger font height = 36)
            new OCRTextRegion(new RectangleF(20, 10, 260, 36), "Project Title", 0.99f),
            // Paragraph 1, line 1 (split into two fragments on same line)
            new OCRTextRegion(new RectangleF(20, 62, 120, 18), "Hello", 0.98f),
            new OCRTextRegion(new RectangleF(150, 63, 130, 18), "world!", 0.97f),
            // Paragraph 1, line 2 (normal spacing ~6 px)
            new OCRTextRegion(new RectangleF(20, 86, 260, 18), "Second line here.", 0.96f),
            // Paragraph 1, line 3 (normal spacing ~6 px)
            new OCRTextRegion(new RectangleF(20, 110, 260, 18), "Third line here.", 0.96f),
            // Paragraph 2 (large gap ~36 px)
            new OCRTextRegion(new RectangleF(20, 164, 260, 18), "New paragraph starts.", 0.95f),
            // Low confidence noise (should be filtered out)
            new OCRTextRegion(new RectangleF(20, 200, 40, 16), "###", 0.30f)
        };

        OCRResult res = new OCRResult(regions, "Test", 10, minScore: OCRResult.DefaultMinScore);
        check(res.Lines.Count == 5, "fragmented line merged and low-confidence region filtered");
        check(res.Lines[1].Text == "Hello world!", "same-line fragments joined with space in left-to-right order");
        check(res.Lines[1].StartsParagraph, "heading height change starts a new paragraph");
        check(!res.Lines[2].StartsParagraph && !res.Lines[3].StartsParagraph, "regular line spacing stays in same paragraph");
        check(res.Lines[4].StartsParagraph, "large vertical gap starts a new paragraph");

        string withParagraphs = res.GetText(singleLine: false, separateParagraphs: true);
        string nl = Environment.NewLine;
        string expected = $"Project Title{nl}{nl}Hello world!{nl}Second line here.{nl}Third line here.{nl}{nl}New paragraph starts.";
        check(withParagraphs == expected, "paragraph formatting inserts blank lines cleanly");

        string noParagraphs = res.GetText(singleLine: false, separateParagraphs: false);
        check(!noParagraphs.Contains(nl + nl), "SeparateParagraphs=false removes blank paragraph lines");

        string singleLine = res.GetText(singleLine: true, separateParagraphs: true);
        check(singleLine == "Project Title Hello world! Second line here. Third line here. New paragraph starts.", "SingleLine flattens all lines");

        string selected = res.FormatSelectedRegions(new[] { res.Regions[4], res.Regions[0] }, singleLine: false, separateParagraphs: false);
        check(selected == $"Project Title{nl}Third line here.", "FormatSelectedRegions preserves reading order");
    }

    private static void CheckMultiColumnAndCjk(Action<bool, string> check)
    {
        // Two distinct columns that should NOT merge horizontally
        List<OCRTextRegion> twoCol = new List<OCRTextRegion>
        {
            new OCRTextRegion(new RectangleF(20, 20, 150, 18), "Left one", 0.95f),
            new OCRTextRegion(new RectangleF(20, 44, 150, 18), "Left two", 0.95f),
            new OCRTextRegion(new RectangleF(320, 20, 150, 18), "Right one", 0.95f),
            new OCRTextRegion(new RectangleF(320, 44, 150, 18), "Right two", 0.95f)
        };

        OCRResult colRes = new OCRResult(twoCol, "Test", 5, minScore: 0.5f);
        check(colRes.Lines.Count == 4, "two columns remain 4 lines instead of merging horizontally");
        check(colRes.Lines[0].Text == "Left one" && colRes.Lines[1].Text == "Left two" &&
              colRes.Lines[2].Text == "Right one" && colRes.Lines[3].Text == "Right two",
              "two columns read top-to-bottom per column");
        check(colRes.Lines[2].StartsParagraph, "column transition marks paragraph boundary");

        // Spanning heading above two columns must stay first and not merge the columns
        List<OCRTextRegion> spanningTwoCol = new List<OCRTextRegion>
        {
            new OCRTextRegion(new RectangleF(20, 10, 450, 28), "Spanning Heading", 0.99f),
            new OCRTextRegion(new RectangleF(20, 60, 150, 18), "Left one", 0.95f),
            new OCRTextRegion(new RectangleF(20, 84, 150, 18), "Left two", 0.95f),
            new OCRTextRegion(new RectangleF(320, 60, 150, 18), "Right one", 0.95f),
            new OCRTextRegion(new RectangleF(320, 84, 150, 18), "Right two", 0.95f)
        };
        OCRResult spanRes = new OCRResult(spanningTwoCol, "Test", 5, minScore: 0.5f);
        check(spanRes.Lines.Count == 5 &&
              spanRes.Lines[0].Text == "Spanning Heading" &&
              spanRes.Lines[1].Text == "Left one" &&
              spanRes.Lines[2].Text == "Left two" &&
              spanRes.Lines[3].Text == "Right one" &&
              spanRes.Lines[4].Text == "Right two",
              "spanning heading stays above two columns without merging columns");

        // RTL multi-column reads right column before left column
        List<OCRTextRegion> rtlTwoCol = new List<OCRTextRegion>
        {
            new OCRTextRegion(new RectangleF(20, 20, 150, 18), "L1", 0.95f, isRtl: true),
            new OCRTextRegion(new RectangleF(20, 44, 150, 18), "L2", 0.95f, isRtl: true),
            new OCRTextRegion(new RectangleF(320, 20, 150, 18), "R1", 0.95f, isRtl: true),
            new OCRTextRegion(new RectangleF(320, 44, 150, 18), "R2", 0.95f, isRtl: true)
        };
        OCRResult rtlRes = new OCRResult(rtlTwoCol, "Test", 5, minScore: 0.5f);
        check(rtlRes.Lines.Count == 4 &&
              rtlRes.Lines[0].Text == "R1" && rtlRes.Lines[1].Text == "R2" &&
              rtlRes.Lines[2].Text == "L1" && rtlRes.Lines[3].Text == "L2",
              "RTL multi-column reads right column first");

        // CJK + embedded Latin spacing
        List<OCRTextRegion> cjk = new List<OCRTextRegion>
        {
            new OCRTextRegion(new RectangleF(10, 10, 40, 20), "你好", 0.99f),
            new OCRTextRegion(new RectangleF(52, 10, 40, 20), "世界", 0.99f),
            new OCRTextRegion(new RectangleF(96, 10, 80, 20), "SunShot", 0.99f)
        };
        OCRResult cjkRes = new OCRResult(cjk, "Test", 5, minScore: 0.5f);
        check(cjkRes.Lines.Count == 1 && cjkRes.Lines[0].Text == "你好世界 SunShot",
            "CJK adjacent tokens join without invented space while preserving Latin boundary space");
    }

    private static void CheckYamlDictionaryParser(string root, Action<bool, string> check)
    {
        string ymlPath = Path.Combine(root, "inference.yml");
        File.WriteAllText(ymlPath,
            "Global:\n  model_name: PP-OCRv6_small_rec\nPostProcess:\n  name: CTCLabelDecode\n  character_dict:\n  - a\n  - \"\\u00E9\"\n  - \"\\U00000153\"\n  - \"\\x41\"\n  - ''''\n  - ' '\n  - \u3000\nOtherSection:\n  key: val\n",
            Encoding.UTF8);

        byte[] bytes = PaddleOCREngineService.LoadDictionaryUtf8Bytes(ymlPath);
        string[] lines = Encoding.UTF8.GetString(bytes).TrimEnd('\n').Split('\n');
        check(lines.Length == 7 && lines[0] == "a" && lines[1] == "é" && lines[2] == "œ" && lines[3] == "A" && lines[4] == "'" && lines[5] == " ",
            "YAML character_dict parser decodes \\u, \\U, \\x escapes, quotes, and spaces");
        check(lines[6] == "\u3000", "YAML character_dict parser keeps an unquoted ideographic space");
    }

    private static void CheckCustomModelResolution(string root, Action<bool, string> check)
    {
        string badDir = Path.Combine(root, "missing-models-dir");
        check(PaddleOCREngineService.ResolveCustomModelFolder(badDir, out string err) == null && !string.IsNullOrEmpty(err),
            "missing custom model folder returns validation error");

        // Parent folder named "recognition_ori_cls" must NOT corrupt relative model matching
        string parentTrap = Path.Combine(root, "recognition_ori_cls", "bundle");
        Directory.CreateDirectory(parentTrap);
        File.WriteAllBytes(Path.Combine(parentTrap, "det.onnx"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(parentTrap, "dict.txt"), "a\n");
        check(PaddleOCREngineService.ResolveCustomModelFolder(parentTrap, out string trapErr) == null && trapErr != null,
            "parent folder named recognition_ori_cls does not cause det.onnx to match as recognizer");

        File.WriteAllBytes(Path.Combine(parentTrap, "rec.onnx"), new byte[] { 4, 5, 6 });
        PaddleOCREngineService.CustomModelPaths trapOk = PaddleOCREngineService.ResolveCustomModelFolder(parentTrap, out string trapOkErr);
        check(trapOk != null && trapOkErr == null &&
              Path.GetFileName(trapOk.DetectionModelPath) == "det.onnx" &&
              Path.GetFileName(trapOk.RecognitionModelPath) == "rec.onnx",
              "parent folder containing ori/cls does not exclude valid det.onnx/rec.onnx");

        string goodDir = Path.Combine(root, "custom-models");
        string detDir = Path.Combine(goodDir, "PP-OCRv6_medium_det_onnx");
        string recDir = Path.Combine(goodDir, "PP-OCRv6_medium_rec_onnx");
        Directory.CreateDirectory(detDir);
        Directory.CreateDirectory(recDir);
        File.WriteAllBytes(Path.Combine(detDir, "inference.onnx"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(recDir, "inference.onnx"), new byte[] { 4, 5, 6 });
        File.WriteAllText(Path.Combine(recDir, "inference.yml"), "PostProcess:\n  character_dict:\n  - a\n");

        PaddleOCREngineService.CustomModelPaths resolved = PaddleOCREngineService.ResolveCustomModelFolder(goodDir, out string okErr);
        check(resolved != null && okErr == null && resolved.DetectionModelPath.EndsWith("inference.onnx") &&
              resolved.RecognitionModelPath.EndsWith("inference.onnx") && resolved.DictionaryPath.EndsWith("inference.yml") &&
              resolved.ClassificationModelPath == null,
              "Hugging Face PP-OCRv6 folder layout resolves det, rec, and inference.yml");

        // Windows OCR downscaling boundary checks for oversized captures
        (int w1, int h1) = WindowsOCREngine.ComputeTargetSize(6000, 1200, 2f, maxDimensionOverride: 2600u);
        check(w1 <= 2600 && h1 <= 2600 && w1 < 6000,
            "WindowsOCREngine downscales oversized captures below MaxImageDimension");

        (int w2, int h2) = WindowsOCREngine.ComputeTargetSize(2601, 1000, 2f, maxDimensionOverride: 2600u);
        check(w2 == 2600 && h2 <= 1000 && w2 != 2601,
            "WindowsOCREngine resizes 2601x1000 boundary down to 2600");

        (int w3, int h3) = WindowsOCREngine.ComputeTargetSize(500, 60000, 2f, maxDimensionOverride: 2600u);
        check(w3 >= 1 && w3 <= 2600 && h3 <= 2600,
            "WindowsOCREngine scales extreme 500x60000 scrolling capture within 2600 limit");

        // Preview fit zoom below 0.1 for huge images
        using OCRPreviewControl preview = new OCRPreviewControl { Size = new Size(400, 300) };
        using Bitmap huge = new Bitmap(6000, 6000);
        preview.SetImage(huge);
        check(preview.ComputeFitZoom() < 0.1f, "OCRPreviewControl fits huge images below 10% without cropping");
    }

    private static void CheckLocalizedForms(Action<bool, string> check)
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        IWindowsOCRBackend originalBackend = OCRHelper.WindowsBackend;
        try
        {
            // Verify forms construct cleanly even when Windows OCR reports zero language packs.
            OCRHelper.WindowsBackend = new StubWindowsBackend();
            using Bitmap sample = new Bitmap(160, 60);

            foreach (string lang in new[] { "en-US", "fr-CA" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(lang);
                using OCRForm ocrForm = new OCRForm(sample, new OCROptions());
                ocrForm.CreateControl();
                ocrForm.PerformLayout();
                check(ocrForm.Text.StartsWith("SunShot", StringComparison.Ordinal) && !ocrForm.Text.Contains("ShareX"),
                    $"OCRForm title uses SunShot ({lang})");

                // Replacing source image clears Result and marks SourceReplaced
                ocrForm.ReplaceSourceImage(new Bitmap(120, 40));
                check(ocrForm.SourceReplaced && string.IsNullOrEmpty(ocrForm.Result),
                    $"OCRForm ReplaceSourceImage marks SourceReplaced and clears stale Result ({lang})");

                TaskSettings ts = new TaskSettings();
                ts.CaptureSettings.OCROptions.SeparateParagraphs = true;
                ts.CaptureSettings.OCROptions.SingleLine = false;
                using TaskSettingsForm settingsForm = new TaskSettingsForm(ts, isDefault: true);
                settingsForm.CreateControl();
                settingsForm.PerformLayout();
                check(settingsForm.Controls.Count > 0, $"TaskSettingsForm OCR tab builds cleanly with zero Windows OCR packs ({lang})");

                // Toggling Single line on and back off must preserve SeparateParagraphs = true
                var singleField = typeof(TaskSettingsForm).GetField("cbCaptureOCRSingleLine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                CheckBox singleBox = (CheckBox)singleField.GetValue(settingsForm);
                singleBox.Checked = true;
                singleBox.Checked = false;
                check(ts.CaptureSettings.OCROptions.SeparateParagraphs,
                    $"TaskSettingsForm preserves SeparateParagraphs after toggling Single line ({lang})");
            }
        }
        finally
        {
            OCRHelper.WindowsBackend = originalBackend;
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    private static void CheckLanguageFallback(Action<bool, string> check)
    {
        IWindowsOCRBackend originalBackend = OCRHelper.WindowsBackend;
        try
        {
            OCRHelper.WindowsBackend = new StubWindowsBackend(new OCRLanguage("Français (Canada)", "fr-CA"), new OCRLanguage("日本語", "ja"));
            using Bitmap sample = new Bitmap(160, 60);

            foreach ((string saved, string expected) in new[] { ("en", "fr-CA"), ("fr", "fr") })
            {
                OCROptions options = new OCROptions { Language = saved };
                using OCRForm form = new OCRForm(sample, options);
                check(options.Language == expected, $"OCRForm language option matches the selected Windows language ({saved})");
            }
        }
        finally
        {
            OCRHelper.WindowsBackend = originalBackend;
        }
    }

    private static void CheckPreviewInput(Action<bool, string> check)
    {
        const int WM_KILLFOCUS = 0x0008, WM_KEYDOWN = 0x0100, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203;

        using Bitmap image = new Bitmap(400, 300);
        using OCRPreviewControl preview = new OCRPreviewControl { Size = new Size(400, 300) };
        preview.SetImage(image);
        preview.SetRegions(new[] { new OCRTextRegion(new RectangleF(100, 100, 200, 100), "Region", 0.99f) });
        int clicks = 0;
        preview.RegionClicked += (s, e) => clicks++;

        IntPtr center = (IntPtr)((150 << 16) | 200);
        SendMessage(preview.Handle, WM_LBUTTONDOWN, (IntPtr)1, center);
        SendMessage(preview.Handle, WM_LBUTTONUP, IntPtr.Zero, center);
        SendMessage(preview.Handle, WM_LBUTTONDBLCLK, (IntPtr)1, center);
        SendMessage(preview.Handle, WM_LBUTTONUP, IntPtr.Zero, center);
        check(clicks == 1, "OCRPreviewControl double-click copies a region only once");

        SendMessage(preview.Handle, WM_KEYDOWN, (IntPtr)Keys.Space, IntPtr.Zero);
        SendMessage(preview.Handle, WM_KILLFOCUS, IntPtr.Zero, IntPtr.Zero);
        SendMessage(preview.Handle, WM_LBUTTONDOWN, (IntPtr)1, center);
        SendMessage(preview.Handle, WM_LBUTTONUP, IntPtr.Zero, center);
        check(clicks == 2, "OCRPreviewControl leaves Space pan mode when focus is lost");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private sealed class StubWindowsBackend(params OCRLanguage[] languages) : IWindowsOCRBackend
    {
        public bool IsSupported => false;
        public OCRLanguage[] GetAvailableLanguages() => languages;
        public System.Threading.Tasks.Task<OCRResult> RecognizeAsync(Bitmap bmp, string languageTag, float scaleFactor, System.Threading.CancellationToken cancellationToken)
            => throw new InvalidOperationException("No Windows OCR backend");
    }
}
