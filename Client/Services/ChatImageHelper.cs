using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Client.Services
{
    public sealed class PendingChatImage
    {
        public byte[] Bytes { get; init; } = [];
        public BitmapImage Preview { get; init; } = new();
        public string DisplayName { get; init; } = "图片";
    }

    public static class ChatImageHelper
    {
        private const uint DefaultMaxEdge = CoreMediaImagingService.DefaultMaxEdge;
        private const float DefaultJpegQuality = CoreMediaImagingService.DefaultJpegQuality;

        public static async Task<PendingChatImage?> TryLoadFromFileAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

            string displayName = Path.GetFileName(filePath);
            byte[] raw = await File.ReadAllBytesAsync(filePath);
            if (raw.Length > 0 && CoreMediaImagingService.IsSupportedImageFormat(raw))
            {
                byte[] compact = await CompressForStorageAsync(raw, DefaultMaxEdge, DefaultJpegQuality);
                var preview = await BytesToBitmapImageAsync(compact);
                if (preview is not null)
                {
                    return new PendingChatImage
                    {
                        Bytes = compact,
                        Preview = preview,
                        DisplayName = displayName
                    };
                }
            }

            using var bmp = await Task.Run(() => OcrService.LoadImageFileFromPathAsync(filePath));
            return await EncodeSoftwareBitmapAsync(bmp, displayName);
        }

        public static async Task<PendingChatImage?> TryLoadFromClipboardAsync()
        {
            var (bmp, _) = await OcrService.TryLoadImageFromClipboardAsync();
            if (bmp is null) return null;
            using (bmp)
            {
                return await EncodeSoftwareBitmapAsync(bmp, "剪贴板图片");
            }
        }

        public static Task<byte[]> CompressForStorageAsync(
            byte[] rawBytes,
            uint maxEdge = DefaultMaxEdge,
            float jpegQuality = DefaultJpegQuality) =>
            CoreMediaImagingService.CompressForStorageAsync(rawBytes, maxEdge, jpegQuality);

        public static async Task<BitmapImage?> BytesToBitmapImageAsync(byte[] bytes)
        {
            if (bytes is null || bytes.Length == 0) return null;
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(stream);
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<PendingChatImage?> EncodeSoftwareBitmapAsync(SoftwareBitmap source, string displayName)
        {
            using var bgra = source.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && source.BitmapAlphaMode == BitmapAlphaMode.Premultiplied
                ? SoftwareBitmap.Copy(source)
                : SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            CoreMediaImagingService.FlattenAlphaOntoWhite(bgra);

            uint w = (uint)bgra.PixelWidth;
            uint h = (uint)bgra.PixelHeight;
            uint targetW = w;
            uint targetH = h;
            if (w > DefaultMaxEdge || h > DefaultMaxEdge)
            {
                double scale = Math.Min((double)DefaultMaxEdge / w, (double)DefaultMaxEdge / h);
                targetW = Math.Max(1, (uint)Math.Round(w * scale));
                targetH = Math.Max(1, (uint)Math.Round(h * scale));
            }

            byte[] encoded = await CoreMediaImagingService.EncodeAsync(bgra, BitmapEncoder.JpegEncoderId, targetW, targetH, quality: DefaultJpegQuality);
            var preview = await BytesToBitmapImageAsync(encoded);
            if (preview is null) return null;

            return new PendingChatImage
            {
                Bytes = encoded,
                Preview = preview,
                DisplayName = displayName
            };
        }

        public static string DetectMimeType(byte[]? b) => CoreMediaImagingService.DetectMimeType(b);
    }
}
