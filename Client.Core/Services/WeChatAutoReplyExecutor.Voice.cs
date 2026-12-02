namespace Client.Services
{
    public sealed partial class WeChatAutoReplyExecutor
    {
        /// <summary>
        /// Sends an audio clip inside the currently opened WeChat 4.x conversation window:
        /// 1. Checks virtual sound card availability (CABLE Input / VB-Audio / user-selected device)
        /// 2. Pre-decodes &amp; pads/chunks PCM (&gt;=1.35s, &lt;=54s per chunk)
        /// 3. For each chunk: clicks the circular voice icon left of「发送」, verifies the green「↑」record-send circle
        ///    via fast BGRA pixel detection, streams 1:1 PCM into the virtual sound card, then clicks the green「↑」circle!
        /// 4. If virtual sound card is disabled/absent or voice icon cannot activate, transparently falls back to file paste.
        /// </summary>
        private async Task<(bool Ok, bool UsedNativeBubble, string Message)> SendVoiceInCurrentWindowAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            int inputX,
            int inputY,
            int sendX,
            int sendY,
            bool hasSendBtn,
            string audioFilePath,
            int slowPad,
            CancellationToken ct,
            OcrRpaHelper.ClipboardBackupScope? clipScope = null)
        {
            var audioCfg = AppServices.Settings.Current;
            var virtualDev = audioCfg.PreferNativeWeChatVoiceBubble
                ? AppServices.VirtualAudio.ResolveTargetDevice(audioCfg.VirtualAudioDeviceName)
                : null;

            if (virtualDev is not null)
            {
                var (prepOk, chunks, prepErr) = await AppServices.VirtualAudio.PrepareAudioChunksForWeChatAsync(audioFilePath, 54.0, ct);
                if (!prepOk || chunks.Count == 0)
                {
                    AppServices.Logs.Warn("VOICE", $"音频预处理失败，降级为文件发送：{prepErr}");
                }
                else
                {
                    // Switch system default microphone to paired virtual mic (CABLE Output) right before clicking WeChat's voice button,
                    // and GUARANTEE restoring the user's original microphone immediately when done or aborted!
                    using var micScope = audioCfg.AutoSwitchDefaultMicOnVoiceSend
                        ? AppServices.VirtualAudio.BeginTemporaryDefaultCaptureScope(virtualDev.Name)
                        : null;
                    if (micScope is { Switched: true })
                    {
                        await Task.Delay(180, ct);
                    }

                    int sentChunks = 0;
                    for (int ci = 0; ci < chunks.Count; ci++)
                    {
                        var chunk = chunks[ci];
                        if (Win32WindowHelper.IsEscapePressed() || ct.IsCancellationRequested)
                        {
                            return (false, false, "用户按下 ESC 中止了语音发送。");
                        }

                        var visRect = OcrRpaHelper.GetEffectiveWindowRect(hwnd, rawRect, preferVisibleBounds: true);

                        // When the text box is empty (standalone voice from UI or WS), WeChat 4.x renders「发送」as faint gray
                        // which OCR often skips (hasSendBtn=false). Measured WeChat 4.x geometry:「发送」center is ~45*scale
                        // from visible right edge and ~33*scale from visible bottom edge;「( )))」voice button is ~51*scale left of it!
                        int anchorSendX = hasSendBtn ? sendX : visRect.Right - (int)Math.Round(45 * scale);
                        int anchorSendY = hasSendBtn ? sendY : visRect.Bottom - (int)Math.Round(33 * scale);

                        AppServices.Logs.Info("VOICE",
                            $"尝试开启微信 4.x 原生语音条（设备=「{virtualDev.Name}」，发送锚点=({anchorSendX},{anchorSendY})，OCR识别发送={(hasSendBtn ? "是" : "几何兜底")}）");

                        // Click the circular voice wave icon directly left of WeChat 4.x's「发送」button and confirm green「↑」appeared
                        var (recActive, greenX, greenY, cancelX, cancelY) = await TryActivateWeChatVoiceRecorderAsync(
                            hwnd, visRect, scale, anchorSendX, anchorSendY, slowPad, ct);

                        if (!recActive)
                        {
                            if (sentChunks > 0)
                            {
                                return (true, true, $"已发送 {sentChunks}/{chunks.Count} 段原生语音。");
                            }
                            AppServices.Logs.Warn("VOICE", "未检测到微信 4.x 底部录音绿色发送按钮（可能为旧版微信或输入框非空），自动降级为音频文件发送。");
                            break;
                        }

                        AppServices.Logs.Info("VOICE",
                            $"微信录音已就绪（绿钮=({greenX},{greenY})），正通过「{virtualDev.Name}」灌流第 {ci + 1}/{chunks.Count} 段语音（{chunk.DurationSeconds:F1} 秒）...");

                        void CancelActiveVoiceRecording()
                        {
                            if (cancelX > 0 && cancelY > 0)
                            {
                                Win32WindowHelper.LeftClickAt(cancelX, cancelY, hwnd, "取消微信语音录制", skipReactivate: true);
                            }
                            else
                            {
                                Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                            }
                        }

                        try
                        {
                            var (streamOk, streamErr) = await AppServices.VirtualAudio.StreamChunkToDeviceAsync(virtualDev.DeviceId, chunk, ct);
                            if (!streamOk)
                            {
                                // Safely cancel recording via × button (or ESC) so partial noise is never sent
                                CancelActiveVoiceRecording();
                                return (false, false, $"虚拟声卡灌流中止：{streamErr}");
                            }

                            await Task.Delay(120 + slowPad / 2, ct);
                            if (!ShouldSendRecordedVoice(ct.IsCancellationRequested, Win32WindowHelper.IsEscapePressed(), CancelActiveVoiceRecording))
                            {
                                return (false, false, "用户按下 ESC 或取消任务，已中止发送微信语音。");
                            }

                            Win32WindowHelper.LeftClickAt(greenX, greenY, hwnd, "点击微信绿色发送语音按钮", skipReactivate: true);
                            sentChunks++;
                            await Task.Delay(380 + slowPad, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            CancelActiveVoiceRecording();
                            throw;
                        }
                    }

                    if (sentChunks == chunks.Count)
                    {
                        AppServices.Logs.Success("VOICE", $"原生绿色语音条发送成功（共 {sentChunks} 段，设备=「{virtualDev.Name}」）。");
                        return (true, true, $"已通过虚拟声卡发出 {sentChunks} 条原生语音。");
                    }
                }
            }
            else if (audioCfg.PreferNativeWeChatVoiceBubble && virtualDev is null)
            {
                AppServices.Logs.Info("VOICE", "未检测到虚拟声卡播放设备（如 VB-CABLE Input），自动降级为发送音频文件。");
            }

            // Fallback: send synthesized audio as file attachment via CF_HDROP
            Win32WindowHelper.LeftClickAt(inputX, inputY, hwnd, "点击微信输入框(音频文件)", skipReactivate: true);
            await Task.Delay(120 + slowPad, ct);
            clipScope?.MarkTouched();
            if (!Win32WindowHelper.SetClipboardFileDropList(audioFilePath))
            {
                return (false, false, $"音频文件写入剪贴板失败：{audioFilePath}");
            }
            await Task.Delay(60, ct);
            Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
            await Task.Delay(420 + slowPad, ct);
            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
            await Task.Delay(220 + slowPad, ct);
            if (hasSendBtn)
            {
                Win32WindowHelper.LeftClickAt(sendX, sendY, hwnd, "点击微信发送(音频文件)", skipReactivate: true);
                await Task.Delay(180 + slowPad, ct);
            }
            return (true, false, "已以音频文件方式发送。");
        }

        internal static bool ShouldSendRecordedVoice(bool isCancelRequested, bool isEscPressed, Action cancelRecording)
        {
            if (isCancelRequested || isEscPressed)
            {
                cancelRecording();
                return false;
            }
            return true;
        }

        /// <summary>
        /// Visually detects the circular voice wave icon「( )))」immediately left of「发送」in WeChat 4.x,
        /// clicks it, and verifies recording started by locating the bright WeChat-green「↑」circle (#07C160)
        /// and green waveform dots in the bottom-right composer strip.
        /// </summary>
        private static async Task<(bool Active, int GreenX, int GreenY, int CancelX, int CancelY)> TryActivateWeChatVoiceRecorderAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            int anchorSendX,
            int anchorSendY,
            int slowPad,
            CancellationToken ct)
        {
            var candidates = new List<(int X, int Y)>(6);

            // 1. Direct pixel detection of the crisp circular「( )))」stroke left of the Send button (works even when「发送」is faint gray!)
            if (TryDetectWeChatVoiceWaveIcon(visRect, anchorSendX, anchorSendY, scale, out int iconX, out int iconY))
            {
                AppServices.Logs.Info("VOICE", $"像素视觉定位到微信 4.x 圆形语音按钮 ({iconX},{iconY})");
                candidates.Add((iconX, iconY));
            }

            // 2. Calibrated DPI-scaled fallbacks left of「发送」center (measured WeChat 4.x distance = ~51*scale)
            (int Dx, int Dy)[] offsets =
            [
                ((int)Math.Round(51 * scale), 0),
                ((int)Math.Round(62 * scale), 0),
                ((int)Math.Round(42 * scale), 0),
                ((int)Math.Round(51 * scale), -(int)Math.Round(6 * scale))
            ];
            foreach (var (dx, dy) in offsets)
            {
                int vx = anchorSendX - dx;
                int vy = anchorSendY + dy;
                if (vx <= visRect.Left + visRect.Width * 0.35 || vy >= visRect.Bottom - 4) continue;
                if (!candidates.Any(c => Math.Abs(c.X - vx) <= 8 && Math.Abs(c.Y - vy) <= 8))
                {
                    candidates.Add((vx, vy));
                }
            }

            foreach (var (vx, vy) in candidates)
            {
                ClickVisualOverlay.HideImmediately();
                Win32WindowHelper.LeftClickAt(vx, vy, hwnd, "点击微信4.x语音录制按钮", skipReactivate: true);
                await Task.Delay(320 + slowPad, ct);

                var (found, gx, gy, cx, cy) = DetectWeChatRecordingGreenSendCircle(visRect, anchorSendX, anchorSendY, scale);
                if (found)
                {
                    return (true, gx, gy, cx, cy);
                }
            }

            return (false, 0, 0, 0, 0);
        }

        /// <summary>
        /// Locates the circular「( )))」voice wave icon immediately left of WeChat 4.x's「发送」button
        /// by scanning the clean composer background strip for the dark/high-contrast ring stroke.
        /// Works in both Light and Dark themes regardless of whether「发送」is enabled or faint gray.
        /// </summary>
        private static bool TryDetectWeChatVoiceWaveIcon(
            Win32WindowHelper.RECT visRect,
            int anchorSendX,
            int anchorSendY,
            double scale,
            out int screenX,
            out int screenY)
        {
            screenX = 0;
            screenY = 0;

            // Measured WeChat 4.x layout:「发送」pill spans fromRight ~16..70*scale,「( )))」icon sits at fromRight ~84..108*scale
            // (center ~51*scale left of「发送」center). Keep stripRight safely left of the Send pill yet well right of the voice icon!
            int stripRight = Math.Min(visRect.Right - (int)Math.Round(74 * scale), anchorSendX - (int)Math.Round(28 * scale));
            int stripW = Math.Clamp((int)Math.Round(76 * scale), 48, 150);
            int stripH = Math.Clamp((int)Math.Round(56 * scale), 36, 110);
            int left = Math.Max(visRect.Left + (int)(visRect.Width * 0.35), stripRight - stripW);
            int top = Math.Max(visRect.Top + 8, anchorSendY - stripH / 2);
            stripW = stripRight - left;
            if (top + stripH > visRect.Bottom - 2) stripH = visRect.Bottom - 2 - top;
            if (stripW < 28 || stripH < 24) return false;

            byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(left, top, stripW, stripH);
            if (bgra is null || bgra.Length < stripW * stripH * 4) return false;

            // Sample clean composer background from top 2 rows of the strip
            var bS = new List<byte>(stripW * 2);
            var gS = new List<byte>(stripW * 2);
            var rS = new List<byte>(stripW * 2);
            for (int y = 0; y < Math.Min(2, stripH); y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = 0; x < stripW; x += 2)
                {
                    int off = rowOff + x * 4;
                    bS.Add(bgra[off]);
                    gS.Add(bgra[off + 1]);
                    rS.Add(bgra[off + 2]);
                }
            }
            if (bS.Count == 0) return false;
            bS.Sort(); gS.Sort(); rS.Sort();
            byte bgB = bS[bS.Count / 2];
            byte bgG = gS[gS.Count / 2];
            byte bgR = rS[rS.Count / 2];

            int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            int strokeCount = 0;
            // Exclude outer 3px border margin so window frame lines never pollute centroid
            for (int y = 3; y < stripH - 3; y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = 3; x < stripW - 3; x++)
                {
                    int off = rowOff + x * 4;
                    int diff = Math.Abs(bgra[off] - bgB) + Math.Abs(bgra[off + 1] - bgG) + Math.Abs(bgra[off + 2] - bgR);
                    if (diff >= 110)
                    {
                        strokeCount++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (strokeCount < (int)Math.Round(24 * scale * scale)) return false;
            int boxW = maxX - minX + 1;
            int boxH = maxY - minY + 1;
            if (boxW < 12 * scale || boxH < 12 * scale || boxW > 46 * scale || boxH > 46 * scale)
            {
                return false;
            }

            screenX = left + (minX + maxX) / 2;
            screenY = top + (minY + maxY) / 2;
            return true;
        }

        private static (bool Found, int GreenX, int GreenY, int CancelX, int CancelY) DetectWeChatRecordingGreenSendCircle(
            Win32WindowHelper.RECT rawRect,
            int sendX,
            int sendY,
            double scale)
        {
            int stripW = Math.Clamp((int)Math.Round(300 * scale), 180, Math.Max(180, rawRect.Width / 2));
            int stripH = Math.Clamp((int)Math.Round(72 * scale), 44, 128);
            int left = Math.Max(rawRect.Left + 8, Math.Min(sendX + (int)Math.Round(68 * scale), rawRect.Right - 4) - stripW);
            int top = Math.Max(rawRect.Top + 8, sendY - stripH / 2);
            if (left + stripW > rawRect.Right) stripW = rawRect.Right - left;
            if (top + stripH > rawRect.Bottom) stripH = rawRect.Bottom - top;
            if (stripW < 80 || stripH < 30) return (false, 0, 0, 0, 0);

            byte[]? bgra = Win32WindowHelper.CaptureScreenRectBgra(left, top, stripW, stripH);
            if (bgra is null || bgra.Length < stripW * stripH * 4) return (false, 0, 0, 0, 0);

            // 1. Scan rightmost ~90*scale px for the bright WeChat-green「↑」circle (#07C160: R≈7, G≈193, B≈96)
            int rightZoneStart = Math.Max(0, stripW - (int)Math.Round(96 * scale));
            long sumX = 0, sumY = 0;
            int minGx = int.MaxValue, maxGx = int.MinValue, minGy = int.MaxValue, maxGy = int.MinValue;
            int greenCount = 0;

            for (int y = 0; y < stripH; y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = rightZoneStart; x < stripW; x++)
                {
                    int off = rowOff + x * 4;
                    byte b = bgra[off];
                    byte g = bgra[off + 1];
                    byte r = bgra[off + 2];
                    if (g >= 145 && (g - r) >= 55 && (g - b) >= 35)
                    {
                        sumX += x;
                        sumY += y;
                        greenCount++;
                        if (x < minGx) minGx = x;
                        if (x > maxGx) maxGx = x;
                        if (y < minGy) minGy = y;
                        if (y > maxGy) maxGy = y;
                    }
                }
            }

            int minPixels = (int)Math.Round(160 * scale * scale);
            if (greenCount < minPixels) return (false, 0, 0, 0, 0);

            int clusterW = maxGx - minGx + 1;
            int clusterH = maxGy - minGy + 1;
            // The green ↑ button is roughly circular (aspect ratio ~0.65..1.55, not a wide rectangular Send button!)
            double aspect = clusterH > 0 ? (double)clusterW / clusterH : 9.9;
            if (clusterW < 18 * scale || clusterH < 18 * scale || aspect > 1.65)
            {
                return (false, 0, 0, 0, 0);
            }

            // 2. Also confirm recording green waveform dots appear inside the pill to the left of the green circle
            int dotsLeft = Math.Max(0, minGx - (int)Math.Round(175 * scale));
            int dotsRight = Math.Max(dotsLeft, minGx - (int)Math.Round(14 * scale));
            int dotGreenCount = 0;
            for (int y = Math.Max(0, minGy); y <= Math.Min(stripH - 1, maxGy); y++)
            {
                int rowOff = y * stripW * 4;
                for (int x = dotsLeft; x < dotsRight; x++)
                {
                    int off = rowOff + x * 4;
                    byte b = bgra[off];
                    byte g = bgra[off + 1];
                    byte r = bgra[off + 2];
                    if (g >= 140 && (g - r) >= 50 && (g - b) >= 30)
                    {
                        dotGreenCount++;
                    }
                }
            }

            if (dotGreenCount < (int)Math.Round(12 * scale))
            {
                return (false, 0, 0, 0, 0);
            }

            int gxScreen = left + (int)Math.Round((double)sumX / greenCount);
            int gyScreen = top + (int)Math.Round((double)sumY / greenCount);
            int cancelX = Math.Max(rawRect.Left + 24, gxScreen - (int)Math.Round(218 * scale));
            return (true, gxScreen, gyScreen, cancelX, gyScreen);
        }
    }
}
