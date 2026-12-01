using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Client.Services
{
    public static class AvatarImageService
    {
        public static async Task<BitmapImage?> BytesToBitmapImageAsync(byte[]? bytes)
        {
            if (bytes is null || bytes.Length == 0) return null;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var img = new BitmapImage();
            await img.SetSourceAsync(stream);
            return img;
        }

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

        /// <summary>
        /// Composes up to 9 member avatar images into a classic WeChat-style square group collage PNG
        /// (2x2 for 2-4 members, 3x3 for 5-9 members) using WinRT BitmapDecoder/BitmapEncoder.
        /// </summary>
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

                // Row layouts matching official WeChat group avatar grid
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

                // Allocate BGRA8 premultiplied canvas filled with WeChat soft neutral gray (#E5E7EB)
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

                // Scale so the shorter side equals tileSize, then center-crop to exact square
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
    }
}
