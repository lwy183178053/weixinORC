using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Client.Services
{
    /// <summary>
    /// Non-UI WinRT imaging helpers (pixel extraction, WeChat 9-grid group avatar collage,
    /// chat image storage compression, and MIME detection) shared by Client.Core and Client UI.
    /// </summary>
    public static class CoreMediaImagingService
    {
        public const uint DefaultMaxEdge = 960;
        public const float DefaultJpegQuality = 0.72f;
        private const int SkipSmallJpegBytes = 48 * 1024;
        private const int SkipSmallPngStickerBytes = 72 * 1024;

        public static byte[] CopyBgraPixels(SoftwareBitmap source)
        {
            SoftwareBitmap bgra = source.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
                                  source.BitmapAlphaMode == BitmapAlphaMode.Premultiplied
                ? source
                : SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            try
            {
                byte[] pixels = new byte[checked(bgra.PixelWidth * bgra.PixelHeight * 4)];
                bgra.CopyToBuffer(pixels.AsBuffer());
                return pixels;
            }
            finally
            {
                if (!ReferenceEquals(bgra, source))
                {
                    bgra.Dispose();
                }
            }
        }

        public static async Task<byte[]?> BuildWeChatGroupCollagePngAsync(IReadOnlyList<byte[]> memberAvatarBytes, int canvasSize = 192)
        {
            if (memberAvatarBytes is null || memberAvatarBytes.Count == 0) return null;
            int count = Math.Min(9, memberAvatarBytes.Count);
            if (count == 1) return memberAvatarBytes[0];

            try
            {
                int gap = Math.Max(3, canvasSize / 48);
                int pad = Math.Max(4, canvasSize / 32);
                int cols = count <= 4 ? 2 : 3;
                int tileSize = Math.Max(16, (canvasSize - pad * 2 - gap * (cols - 1)) / cols);

                int[] rowCounts = count switch
                {
                    2 => [2],
                    3 => [1, 2],
                    4 => [2, 2],
                    5 => [2, 3],
                    6 => [3, 3],
                    7 => [1, 3, 3],
                    8 => [2, 3, 3],
                    _ => [3, 3, 3]
                };

                byte[] canvas = new byte[canvasSize * canvasSize * 4];
                for (int i = 0; i < canvas.Length; i += 4)
                {
                    canvas[i] = 0xEB;     // B
                    canvas[i + 1] = 0xE7; // G
                    canvas[i + 2] = 0xE5; // R
                    canvas[i + 3] = 0xFF; // A
                }

                int totalGridH = rowCounts.Length * tileSize + (rowCounts.Length - 1) * gap;
                int startY = (canvasSize - totalGridH) / 2;

                int imgIdx = 0;
                int drawn = 0;
                for (int r = 0; r < rowCounts.Length && imgIdx < count; r++)
                {
                    int inRow = rowCounts[r];
                    int rowW = inRow * tileSize + (inRow - 1) * gap;
                    int startX = (canvasSize - rowW) / 2;
                    int dstY = startY + r * (tileSize + gap);

                    for (int c = 0; c < inRow && imgIdx < count; c++, imgIdx++)
                    {
                        byte[]? tileBgra = await DecodeSquareTileBgraAsync(memberAvatarBytes[imgIdx], tileSize);
                        if (tileBgra is null) continue;

                        int dstX = startX + c * (tileSize + gap);
                        for (int y = 0; y < tileSize; y++)
                        {
                            int cy = dstY + y;
                            if (cy < 0 || cy >= canvasSize) continue;
                            int copyPixels = Math.Min(tileSize, canvasSize - Math.Max(0, dstX));
                            if (copyPixels <= 0) continue;
                            int srcStart = y * tileSize * 4 + (dstX < 0 ? -dstX * 4 : 0);
                            int dstStart = (cy * canvasSize + Math.Max(0, dstX)) * 4;
                            System.Buffer.BlockCopy(tileBgra, srcStart, canvas, dstStart, copyPixels * 4);
                        }
                        drawn++;
                    }
                }

                if (drawn == 0) return null;

                using var outBmp = SoftwareBitmap.CreateCopyFromBuffer(
                    canvas.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    canvasSize,
                    canvasSize,
                    BitmapAlphaMode.Premultiplied);

                using var outStream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                encoder.SetSoftwareBitmap(outBmp);
                await encoder.FlushAsync();
                outStream.Seek(0);

                var pngBytes = new byte[outStream.Size];
                await outStream.ReadAsync(pngBytes.AsBuffer(), (uint)pngBytes.Length, InputStreamOptions.None);
                return pngBytes;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<byte[]?> DecodeSquareTileBgraAsync(byte[] rawBytes, int tileSize)
        {
            if (rawBytes is null || rawBytes.Length < 12) return null;
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(rawBytes.AsBuffer());
                stream.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(stream);
                uint srcW = decoder.PixelWidth;
                uint srcH = decoder.PixelHeight;
                if (srcW == 0 || srcH == 0) return null;

                double scale = Math.Max(tileSize / (double)srcW, tileSize / (double)srcH);
                uint scaledW = Math.Max((uint)tileSize, (uint)Math.Round(srcW * scale));
                uint scaledH = Math.Max((uint)tileSize, (uint)Math.Round(srcH * scale));

                var transform = new BitmapTransform
                {
                    ScaledWidth = scaledW,
                    ScaledHeight = scaledH,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                    Bounds = new BitmapBounds
                    {
                        X = (scaledW - (uint)tileSize) / 2,
                        Y = (scaledH - (uint)tileSize) / 2,
                        Width = (uint)tileSize,
                        Height = (uint)tileSize
                    }
                };

                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                byte[] pixels = pixelData.DetachPixelData();
                return pixels.Length == tileSize * tileSize * 4 ? pixels : null;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<byte[]> CompressForStorageAsync(
            byte[] rawBytes,
            uint maxEdge = DefaultMaxEdge,
            float jpegQuality = DefaultJpegQuality)
        {
            if (rawBytes is null || rawBytes.Length == 0) return rawBytes ?? [];
            if (IsGif(rawBytes)) return rawBytes;
            if (IsJpeg(rawBytes) && rawBytes.Length <= SkipSmallJpegBytes) return rawBytes;

            try
            {
                using var inputStream = new InMemoryRandomAccessStream();
                await inputStream.WriteAsync(rawBytes.AsBuffer());
                inputStream.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(inputStream);
                uint w = decoder.PixelWidth;
                uint h = decoder.PixelHeight;
                if (w == 0 || h == 0) return rawBytes;

                if (!IsJpeg(rawBytes) && w <= 512 && h <= 512 && rawBytes.Length <= SkipSmallPngStickerBytes)
                {
                    return rawBytes;
                }

                uint targetW = w;
                uint targetH = h;
                if (w > maxEdge || h > maxEdge)
                {
                    double scale = Math.Min((double)maxEdge / w, (double)maxEdge / h);
                    targetW = Math.Max(1, (uint)Math.Round(w * scale));
                    targetH = Math.Max(1, (uint)Math.Round(h * scale));
                }

                if (IsJpeg(rawBytes) && targetW == w && targetH == h && rawBytes.Length <= 85 * 1024)
                {
                    return rawBytes;
                }

                using var decoded = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied);

                if (!IsJpeg(rawBytes))
                {
                    FlattenAlphaOntoWhite(decoded);
                }

                byte[] compressed = await EncodeAsync(decoded, BitmapEncoder.JpegEncoderId, targetW, targetH, jpegQuality);
                if (compressed.Length > 0 && compressed.Length < rawBytes.Length)
                {
                    return compressed;
                }
                return rawBytes;
            }
            catch
            {
                return rawBytes;
            }
        }

        public static string DetectMimeType(byte[]? b)
        {
            if (b is null || b.Length < 4) return "image/jpeg";
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
            if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38) return "image/gif";
            if (b.Length >= 12 && b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
                b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return "image/webp";
            return "image/jpeg";
        }

        public static bool IsGif(byte[] raw) =>
            raw.Length >= 4 && raw[0] == (byte)'G' && raw[1] == (byte)'I' && raw[2] == (byte)'F' && raw[3] == (byte)'8';

        public static bool IsJpeg(byte[] raw) =>
            raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF;

        public static bool IsPng(byte[] raw) =>
            raw.Length >= 8 &&
            raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47 &&
            raw[4] == 0x0D && raw[5] == 0x0A && raw[6] == 0x1A && raw[7] == 0x0A;

        public static bool IsWebp(byte[] raw) =>
            raw.Length >= 12 &&
            raw[0] == (byte)'R' && raw[1] == (byte)'I' && raw[2] == (byte)'F' && raw[3] == (byte)'F' &&
            raw[8] == (byte)'W' && raw[9] == (byte)'E' && raw[10] == (byte)'B' && raw[11] == (byte)'P';

        public static bool IsSupportedImageFormat(byte[] raw) =>
            IsPng(raw) || IsJpeg(raw) || IsWebp(raw) || IsGif(raw);

        public static void FlattenAlphaOntoWhite(SoftwareBitmap bgraPremul)
        {
            try
            {
                int byteCount = bgraPremul.PixelWidth * bgraPremul.PixelHeight * 4;
                if (byteCount <= 0 || byteCount > 40 * 1024 * 1024) return;
                byte[] pixels = new byte[byteCount];
                bgraPremul.CopyToBuffer(pixels.AsBuffer());

                bool modified = false;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte a = pixels[i + 3];
                    if (a == 255) continue;
                    int invA = 255 - a;
                    pixels[i] = (byte)Math.Min(255, pixels[i] + invA);
                    pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] + invA);
                    pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] + invA);
                    pixels[i + 3] = 255;
                    modified = true;
                }
                if (modified)
                {
                    bgraPremul.CopyFromBuffer(pixels.AsBuffer());
                }
            }
            catch
            {
            }
        }

        public static async Task<byte[]> EncodeAsync(SoftwareBitmap bgra, Guid encoderId, uint targetW, uint targetH, float? quality)
        {
            using var stream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder;
            if (quality.HasValue)
            {
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(quality.Value, Windows.Foundation.PropertyType.Single) }
                };
                encoder = await BitmapEncoder.CreateAsync(encoderId, stream, props);
            }
            else
            {
                encoder = await BitmapEncoder.CreateAsync(encoderId, stream);
            }

            encoder.SetSoftwareBitmap(bgra);
            if (targetW != (uint)bgra.PixelWidth || targetH != (uint)bgra.PixelHeight)
            {
                encoder.BitmapTransform.ScaledWidth = targetW;
                encoder.BitmapTransform.ScaledHeight = targetH;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            await encoder.FlushAsync();

            byte[] bytes = new byte[stream.Size];
            stream.Seek(0);
            await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
            return bytes;
        }
    }
}
