using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Client.Models;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;
using Windows.Graphics.Imaging;

namespace Client.Services
{
    public sealed class RapidOcrEngine : IDisposable
    {
        private static readonly int OptimalIntraOpThreads = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        private static readonly int OptimalRecParallelism = Math.Clamp(Environment.ProcessorCount / 6, 2, 3);

        private readonly object _initLock = new();
        private readonly object _inferLock = new();
        private RapidOcr? _ocr;
        private SessionOptions? _sessionOptions;
        private volatile bool _disposed;
        private readonly string _detPath;
        private readonly string _clsPath;
        private readonly string _recPath;
        private readonly string _keysPath;

        public RapidOcrEngine()
        {
            string baseDir = AppContext.BaseDirectory;
            _detPath = Path.Combine(baseDir, "models", "v5", "ch_PP-OCRv5_mobile_det.onnx");
            _clsPath = Path.Combine(baseDir, "models", "v5", "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx");
            _recPath = Path.Combine(baseDir, "Assets", "OcrModels", "ch_PP-OCRv5_rec_mobile.onnx");
            _keysPath = Path.Combine(baseDir, "Assets", "OcrModels", "ppocrv5_dict.txt");
        }

        public string Id => "rapidocr-ppocrv5-ch";

        public string DisplayName => "本地图文识别服务";

        public string Description => "支持截图与本地图片文字提取。";

        public bool IsAvailable =>
            File.Exists(_detPath) &&
            File.Exists(_clsPath) &&
            File.Exists(_recPath) &&
            File.Exists(_keysPath);

        public string AvailabilityNote
        {
            get
            {
                if (IsAvailable)
                {
                    return "识别服务已就绪";
                }

                var missing = new List<string>();
                if (!File.Exists(_detPath)) missing.Add(Path.GetFileName(_detPath));
                if (!File.Exists(_clsPath)) missing.Add(Path.GetFileName(_clsPath));
                if (!File.Exists(_recPath)) missing.Add(Path.GetFileName(_recPath));
                if (!File.Exists(_keysPath)) missing.Add(Path.GetFileName(_keysPath));
                return $"识别组件缺失：{string.Join("、", missing)}";
            }
        }

        private RapidOcr EnsureInitialized()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_ocr is not null)
            {
                return _ocr;
            }

            lock (_initLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_ocr is not null)
                {
                    return _ocr;
                }

                if (!IsAvailable)
                {
                    throw new FileNotFoundException(AvailabilityNote);
                }

                AppServices.Logs.Info("OCR", $"正在初始化本地识别组件（ONNX IntraOp={OptimalIntraOpThreads}, Rec并发={OptimalRecParallelism}）...");
                SessionOptions? sessionOpts = null;
                RapidOcr? engine = null;
                try
                {
                    sessionOpts = new SessionOptions
                    {
                        IntraOpNumThreads = OptimalIntraOpThreads,
                        InterOpNumThreads = 1,
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        EnableMemoryPattern = true,
                        EnableCpuMemArena = true
                    };
                    engine = new RapidOcr();
                    engine.InitModels(_detPath, _clsPath, _recPath, _keysPath, sessionOpts);
                    _sessionOptions = sessionOpts;
                    _ocr = engine;
                    sessionOpts = null;
                    engine = null;
                    AppServices.Logs.Success("OCR", "本地识别组件初始化完成。");
                    return _ocr;
                }
                finally
                {
                    try { engine?.Dispose(); } catch { }
                    try { sessionOpts?.Dispose(); } catch { }
                }
            }
        }

        /// <summary>
        /// Pre-loads the 3 PP-OCRv5 ONNX models and runs one tiny blank inference on a background thread
        /// right after app startup so the very first real WeChat/WeCom OCR scan runs at full warm speed (~50ms)
        /// instead of stalling 1~2s on cold model/operator initialization.
        /// </summary>
        public Task WarmUpAsync(CancellationToken ct = default)
        {
            if (_disposed || !IsAvailable) return Task.CompletedTask;
            return Task.Run(() =>
            {
                try
                {
                    if (_disposed || ct.IsCancellationRequested) return;
                    var sw = Stopwatch.StartNew();
                    var ocr = EnsureInitialized();
                    using var dummy = new SKBitmap(new SKImageInfo(96, 36, SKColorType.Bgra8888, SKAlphaType.Premul));
                    dummy.Erase(SKColors.White);
                    var opts = RapidOcrOptions.Default with
                    {
                        DoAngle = false,
                        Padding = 16,
                        ImgResize = 128,
                        BoxScoreThresh = 0.5f,
                        BoxThresh = 0.3f,
                        UnClipRatio = 1.45f,
                        TextScore = 0.4f
                    };
                    lock (_inferLock)
                    {
                        if (!_disposed && !ct.IsCancellationRequested)
                        {
                            _ = ocr.Detect(dummy, opts);
                        }
                    }
                    sw.Stop();
                    AppServices.Logs.Info("OCR", $"本地识别引擎已完成后台预热（{sw.ElapsedMilliseconds} ms）。");
                }
                catch { }
            }, ct);
        }

        public Task<OcrRecognitionResult> RecognizeAsync(
            SoftwareBitmap bitmap,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                using var skBitmap = ConvertToSkBitmap(bitmap);
                return RecognizeSkBitmap(skBitmap, tightSingleLineMode: false, cancellationToken);
            }, cancellationToken);
        }

        /// <summary>
        /// High-precision zoomed OCR specifically tuned for short 1-row desktop title strips (e.g. 2-char CJK
        /// WeChat header names like「文羽」): scales the strip cleanly to ~110px height with tight DBNet unclipping
        /// so 2-character boxes never inflate into 1:1 squares.
        /// </summary>
        public Task<OcrRecognitionResult> RecognizeTightTitleAsync(
            SoftwareBitmap bitmap,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                using var skBitmap = ConvertToSkBitmap(bitmap);
                return RecognizeSkBitmap(skBitmap, tightSingleLineMode: true, cancellationToken);
            }, cancellationToken);
        }

        private OcrRecognitionResult RecognizeSkBitmap(SKBitmap skBitmap, bool tightSingleLineMode, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sw = Stopwatch.StartNew();
            var ocr = EnsureInitialized();
            ct.ThrowIfCancellationRequested();

            int origW = skBitmap.Width;
            int origH = skBitmap.Height;

            // Smart upscaling for small/thin desktop UI crops (e.g. WeChat top bar, divider-bounded dropdowns, buttons)
            // so 12-14px CJK UI fonts gain crisp stroke separation before PP-OCRv5 detection;
            // all detected boxes are scaled cleanly back to exact original bitmap coordinates.
            double upscale = 1.0;
            int minSide = Math.Min(origW, origH);
            int maxSide = Math.Max(origW, origH);
            if (tightSingleLineMode && origH > 0)
            {
                upscale = Math.Clamp(110.0 / origH, 1.5, 3.0);
                if (maxSide * upscale > 2000)
                {
                    upscale = Math.Max(1.0, 2000.0 / Math.Max(1, maxSide));
                }
            }
            else if (minSide > 0 && maxSide <= 1350)
            {
                if (origH < 170 && maxSide * 2 <= 2200)
                {
                    upscale = 2.0;
                }
                else if (minSide < 460 && maxSide * 1.5 <= 2100)
                {
                    upscale = 1.5;
                }
            }

            SKBitmap? scaledBitmap = null;
            SKBitmap inputBitmap = skBitmap;
            try
            {
                if (upscale > 1.01)
                {
                    int targetW = Math.Max(1, (int)Math.Round(origW * upscale));
                    int targetH = Math.Max(1, (int)Math.Round(origH * upscale));
                    var scaledInfo = new SKImageInfo(targetW, targetH, skBitmap.ColorType, skBitmap.AlphaType);
                    scaledBitmap = skBitmap.Resize(scaledInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                    if (scaledBitmap is not null)
                    {
                        inputBitmap = scaledBitmap;
                    }
                    else
                    {
                        upscale = 1.0;
                    }
                }

                // Desktop UI screenshots are upright; UnClipRatio = 1.45f keeps short 2-char CJK words (e.g.「文羽」)
                // at their true horizontal aspect ratio so PP-OCRv5 rec never collapses them into a single character.
                // Tight ImgResize avoids needlessly upscaling tiny 350x180 Send-button crops to 1440px in DBNet,
                // while RecMaxDegreeOfParallelism parallelizes multi-line recognition across cores!
                int maxInputDim = Math.Max(inputBitmap.Width, inputBitmap.Height);
                var options = tightSingleLineMode
                    ? RapidOcrOptions.Default with
                    {
                        DoAngle = false,
                        Padding = 32,
                        ImgResize = Math.Clamp(maxInputDim + 64, 960, 1600),
                        RecMaxDegreeOfParallelism = OptimalRecParallelism,
                        BoxScoreThresh = 0.40f,
                        BoxThresh = 0.25f,
                        UnClipRatio = 1.45f,
                        TextScore = 0.35f
                    }
                    : RapidOcrOptions.Default with
                    {
                        DoAngle = false,
                        Padding = 28,
                        ImgResize = Math.Clamp(maxInputDim + 64, 960, 1600),
                        RecMaxDegreeOfParallelism = OptimalRecParallelism,
                        BoxScoreThresh = 0.45f,
                        BoxThresh = 0.28f,
                        UnClipRatio = 1.45f,
                        TextScore = 0.40f
                    };

                OcrResult raw;
                lock (_inferLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    ct.ThrowIfCancellationRequested();
                    raw = ocr.Detect(inputBitmap, options);
                }
                sw.Stop();

                double invScale = 1.0 / upscale;
                var blocks = raw.TextBlocks ?? [];
                var parsed = new List<(string Text, float Score, PixelRect Bounds)>(blocks.Length);

                foreach (var block in blocks)
                {
                    string text = (block.Text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(text))
                    {
                        continue;
                    }

                    var pts = block.BoxPoints;
                    if (pts is null || pts.Length == 0)
                    {
                        continue;
                    }

                    double minX = pts.Min(p => p.X) * invScale;
                    double minY = pts.Min(p => p.Y) * invScale;
                    double maxX = pts.Max(p => p.X) * invScale;
                    double maxY = pts.Max(p => p.Y) * invScale;
                    minX = Math.Clamp(minX, 0, origW);
                    minY = Math.Clamp(minY, 0, origH);
                    maxX = Math.Clamp(maxX, minX + 1, origW);
                    maxY = Math.Clamp(maxY, minY + 1, origH);

                    float score = block.CharScores is { Length: > 0 } scores ? scores.Average() : 0f;

                    parsed.Add((text, score, new PixelRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY))));
                }

                // Sort in natural reading order: top-to-bottom rows, left-to-right within each row.
                var ordered = SortReadingOrder(parsed);
                var lines = new List<OcrLineResult>(ordered.Count);
                for (int i = 0; i < ordered.Count; i++)
                {
                    lines.Add(new OcrLineResult
                    {
                        Index = i + 1,
                        Text = ordered[i].Text,
                        Confidence = ordered[i].Score,
                        Bounds = ordered[i].Bounds
                    });
                }

                return new OcrRecognitionResult
                {
                    EngineId = Id,
                    EngineName = DisplayName,
                    LanguageTag = "zh-CN / en",
                    ImageWidth = origW,
                    ImageHeight = origH,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    Lines = lines,
                    FullText = string.Join(Environment.NewLine, lines.Select(l => l.Text))
                };
            }
            finally
            {
                scaledBitmap?.Dispose();
            }
        }

        private static List<(string Text, float Score, PixelRect Bounds)> SortReadingOrder(
            List<(string Text, float Score, PixelRect Bounds)> items)
        {
            if (items.Count <= 1)
            {
                return items;
            }

            var sortedByY = items.OrderBy(i => i.Bounds.Y).ToList();
            var rows = new List<List<(string Text, float Score, PixelRect Bounds)>>();

            foreach (var item in sortedByY)
            {
                double itemCenterY = item.Bounds.Y + item.Bounds.Height / 2.0;
                var matchedRow = rows.FirstOrDefault(r =>
                {
                    double rowCenterY = r.Average(x => x.Bounds.Y + x.Bounds.Height / 2.0);
                    double rowHeight = r.Average(x => x.Bounds.Height);
                    return Math.Abs(itemCenterY - rowCenterY) <= Math.Max(12.0, rowHeight * 0.65);
                });

                if (matchedRow is not null)
                {
                    matchedRow.Add(item);
                }
                else
                {
                    rows.Add([item]);
                }
            }

            var result = new List<(string Text, float Score, PixelRect Bounds)>(items.Count);
            foreach (var row in rows.OrderBy(r => r.Min(x => x.Bounds.Y)))
            {
                result.AddRange(row.OrderBy(x => x.Bounds.X));
            }
            return result;
        }

        private static SKBitmap ConvertToSkBitmap(SoftwareBitmap source)
        {
            byte[] pixels = CoreMediaImagingService.CopyBgraPixels(source);
            var info = new SKImageInfo(source.PixelWidth, source.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            var skBitmap = new SKBitmap(info);
            Marshal.Copy(pixels, 0, skBitmap.GetPixels(), pixels.Length);
            return skBitmap;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_initLock)
            {
                lock (_inferLock)
                {
                    try { _ocr?.Dispose(); } catch { }
                    _ocr = null;
                    try { _sessionOptions?.Dispose(); } catch { }
                    _sessionOptions = null;
                }
            }
        }
    }
}
