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

        public static byte[] CopyBgraPixels(SoftwareBitmap source) =>
            CoreMediaImagingService.CopyBgraPixels(source);

        public static Task<byte[]?> BuildWeChatGroupCollagePngAsync(IReadOnlyList<byte[]> memberAvatarBytes, int canvasSize = 192) =>
            CoreMediaImagingService.BuildWeChatGroupCollagePngAsync(memberAvatarBytes, canvasSize);
    }
}
