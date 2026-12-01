using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Client.Dialogs;
using Client.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Client.Services
{
    /// <summary>
    /// Shared UI &amp; media helpers used by CustomersPage and GroupsPage:
    /// - ScrollViewer discovery &amp; near-bottom detection (non-disruptive incremental sync)
    /// - Controlled-concurrency avatar &amp; chat image hydration (up to 4 parallel local reads)
    /// - Unified bubble context-menu configuration, image viewer launch, clipboard copy, voice transcription
    /// </summary>
    public static class ChatPageSharedHelper
    {
        private sealed class ScrollWatcherToken
        {
            public Action? OnNearBottom { get; set; }
            public double ThresholdPx { get; set; }
        }

        private sealed class TranscriptionGate
        {
            public int InFlight;
        }

        private static readonly ConditionalWeakTable<ScrollViewer, ScrollWatcherToken> AttachedScrollWatchers = new();
        private static readonly ConditionalWeakTable<ChatBubbleItem, TranscriptionGate> InFlightVoiceTranscriptions = new();

        public static ScrollViewer? FindScrollViewer(DependencyObject? root)
        {
            if (root is null) return null;
            if (root is ScrollViewer sv) return sv;

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var found = FindScrollViewer(child);
                if (found is not null) return found;
            }
            return null;
        }

        public static bool IsListNearBottom(ListView listView, double thresholdPx = 120.0)
        {
            var sv = FindScrollViewer(listView);
            if (sv is null) return true;
            if (sv.ScrollableHeight <= 4.0) return true;
            return (sv.ScrollableHeight - sv.VerticalOffset) <= thresholdPx;
        }

        public static void AttachScrollNearBottomWatcher(ListView listView, Action onNearBottom, double thresholdPx = 120.0)
        {
            var sv = FindScrollViewer(listView);
            if (sv is null) return;

            if (AttachedScrollWatchers.TryGetValue(sv, out var existing))
            {
                existing.OnNearBottom = onNearBottom;
                existing.ThresholdPx = thresholdPx;
                return;
            }

            var token = new ScrollWatcherToken
            {
                OnNearBottom = onNearBottom,
                ThresholdPx = thresholdPx
            };
            AttachedScrollWatchers.Add(sv, token);
            sv.ViewChanged += (sender, _) =>
            {
                if (sender is ScrollViewer viewer &&
                    AttachedScrollWatchers.TryGetValue(viewer, out var t) &&
                    (viewer.ScrollableHeight <= 4.0 || (viewer.ScrollableHeight - viewer.VerticalOffset) <= t.ThresholdPx))
                {
                    t.OnNearBottom?.Invoke();
                }
            };
        }

        /// <summary>
        /// Downloads avatars with bounded concurrency (default 4) off the UI thread,
        /// then decodes and applies BitmapImages safely on the provided DispatcherQueue.
        /// </summary>
        public static async Task HydrateAvatarsConcurrentlyAsync<T>(
            IReadOnlyList<T> items,
            Func<T, string?> getAvatarUrl,
            Func<T, bool> hasImage,
            Action<T, BitmapImage> applyOnUiThread,
            DispatcherQueue dispatcher,
            CancellationToken ct,
            int maxConcurrency = 4,
            string logLabel = "头像")
        {
            if (items.Count == 0) return;

            var pending = new List<(T Item, string Url)>();
            foreach (var item in items)
            {
                if (hasImage(item)) continue;
                string? url = getAvatarUrl(item);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    pending.Add((item, url));
                }
            }
            if (pending.Count == 0) return;

            using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
            var tasks = pending.Select(async entry =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (ct.IsCancellationRequested || hasImage(entry.Item)) return;
                    byte[]? bytes = await AppServices.Backend.DownloadAvatarBytesAsync(entry.Url, ct);
                    if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return;

                    await RunOnUiAsync(dispatcher, async () =>
                    {
                        if (ct.IsCancellationRequested || hasImage(entry.Item)) return;
                        var img = await AvatarImageService.BytesToBitmapImageAsync(bytes);
                        if (img is not null && !ct.IsCancellationRequested)
                        {
                            applyOnUiThread(entry.Item, img);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("UI", $"加载{logLabel}异常：{ex.Message}");
                }
                finally
                {
                    gate.Release();
                }
            });

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Downloads chat bubble images with bounded concurrency (default 4) off the UI thread,
        /// then decodes BitmapImages safely on the provided DispatcherQueue.
        /// </summary>
        public static async Task HydrateChatBubbleImagesConcurrentlyAsync(
            IReadOnlyList<ChatBubbleItem> bubbles,
            DispatcherQueue dispatcher,
            CancellationToken ct,
            int maxConcurrency = 4,
            string logLabel = "聊天图片")
        {
            if (bubbles.Count == 0) return;

            var pending = bubbles
                .Where(b => !string.IsNullOrWhiteSpace(b.ImageUrl) && b.BubbleImage is null)
                .ToList();
            if (pending.Count == 0) return;

            using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
            var tasks = pending.Select(async bubble =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (ct.IsCancellationRequested || bubble.BubbleImage is not null) return;
                    byte[]? bytes = await AppServices.Backend.DownloadChatImageBytesAsync(bubble.ImageUrl, ct);
                    if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return;

                    await RunOnUiAsync(dispatcher, async () =>
                    {
                        if (ct.IsCancellationRequested || bubble.BubbleImage is not null) return;
                        var img = await ChatImageHelper.BytesToBitmapImageAsync(bytes);
                        if (img is not null && !ct.IsCancellationRequested)
                        {
                            bubble.BubbleImageBytes = bytes;
                            bubble.BubbleImage = img;
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("UI", $"加载{logLabel}异常：{ex.Message}");
                }
                finally
                {
                    gate.Release();
                }
            });

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static Task RunOnUiAsync(DispatcherQueue dispatcher, Func<Task> action)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    await action();
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                tcs.TrySetResult(false);
            }
            return tcs.Task;
        }

        /// <summary>
        /// Displays a unified right-click menu on any chat bubble across all 4 chat pages:
        /// - Always includes「复制」(copies text, voice transcript, or image bitmap directly)
        /// - For voice bubbles, also includes「语音转文字 / 重新转文字」
        /// </summary>
        public static void ShowBubbleContextMenu(
            UIElement sender,
            ContextRequestedEventArgs args,
            Func<ChatBubbleItem, Task>? onTranscribeVoiceAsync = null,
            Action<string>? onStatus = null)
        {
            if (sender is not FrameworkElement target ||
                target.DataContext is not ChatBubbleItem item)
            {
                return;
            }

            args.Handled = true;

            var flyout = new MenuFlyout();

            var copyItem = new MenuFlyoutItem
            {
                Text = "复制",
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            copyItem.Click += async (_, _) =>
            {
                try
                {
                    string status = await CopyBubbleToClipboardAsync(item);
                    onStatus?.Invoke(status);
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("UI", $"复制消息异常：{ex.Message}");
                    onStatus?.Invoke($"复制失败：{ex.Message}");
                }
            };
            flyout.Items.Add(copyItem);

            if (item.IsVoiceMessage && onTranscribeVoiceAsync is not null)
            {
                var transcribeItem = new MenuFlyoutItem
                {
                    Text = VoiceTranscriptionService.HasSavedTranscript(item.Content) ? "重新转文字" : "语音转文字",
                    Icon = new FontIcon { Glyph = "\uE8C1" }
                };
                transcribeItem.Click += async (_, _) =>
                {
                    try
                    {
                        await onTranscribeVoiceAsync(item);
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("UI", $"语音转文字异常：{ex.Message}");
                        onStatus?.Invoke($"语音转文字异常：{ex.Message}");
                    }
                };
                flyout.Items.Add(transcribeItem);
            }

            if (args.TryGetPosition(target, out var pos))
            {
                flyout.ShowAt(target, new FlyoutShowOptions { Position = pos });
            }
            else
            {
                flyout.ShowAt(target);
            }
        }

        public static async Task OpenBubbleImageViewerAsync(ChatBubbleItem item, string? entityDisplayName, string defaultImageKind)
        {
            byte[]? bytes = item.BubbleImageBytes;
            if ((bytes is null || bytes.Length == 0) && !string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                bytes = await AppServices.Backend.DownloadChatImageBytesAsync(item.ImageUrl);
                if (bytes is { Length: > 0 })
                {
                    item.BubbleImageBytes = bytes;
                }
            }

            if (bytes is { Length: > 0 })
            {
                string kind = item.IsVideoMessage ? "视频封面" : defaultImageKind;
                string title = !string.IsNullOrWhiteSpace(entityDisplayName)
                    ? $"{entityDisplayName} · {kind}"
                    : $"{kind}查看器";
                ImageViewerWindow.ShowImage(bytes, title);
            }
        }

        public static async Task<string> CopyBubbleToClipboardAsync(ChatBubbleItem item)
        {
            try
            {
                // 1. Image bubble: always copy the actual image bitmap directly (never placeholder text like "[图片]")
                if (item.HasImage && !item.IsVideoMessage && !item.HasVideo)
                {
                    byte[]? bytes = item.BubbleImageBytes;
                    if ((bytes is null || bytes.Length == 0) && !string.IsNullOrWhiteSpace(item.ImageUrl))
                    {
                        bytes = await AppServices.Backend.DownloadChatImageBytesAsync(item.ImageUrl);
                        if (bytes is { Length: > 0 })
                        {
                            item.BubbleImageBytes = bytes;
                        }
                    }

                    if (bytes is { Length: > 0 })
                    {
                        await CopyImageBytesToClipboardAsync(bytes);
                        return "已复制图片到剪贴板。";
                    }
                }

                // 2. Voice bubble: copy clean transcript if already transcribed
                if (item.IsVoiceMessage)
                {
                    string transcript = VoiceTranscriptionService.TryExtractTranscript(item.Content);
                    string textToCopy = !string.IsNullOrWhiteSpace(transcript) ? transcript : item.Content;
                    if (!string.IsNullOrWhiteSpace(textToCopy))
                    {
                        var pkg = new DataPackage();
                        pkg.SetText(textToCopy);
                        Clipboard.SetContent(pkg);
                        Clipboard.Flush();
                        return !string.IsNullOrWhiteSpace(transcript)
                            ? "已复制语音转文字内容。"
                            : "已复制该条消息内容。";
                    }
                    return "该条语音尚未转文字，请右键选择「语音转文字」。";
                }

                // 3. Standard text / card / video bubble
                if (!string.IsNullOrWhiteSpace(item.Content))
                {
                    var pkg = new DataPackage();
                    pkg.SetText(item.Content);
                    Clipboard.SetContent(pkg);
                    Clipboard.Flush();
                    return "已复制该条消息内容。";
                }

                if (item.BubbleImageBytes is { Length: > 0 } fallbackBytes)
                {
                    await CopyImageBytesToClipboardAsync(fallbackBytes);
                    return "已复制图片到剪贴板。";
                }

                return "该条消息暂无可复制的内容。";
            }
            catch (Exception ex)
            {
                return $"复制失败：{ex.Message}";
            }
        }

        public static async Task CopyImageBytesToClipboardAsync(byte[] imageBytes)
        {
            var outputStream = new InMemoryRandomAccessStream();
            bool encoded = false;
            try
            {
                using var inputStream = new InMemoryRandomAccessStream();
                await inputStream.WriteAsync(imageBytes.AsBuffer());
                inputStream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(inputStream);
                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
                encoder.SetSoftwareBitmap(softwareBitmap);
                await encoder.FlushAsync();
                outputStream.Seek(0);
                encoded = true;
            }
            catch
            {
                outputStream.Size = 0;
                outputStream.Seek(0);
            }

            if (!encoded)
            {
                await outputStream.WriteAsync(imageBytes.AsBuffer());
                outputStream.Seek(0);
            }

            var pkg = new DataPackage();
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(outputStream));
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }

        public static (bool Ok, string ErrorMessage) CopyTextToClipboard(string text)
        {
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(text);
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public static Task<string> TranscribeVoiceBubbleAsync(
            ChatBubbleItem item,
            Func<string, Task<(bool Ok, string ErrorMessage)>>? persistMergedContentAsync,
            DispatcherQueue? dispatcher = null,
            CancellationToken ct = default) =>
            TranscribeVoiceBubbleCoreAsync(
                item,
                persistMergedContentAsync,
                VoiceTranscriptionService.TranscribeAsync,
                msg => AppServices.Logs.Warn("UI", msg),
                dispatcher,
                ct);

        internal static async Task<string> TranscribeVoiceBubbleCoreAsync(
            ChatBubbleItem item,
            Func<string, Task<(bool Ok, string ErrorMessage)>>? persistMergedContentAsync,
            Func<string, CancellationToken, Task<VoiceTranscriptionResult>> transcribeAsync,
            Action<string>? warnLog = null,
            DispatcherQueue? dispatcher = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(item.AudioUrl))
            {
                return "该条语音音频尚未落盘，请稍候自动同步完成后再试。";
            }

            if (ct.IsCancellationRequested)
            {
                return "已取消语音转文字。";
            }

            var gate = InFlightVoiceTranscriptions.GetOrCreateValue(item);
            if (Interlocked.CompareExchange(ref gate.InFlight, 1, 0) != 0)
            {
                return "该条语音正在转文字中，请稍候...";
            }

            try
            {
                var res = await transcribeAsync(item.AudioUrl, ct);
                if (res.IsCancelled || ct.IsCancellationRequested)
                {
                    return "已取消语音转文字。";
                }

                if (!res.Success || string.IsNullOrWhiteSpace(res.Text))
                {
                    return res.ErrorMessage;
                }

                string mergedContent = VoiceTranscriptionService.MergeTranscriptIntoContent(item.Content, res.Text);
                if (dispatcher is not null && !dispatcher.HasThreadAccess)
                {
                    await RunOnUiAsync(dispatcher, () =>
                    {
                        item.Content = mergedContent;
                        return Task.CompletedTask;
                    });
                }
                else
                {
                    item.Content = mergedContent;
                }

                if (item.Id > 0 && persistMergedContentAsync is not null)
                {
                    try
                    {
                        var (ok, err) = await persistMergedContentAsync(mergedContent);
                        return ok
                            ? $"✓ 语音转文字已完成并永久保存（{res.EngineLabel}）。"
                            : $"已识别文字，但本地持久化保存失败：{err}";
                    }
                    catch (OperationCanceledException)
                    {
                        return "已取消语音转文字。";
                    }
                    catch (Exception ex)
                    {
                        warnLog?.Invoke($"语音转文字持久化失败：{ex.Message}");
                        return $"已识别文字，但本地持久化保存失败：{ex.Message}";
                    }
                }

                return $"✓ 语音转文字已完成（{res.EngineLabel}）。";
            }
            catch (OperationCanceledException)
            {
                return "已取消语音转文字。";
            }
            finally
            {
                Volatile.Write(ref gate.InFlight, 0);
            }
        }
    }

    /// <summary>
    /// Shared real-time microphone loudness equalizer controller for the chat composer's
    /// live voice recording strip (used by both GroupsPage &amp; CustomersPage).
    /// Zero per-frame allocations; smoothly animates 16 rounded waveform capsules + pulsing REC ring.
    /// </summary>
    internal sealed class VoiceWaveformMeter
    {
        private const int BarCount = 16;
        private static readonly double[] Envelope =
        [
            0.46, 0.58, 0.72, 0.84, 0.93, 0.98, 1.00, 1.00,
            1.00, 1.00, 0.98, 0.93, 0.84, 0.72, 0.58, 0.46
        ];

        private Microsoft.UI.Xaml.Media.SolidColorBrush? _idleBarBrush;
        private Microsoft.UI.Xaml.Media.SolidColorBrush? _activeBarBrush;
        private Microsoft.UI.Xaml.Media.SolidColorBrush? _peakBarBrush;

        private readonly Border[] _bars = new Border[BarCount];
        private readonly float[] _rawLevels = new float[BarCount];
        private readonly double[] _smoothed = new double[BarCount];
        private bool _initialized;
        private int _tickCounter;

        public void EnsureInitialized(StackPanel panel)
        {
            if (_initialized && panel.Children.Count == BarCount) return;
            _idleBarBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(115, 23, 163, 74));
            _activeBarBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 7, 193, 96));
            _peakBarBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 214, 110));

            panel.Children.Clear();
            for (int i = 0; i < BarCount; i++)
            {
                var bar = new Border
                {
                    Width = 3.5,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = _idleBarBrush
                };
                _bars[i] = bar;
                _smoothed[i] = 0;
                panel.Children.Add(bar);
            }
            _initialized = true;
            _tickCounter = 0;
        }

        public void Reset()
        {
            Array.Clear(_smoothed);
            _tickCounter = 0;
            if (!_initialized) return;
            for (int i = 0; i < BarCount; i++)
            {
                _bars[i].Height = 4;
                _bars[i].Background = _idleBarBrush;
            }
        }

        public void Tick(StackPanel panel, UIElement? pulseRing, TextBlock? hintText)
        {
            EnsureInitialized(panel);
            _tickCounter++;

            AppServices.VirtualAudio.CopyRecentMicLevels(_rawLevels);
            float instant = AppServices.VirtualAudio.CurrentMicLevel;

            if (pulseRing is not null)
            {
                pulseRing.Opacity = 0.16 + 0.34 * (0.5 + 0.5 * Math.Sin(_tickCounter * 0.32));
            }

            double maxSmoothed = 0;
            for (int i = 0; i < BarCount; i++)
            {
                // Blend rolling time-history with live symmetric center pulse so speech ripples naturally across the bar
                double sample = Math.Max(_rawLevels[i] * 0.85, instant * Envelope[i]);
                double waveMod = 0.84 + 0.16 * Math.Sin(_tickCounter * 0.45 + i * 0.72);
                double target = Math.Clamp(sample * Envelope[i] * waveMod, 0.0, 1.0);

                // Smooth attack (snappy rise) + gentle decay (studio VU feel)
                double prev = _smoothed[i];
                double next = target > prev
                    ? prev + (target - prev) * 0.64
                    : prev + (target - prev) * 0.28;
                _smoothed[i] = next;
                if (next > maxSmoothed) maxSmoothed = next;

                // Subtle idle breathing height (4..5.5px) when silent, springing up to 22px when speaking
                double idleBreath = 4.0 + 1.2 * (0.5 + 0.5 * Math.Sin(_tickCounter * 0.22 + i * 0.55));
                double height = next < 0.04 ? idleBreath : 4.5 + next * 17.5;
                _bars[i].Height = height;
                _bars[i].Background = next >= 0.72
                    ? _peakBarBrush
                    : next >= 0.10
                        ? _activeBarBrush
                        : _idleBarBrush;
            }

            if (hintText is not null)
            {
                hintText.Text = maxSmoothed >= 0.65
                    ? "音量饱满"
                    : maxSmoothed >= 0.10
                        ? "收音正常"
                        : "请说话...";
            }
        }
    }
}
