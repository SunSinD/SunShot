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
using Sdcb.SimdPaddleOCR.Models.ChineseV6Small;
using ShareX.HelpersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX
{
    internal sealed class PaddleOCREngineService : IDisposable
    {
        public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(120);

        private sealed class EngineKey : IEquatable<EngineKey>
        {
            public bool UseGpu { get; }
            public string CustomModelFolder { get; }

            public EngineKey(bool useGpu, string customModelFolder)
            {
                UseGpu = useGpu;
                CustomModelFolder = NormalizeFolderKey(customModelFolder);
            }

            private static string NormalizeFolderKey(string folder)
            {
                if (string.IsNullOrWhiteSpace(folder)) return "";
                string trimmed = folder.Trim();
                try
                {
                    return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                catch
                {
                    return trimmed;
                }
            }

            public bool Equals(EngineKey other)
            {
                if (other is null) return false;
                return UseGpu == other.UseGpu &&
                    string.Equals(CustomModelFolder, other.CustomModelFolder, StringComparison.OrdinalIgnoreCase);
            }

            public override bool Equals(object obj) => Equals(obj as EngineKey);
            public override int GetHashCode() => HashCode.Combine(UseGpu, StringComparer.OrdinalIgnoreCase.GetHashCode(CustomModelFolder));
        }

        private sealed class LoadedEngine : IDisposable
        {
            public PaddleOcrAll Engine { get; }
            public EngineKey RequestedKey { get; }
            public bool UsingAutoGpuBackend { get; }
            public string DisplayName { get; }
            public string Notice { get; }

            public LoadedEngine(PaddleOcrAll engine, EngineKey requestedKey, bool usingAutoGpuBackend, string displayName, string notice)
            {
                Engine = engine;
                RequestedKey = requestedKey;
                UsingAutoGpuBackend = usingAutoGpuBackend;
                DisplayName = displayName;
                Notice = notice ?? "";
            }

            public void Dispose()
            {
                Engine.Dispose();
            }
        }

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly TimeSpan _idleTimeout;
        private readonly Timer _idleTimer;
        private LoadedEngine _current;
        private long _lastActivityTick;
        private volatile bool _shuttingDown;

        public PaddleOCREngineService(TimeSpan? idleTimeout = null)
        {
            _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
            _idleTimer = new Timer(OnIdleTimerElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public bool IsLoaded => Volatile.Read(ref _current) != null;

        public string ActiveEngineLabel => Volatile.Read(ref _current)?.DisplayName ?? "";

        public Task<OCRResult> RecognizeAsync(Bitmap bitmap, OCROptions options, CancellationToken cancellationToken = default)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            OCROptions snapshot = options?.CloneSnapshot() ?? new OCROptions();

            return Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_shuttingDown)
                {
                    throw new ObjectDisposedException(nameof(PaddleOCREngineService), "SunShot OCR service is shutting down.");
                }

                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_shuttingDown)
                    {
                        DisposeCurrentLocked();
                        throw new ObjectDisposedException(nameof(PaddleOCREngineService), "SunShot OCR service is shutting down.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    StopIdleTimer();

                    Stopwatch sw = Stopwatch.StartNew();
                    EngineKey key = new EngineKey(snapshot.UseGpu, snapshot.CustomModelFolder);
                    LoadedEngine loaded = EnsureEngineLocked(key);

                    cancellationToken.ThrowIfCancellationRequested();

                    PaddleOcrResult rawResult = RunInferenceWithGpuFallback(loaded, bitmap, out string runtimeDisplayName, out string runtimeNotice);
                    sw.Stop();

                    List<OCRTextRegion> regions = ConvertRegions(rawResult);
                    string notice = CombineNotices(loaded.Notice, runtimeNotice);

                    return new OCRResult(
                        regions,
                        runtimeDisplayName,
                        sw.ElapsedMilliseconds,
                        notice,
                        OCRResult.DefaultMinScore);
                }
                finally
                {
                    if (_shuttingDown)
                    {
                        DisposeCurrentLocked();
                    }
                    else
                    {
                        TouchIdleTimer();
                    }

                    _gate.Release();
                }
            }, cancellationToken);
        }

        public Task WarmupAsync(OCROptions options, CancellationToken cancellationToken = default)
        {
            OCROptions snapshot = options?.CloneSnapshot() ?? new OCROptions();

            return Task.Run(async () =>
            {
                if (_shuttingDown || cancellationToken.IsCancellationRequested) return;
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_shuttingDown || cancellationToken.IsCancellationRequested)
                    {
                        if (_shuttingDown) DisposeCurrentLocked();
                        return;
                    }

                    StopIdleTimer();
                    EngineKey key = new EngineKey(snapshot.UseGpu, snapshot.CustomModelFolder);
                    EnsureEngineLocked(key);
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "OCR warmup failed.");
                }
                finally
                {
                    if (_shuttingDown)
                    {
                        DisposeCurrentLocked();
                    }
                    else
                    {
                        TouchIdleTimer();
                    }

                    _gate.Release();
                }
            }, cancellationToken);
        }

        public void UnloadNow()
        {
            if (_shuttingDown) return;
            _gate.Wait();
            try
            {
                StopIdleTimer();
                DisposeCurrentLocked();
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Shutdown()
        {
            _shuttingDown = true;
            try
            {
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }

            // Wait briefly for active inference to finish. If it is still running after the timeout,
            // its finally block observes _shuttingDown and disposes the engine safely before releasing _gate.
            if (_gate.Wait(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    DisposeCurrentLocked();
                }
                finally
                {
                    _gate.Release();
                }
            }
        }

        public void Dispose()
        {
            _shuttingDown = true;
            try
            {
                _idleTimer.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            if (_gate.Wait(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    DisposeCurrentLocked();
                }
                finally
                {
                    _gate.Release();
                }

                // Safe to dispose _gate only after we drained the active holder.
                _gate.Dispose();
            }
            // If timed out while inference is still active, leave _gate alive so the worker's
            // finally block can dispose the engine and release _gate without throwing.
        }

        public static CustomModelPaths ResolveCustomModelFolder(string folder, out string error)
        {
            bool french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
            string L(string en, string fr) => french ? fr : en;

            error = null;
            if (string.IsNullOrWhiteSpace(folder))
            {
                error = L("Custom model folder is empty.", "Le dossier de modèle personnalisé est vide.");
                return null;
            }

            string fullFolder;
            try
            {
                fullFolder = Path.GetFullPath(folder.Trim());
            }
            catch (Exception ex)
            {
                error = L($"Invalid folder path: {ex.Message}", $"Chemin de dossier invalide : {ex.Message}");
                return null;
            }

            if (!Directory.Exists(fullFolder))
            {
                error = L($"Folder not found: {fullFolder}", $"Dossier introuvable : {fullFolder}");
                return null;
            }

            string[] onnxFiles;
            string[] txtFiles;
            string[] ymlFiles;

            try
            {
                EnumerationOptions enumOpts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 4
                };

                onnxFiles = Directory.EnumerateFiles(fullFolder, "*.onnx", enumOpts)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                txtFiles = Directory.EnumerateFiles(fullFolder, "*.txt", enumOpts)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                ymlFiles = Directory.EnumerateFiles(fullFolder, "inference.yml", enumOpts)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                error = L($"Cannot read model folder: {ex.Message}", $"Impossible de lire le dossier de modèle : {ex.Message}");
                return null;
            }

            string detPath = FindModelFile(fullFolder, onnxFiles, isDetector: true);
            string recPath = FindModelFile(fullFolder, onnxFiles, isDetector: false);
            string clsPath = FindClassifierFile(fullFolder, onnxFiles);
            string dictPath = FindDictionaryFile(fullFolder, recPath, txtFiles, ymlFiles);

            if (string.IsNullOrEmpty(detPath))
            {
                error = L("Missing detection .onnx model (*det*.onnx or *det*/inference.onnx).",
                          "Modèle de détection .onnx manquant (*det*.onnx ou *det*/inference.onnx).");
                return null;
            }

            if (string.IsNullOrEmpty(recPath))
            {
                error = L("Missing recognition .onnx model (*rec*.onnx or *rec*/inference.onnx).",
                          "Modèle de reconnaissance .onnx manquant (*rec*.onnx ou *rec*/inference.onnx).");
                return null;
            }

            if (string.IsNullOrEmpty(dictPath))
            {
                error = L("Missing dictionary file (dict.txt, ppocr_keys*.txt, or inference.yml).",
                          "Fichier de dictionnaire manquant (dict.txt, ppocr_keys*.txt ou inference.yml).");
                return null;
            }

            return new CustomModelPaths(detPath, clsPath, recPath, dictPath);
        }

        public sealed class CustomModelPaths
        {
            public string DetectionModelPath { get; }
            public string ClassificationModelPath { get; }
            public string RecognitionModelPath { get; }
            public string DictionaryPath { get; }

            public CustomModelPaths(string det, string cls, string rec, string dict)
            {
                DetectionModelPath = det;
                ClassificationModelPath = cls;
                RecognitionModelPath = rec;
                DictionaryPath = dict;
            }
        }

        private LoadedEngine EnsureEngineLocked(EngineKey key)
        {
            if (_current != null && _current.RequestedKey.Equals(key))
            {
                return _current;
            }

            LoadedEngine next = CreateEngine(key, allowGpu: key.UseGpu);
            DisposeCurrentLocked();
            _current = next;
            return _current;
        }

        private LoadedEngine CreateEngine(EngineKey requestedKey, bool allowGpu)
        {
            bool french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
            string L(string en, string fr) => french ? fr : en;

            string notice = "";
            bool hasCustom = !string.IsNullOrWhiteSpace(requestedKey.CustomModelFolder);

            if (hasCustom)
            {
                CustomModelPaths customPaths = ResolveCustomModelFolder(requestedKey.CustomModelFolder, out string resolveError);
                if (customPaths != null)
                {
                    try
                    {
                        PaddleOcrAll customEngine = LoadCustomModel(customPaths, allowGpu, out bool usingAutoGpu, out string gpuNotice);
                        string label = usingAutoGpu ? "PaddleOCR (Custom, Auto GPU)" : "PaddleOCR (Custom, CPU)";
                        return new LoadedEngine(customEngine, requestedKey, usingAutoGpu, label, gpuNotice);
                    }
                    catch (Exception ex)
                    {
                        DebugHelper.WriteException(ex, "Failed to load custom OCR model folder; falling back to built-in model.");
                        notice = L(
                            $"Custom model failed to load ({ex.Message}). Using built-in model.",
                            $"Échec du chargement du modèle personnalisé ({ex.Message}). Modèle intégré utilisé.");
                    }
                }
                else
                {
                    notice = L(
                        $"{resolveError} Using built-in model.",
                        $"{resolveError} Modèle intégré utilisé.");
                }
            }

            PaddleOcrAll builtIn = LoadBuiltInSmallModel(allowGpu, out bool builtInAutoGpu, out string builtInGpuNotice);
            string builtInLabel = builtInAutoGpu ? "PaddleOCR (Auto GPU)" : "PaddleOCR (CPU)";
            return new LoadedEngine(builtIn, requestedKey, builtInAutoGpu, builtInLabel, CombineNotices(notice, builtInGpuNotice));
        }

        private static PaddleOcrAll LoadBuiltInSmallModel(bool requestGpu, out bool usingAutoGpu, out string notice)
        {
            bool french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
            notice = "";
            if (requestGpu)
            {
                try
                {
                    PaddleOcrAll gpuEngine = PaddleOcrAll.Load(ChineseV6SmallModels.Default, CreateOptions(useGpu: true, useClassifier: true));
                    usingAutoGpu = true;
                    return gpuEngine;
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "GPU OCR initialization failed; falling back to CPU.");
                    notice = french
                        ? "Accélération GPU indisponible, utilisation du CPU."
                        : "GPU acceleration unavailable; using CPU.";
                }
            }

            usingAutoGpu = false;
            return PaddleOcrAll.Load(ChineseV6SmallModels.Default, CreateOptions(useGpu: false, useClassifier: true));
        }

        private static PaddleOcrAll LoadCustomModel(CustomModelPaths paths, bool requestGpu, out bool usingAutoGpu, out string notice)
        {
            bool french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
            notice = "";
            bool hasCls = !string.IsNullOrEmpty(paths.ClassificationModelPath);
            byte[] dictBytes = LoadDictionaryUtf8Bytes(paths.DictionaryPath);

            PaddleOcrAll LoadWithBackend(bool gpu)
            {
                PaddleOcrOptions opts = CreateOptions(gpu, hasCls);
                using FileStream detStream = File.OpenRead(paths.DetectionModelPath);
                using FileStream clsStream = hasCls ? File.OpenRead(paths.ClassificationModelPath) : null;
                using FileStream recStream = File.OpenRead(paths.RecognitionModelPath);
                using MemoryStream dictStream = new MemoryStream(dictBytes, writable: false);

                PaddleOcrAll engine = PaddleOcrAll.Load(detStream, clsStream, recStream, dictStream, opts);
                try
                {
                    RunSmokeTest(engine);
                    return engine;
                }
                catch
                {
                    engine.Dispose();
                    throw;
                }
            }

            if (requestGpu)
            {
                try
                {
                    PaddleOcrAll gpuEngine = LoadWithBackend(gpu: true);
                    usingAutoGpu = true;
                    return gpuEngine;
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "GPU custom OCR initialization failed; falling back to CPU.");
                    notice = french
                        ? "Accélération GPU indisponible pour ce modèle, utilisation du CPU."
                        : "GPU acceleration unavailable for custom model; using CPU.";
                }
            }

            usingAutoGpu = false;
            return LoadWithBackend(gpu: false);
        }

        private static void RunSmokeTest(PaddleOcrAll engine)
        {
            const int w = 64;
            const int h = 32;
            byte[] blank = new byte[w * h * 4];
            Array.Fill<byte>(blank, 255);
            engine.Run(blank, w, h, w * 4, ImagePixelFormat.Bgra32);
        }

        private static PaddleOcrOptions CreateOptions(bool useGpu, bool useClassifier)
        {
            OcrBackend backend = useGpu ? OcrBackend.Auto : OcrBackend.Cpu;
            int cores = Math.Max(1, Environment.ProcessorCount);

            return new PaddleOcrOptions
            {
                Detector = new PaddleOcrDetectorOptions
                {
                    Backend = backend,
                    MinSideLength = 64,
                    LimitSideLength = 1920,
                    BitmapThreshold = 0.2f,
                    BoxThreshold = 0.45f,
                    UnclipRatio = 1.6f,
                    MaxCandidates = 3000,
                    MaxPooledSessions = 1
                },
                Classifier = new PaddleOcrClassifierOptions
                {
                    Backend = backend,
                    MaxPooledSessions = 2
                },
                Recognizer = new PaddleOcrRecognizerOptions
                {
                    Backend = backend,
                    AdaptiveWidth = true,
                    MaxPooledSessions = 2
                },
                UseDirectionClassification = useClassifier,
                LineWorkerCount = Math.Min(2, cores),
                DetIntraOpThreads = Math.Min(4, cores),
                PreprocessWorkerCount = Math.Min(2, cores),
                SpaceGapRatio = 0.3f
            };
        }

        private PaddleOcrResult RunInferenceWithGpuFallback(LoadedEngine loaded, Bitmap bitmap, out string displayName, out string notice)
        {
            displayName = loaded.DisplayName;
            notice = "";

            try
            {
                return RunInference(loaded.Engine, bitmap);
            }
            catch (Exception ex) when (loaded.UsingAutoGpuBackend)
            {
                bool french = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
                DebugHelper.WriteException(ex, "GPU OCR inference failed; retrying on CPU.");

                // Cache CPU fallback under the SAME requestedKey so subsequent requests do not
                // keep reloading and hitting the failing GPU backend.
                LoadedEngine cpuFallback = CreateEngine(loaded.RequestedKey, allowGpu: false);
                string fallbackLabel = cpuFallback.DisplayName.Replace("(CPU)", "(CPU fallback)");
                string fallbackNotice = CombineNotices(
                    cpuFallback.Notice,
                    french ? "Échec GPU, bascule sur le CPU." : "GPU inference failed; switched to CPU.");

                LoadedEngine cached = new LoadedEngine(
                    cpuFallback.Engine,
                    loaded.RequestedKey,
                    usingAutoGpuBackend: false,
                    fallbackLabel,
                    fallbackNotice);

                DisposeCurrentLocked();
                _current = cached;
                displayName = cached.DisplayName;
                notice = cached.Notice;
                return RunInference(cached.Engine, bitmap);
            }
        }

        private static PaddleOcrResult RunInference(PaddleOcrAll engine, Bitmap bitmap)
        {
            return OCRBitmapAdapter.WithPixelBuffer(bitmap, (pixels, width, height, stride, format) =>
                engine.Run(pixels, width, height, stride, format));
        }

        private static List<OCRTextRegion> ConvertRegions(PaddleOcrResult raw)
        {
            List<OCRTextRegion> regions = new List<OCRTextRegion>();
            if (raw?.Lines == null) return regions;

            foreach (PaddleOcrLine line in raw.Lines)
            {
                if (line == null || string.IsNullOrWhiteSpace(line.Text)) continue;

                PaddleOcrDetectionBox b = line.Box;
                PointF[] pts = new[]
                {
                    new PointF(b.X1, b.Y1),
                    new PointF(b.X2, b.Y2),
                    new PointF(b.X3, b.Y3),
                    new PointF(b.X4, b.Y4)
                };

                regions.Add(new OCRTextRegion(pts, line.Text, line.RecognitionScore));
            }

            return regions;
        }

        private static string FindModelFile(string rootFolder, string[] onnxFiles, bool isDetector)
        {
            string token = isDetector ? "det" : "rec";
            string otherToken = isDetector ? "rec" : "det";

            string[] preferences = isDetector
                ? new[] { "medium_det", "small_det", "tiny_det", "_det", "det" }
                : new[] { "medium_rec", "small_rec", "tiny_rec", "_rec", "rec" };

            // First check exact filename stem matches (e.g., det.onnx, rec.onnx) relative to root.
            foreach (string path in onnxFiles)
            {
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (fileName.Equals(token, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }

            // Next match relative paths (never ancestor folder names outside rootFolder),
            // rejecting files whose own filename clearly identifies the other role or classifier.
            foreach (string pref in preferences)
            {
                foreach (string path in onnxFiles)
                {
                    string rel = Path.GetRelativePath(rootFolder, path);
                    string fileStem = Path.GetFileNameWithoutExtension(path);

                    if (fileStem.Equals(otherToken, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ContainsClassifierToken(rel)) continue;

                    if (rel.IndexOf(pref, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return path;
                    }
                }
            }

            return null;
        }

        private static string FindClassifierFile(string rootFolder, string[] onnxFiles)
        {
            foreach (string path in onnxFiles)
            {
                string rel = Path.GetRelativePath(rootFolder, path);
                if (ContainsClassifierToken(rel) && rel.IndexOf("doc_ori", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return path;
                }
            }

            return null;
        }

        private static bool ContainsClassifierToken(string relativePath)
        {
            return relativePath.IndexOf("textline_ori", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   relativePath.IndexOf("_cls", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   Path.GetFileNameWithoutExtension(relativePath).Equals("cls", StringComparison.OrdinalIgnoreCase);
        }

        private static string FindDictionaryFile(string rootFolder, string recModelPath, string[] txtFiles, string[] ymlFiles)
        {
            if (!string.IsNullOrEmpty(recModelPath))
            {
                string recDir = Path.GetDirectoryName(recModelPath);
                if (!string.IsNullOrEmpty(recDir))
                {
                    string[] localCandidates =
                    {
                        Path.Combine(recDir, "dict.txt"),
                        Path.Combine(recDir, "ppocr_keys_v1.txt"),
                        Path.Combine(recDir, "inference.yml")
                    };

                    foreach (string candidate in localCandidates)
                    {
                        if (File.Exists(candidate)) return candidate;
                    }

                    string anyLocalTxt = txtFiles.FirstOrDefault(p =>
                        string.Equals(Path.GetDirectoryName(p), recDir, StringComparison.OrdinalIgnoreCase));
                    if (anyLocalTxt != null) return anyLocalTxt;
                }
            }

            string preferredTxt = txtFiles.FirstOrDefault(p =>
            {
                string rel = Path.GetRelativePath(rootFolder, p);
                return rel.IndexOf("dict", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       rel.IndexOf("keys", StringComparison.OrdinalIgnoreCase) >= 0;
            });
            if (preferredTxt != null) return preferredTxt;

            if (txtFiles.Length > 0) return txtFiles[0];

            return ymlFiles.FirstOrDefault(p =>
                Path.GetRelativePath(rootFolder, p).IndexOf("rec", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? ymlFiles.FirstOrDefault();
        }

        internal static byte[] LoadDictionaryUtf8Bytes(string path)
        {
            if (!path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length == 0)
                {
                    throw new InvalidDataException("Dictionary file is empty.");
                }
                return raw;
            }

            List<string> chars = new List<string>();
            bool inCharacterDict = false;
            int listIndent = -1;

            foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                if (!inCharacterDict)
                {
                    if (rawLine.TrimStart().StartsWith("character_dict:", StringComparison.Ordinal))
                    {
                        inCharacterDict = true;
                        listIndent = rawLine.Length - rawLine.TrimStart().Length;
                    }
                    continue;
                }

                string trimmed = rawLine.TrimStart();
                if (trimmed.Length == 0) continue;

                int indent = rawLine.Length - trimmed.Length;
                if (indent <= listIndent && !trimmed.StartsWith("-", StringComparison.Ordinal))
                {
                    break;
                }

                if (!trimmed.StartsWith("-", StringComparison.Ordinal))
                {
                    continue;
                }

                string value = trimmed.Length > 1 ? trimmed.Substring(1).TrimStart() : "";
                chars.Add(UnquoteYamlScalar(value));
            }

            if (chars.Count == 0)
            {
                throw new InvalidDataException("inference.yml does not contain a character_dict section.");
            }

            return Encoding.UTF8.GetBytes(string.Join("\n", chars) + "\n");
        }

        private static string UnquoteYamlScalar(string value)
        {
            if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
            {
                return value.Substring(1, value.Length - 2).Replace("''", "'");
            }

            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                string inner = value.Substring(1, value.Length - 2);
                StringBuilder sb = new StringBuilder(inner.Length);
                for (int i = 0; i < inner.Length; i++)
                {
                    if (inner[i] == '\\' && i + 1 < inner.Length)
                    {
                        char next = inner[++i];
                        switch (next)
                        {
                            case '0': sb.Append('\0'); break;
                            case 'a': sb.Append('\a'); break;
                            case 'b': sb.Append('\b'); break;
                            case 't': sb.Append('\t'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'v': sb.Append('\v'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'r': sb.Append('\r'); break;
                            case 'e': sb.Append('\u001B'); break;
                            case ' ': sb.Append(' '); break;
                            case '"': sb.Append('"'); break;
                            case '/': sb.Append('/'); break;
                            case '\\': sb.Append('\\'); break;
                            case 'x':
                                if (TryReadHexCodePoint(inner, ref i, 2, out int xcp))
                                    sb.Append((char)xcp);
                                else
                                    sb.Append("\\x");
                                break;
                            case 'u':
                                if (TryReadHexCodePoint(inner, ref i, 4, out int ucp))
                                    sb.Append((char)ucp);
                                else
                                    sb.Append("\\u");
                                break;
                            case 'U':
                                if (TryReadHexCodePoint(inner, ref i, 8, out int Ucp))
                                    sb.Append(char.ConvertFromUtf32(Ucp));
                                else
                                    sb.Append("\\U");
                                break;
                            default:
                                sb.Append(next);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(inner[i]);
                    }
                }
                return sb.ToString();
            }

            return value;
        }

        private static bool TryReadHexCodePoint(string text, ref int index, int digits, out int codePoint)
        {
            codePoint = 0;
            if (index + digits >= text.Length) return false;

            string hex = text.Substring(index + 1, digits);
            if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value))
            {
                return false;
            }

            if (digits == 8 && (value < 0 || value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF)))
            {
                return false;
            }

            index += digits;
            codePoint = value;
            return true;
        }

        private void StopIdleTimer()
        {
            if (_shuttingDown) return;
            try
            {
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void TouchIdleTimer()
        {
            if (_shuttingDown || _idleTimeout <= TimeSpan.Zero) return;
            Interlocked.Exchange(ref _lastActivityTick, Environment.TickCount64);
            try
            {
                _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void OnIdleTimerElapsed(object state)
        {
            if (_shuttingDown) return;
            try
            {
                if (!_gate.Wait(0)) return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (_shuttingDown)
                {
                    DisposeCurrentLocked();
                    return;
                }

                long elapsedMs = Environment.TickCount64 - Interlocked.Read(ref _lastActivityTick);
                if (elapsedMs >= (long)_idleTimeout.TotalMilliseconds)
                {
                    DisposeCurrentLocked();
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private void DisposeCurrentLocked()
        {
            LoadedEngine old = Interlocked.Exchange(ref _current, null);
            old?.Dispose();
        }

        private static string CombineNotices(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first)) return second ?? "";
            if (string.IsNullOrWhiteSpace(second)) return first;
            return $"{first} {second}";
        }
    }
}
