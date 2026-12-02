using System.Buffers.Binary;
using Konata.Codec.Audio;
using Konata.Codec.Audio.Codecs;

namespace Client.Services.WeChat4Db
{
    /// <summary>
    /// Decodes WeChat 4.x local media:
    /// - Image asset files (resolved via runtime media bridge)
    /// - Voice blobs (Tencent SILK v3 -> standard playable 24kHz mono PCM WAV via Konata.Codec)
    /// </summary>
    public sealed class WeChat4MediaDecoder
    {
        private static readonly byte[] SilkHeader = "#!SILK_V3"u8.ToArray();
        private static readonly byte[] TencentSilkHeader = [0x02, (byte)'#', (byte)'!', (byte)'S', (byte)'I', (byte)'L', (byte)'K', (byte)'_', (byte)'V', (byte)'3'];

        private readonly string _accountDir;
        private readonly string _wxid;

        public WeChat4MediaDecoder(string accountDir, string wxid = "")
        {
            _accountDir = accountDir;
            _wxid = wxid;
        }

        public byte[]? TryResolveSessionImage(string sessionUsername, IReadOnlyList<string> hints)
        {
            if (string.IsNullOrWhiteSpace(_accountDir) || hints.Count == 0) return null;

            var filtered = new List<string>(hints.Count);
            foreach (var rawHint in hints)
            {
                if (string.IsNullOrWhiteSpace(rawHint)) continue;
                string trimmedHint = rawHint.Trim();
                if (trimmedHint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmedHint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!IsSafeRelativeMediaHint(trimmedHint)) continue;
                filtered.Add(trimmedHint);
            }

            if (filtered.Count == 0) return null;

            byte[]? direct = ResolveSessionImageViaBridge(sessionUsername, filtered);
            if (direct is not null) return direct;

            var thumbHints = new List<string>(filtered.Count);
            foreach (string hint in filtered)
            {
                string ext = Path.GetExtension(hint);
                if (!string.IsNullOrEmpty(ext) ||
                    hint.EndsWith("_t", StringComparison.OrdinalIgnoreCase) ||
                    hint.EndsWith("_h", StringComparison.OrdinalIgnoreCase) ||
                    hint.EndsWith("_m", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                thumbHints.Add(hint + "_t");
            }

            if (thumbHints.Count > 0)
            {
                return ResolveSessionImageViaBridge(sessionUsername, thumbHints);
            }

            return null;
        }

        private byte[]? ResolveSessionImageViaBridge(string sessionUsername, List<string> hints)
        {
            var resp = OcrFrameRuntimeBridge.Wx4ResolveMedia(new Wx4ResolveMediaReq
            {
                Mode = "session_image",
                AccountDir = _accountDir,
                Wxid = _wxid,
                SessionUsername = sessionUsername ?? string.Empty,
                MediaHints = hints,
                AllowProcessScan = true,
            });
            if (!resp.Ok || string.IsNullOrWhiteSpace(resp.DataBase64)) return null;

            try
            {
                byte[] decoded = Convert.FromBase64String(resp.DataBase64);
                if (decoded.Length is >= 32 and <= 8 * 1024 * 1024 && IsWebSafeImage(decoded))
                {
                    return decoded;
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Resolves cover thumbnail and video file via runtime media bridge using the message's MD5 hints.
        /// </summary>
        public (byte[]? CoverImageBytes, string? VideoFilePath) TryResolveVideoAssets(IReadOnlyList<string> hints)
        {
            if (string.IsNullOrWhiteSpace(_accountDir) || hints.Count == 0) return (null, null);

            var filtered = new List<string>(hints.Count);
            foreach (var rawHint in hints)
            {
                if (string.IsNullOrWhiteSpace(rawHint)) continue;
                string trimmedHint = rawHint.Trim();
                if (IsSafeRelativeMediaHint(trimmedHint))
                {
                    filtered.Add(trimmedHint);
                }
            }

            if (filtered.Count == 0) return (null, null);

            var resp = OcrFrameRuntimeBridge.Wx4ResolveMedia(new Wx4ResolveMediaReq
            {
                Mode = "video",
                AccountDir = _accountDir,
                Wxid = _wxid,
                MediaHints = filtered,
            });
            if (!resp.Ok) return (null, null);

            byte[]? coverBytes = null;
            if (!string.IsNullOrWhiteSpace(resp.CoverDataBase64))
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(resp.CoverDataBase64);
                    if (raw.Length is >= 32 and <= 8 * 1024 * 1024 && IsWebSafeImage(raw))
                    {
                        coverBytes = TrimRasterTrailer(raw);
                    }
                }
                catch { }
            }

            string? videoPath = string.IsNullOrWhiteSpace(resp.ResolvedPath) ? null : resp.ResolvedPath;
            return (coverBytes, videoPath);
        }

        /// <summary>
        /// Locates a received or sent WeChat 4.x file attachment via runtime media bridge by filename.
        /// </summary>
        public string? TryResolveFileAttachmentPath(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(_accountDir) || !IsSafeSingleFileName(fileName)) return null;
            string cleanName = fileName!.Trim();

            var resp = OcrFrameRuntimeBridge.Wx4ResolveMedia(new Wx4ResolveMediaReq
            {
                Mode = "file",
                AccountDir = _accountDir,
                Wxid = _wxid,
                FileName = cleanName,
            });
            return resp.Ok && !string.IsNullOrWhiteSpace(resp.ResolvedPath) ? resp.ResolvedPath : null;
        }

        internal static bool IsSafeSingleFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            string trimmed = fileName.Trim();
            if (trimmed is "." or "..") return false;
            if (trimmed.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return false;
            if (trimmed.Contains("..", StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>
        /// Decodes Tencent SILK v3 voice bytes into a spec-compliant
        /// 44-byte RIFF/WAVE 24kHz 16-bit mono PCM buffer.
        /// Note: We intentionally bypass Konata.Codec's WavCodec.Encoder because it emits a malformed
        /// 42-byte header ("fmt\0" + wrong RIFF/data sizes) that Windows MediaPlayer rejects.
        /// </summary>
        public static byte[]? DecodeSilkToWav(byte[] rawVoiceBytes)
        {
            if (rawVoiceBytes is null || rawVoiceBytes.Length < 12 || rawVoiceBytes.Length > 16 * 1024 * 1024)
                return null;

            // Already standard WAV (or 43+ byte malformed Konata WAV) or MP3
            if (rawVoiceBytes.Length > 42 &&
                rawVoiceBytes[0] == 'R' && rawVoiceBytes[1] == 'I' && rawVoiceBytes[2] == 'F' && rawVoiceBytes[3] == 'F' &&
                rawVoiceBytes[8] == 'W' && rawVoiceBytes[9] == 'A' && rawVoiceBytes[10] == 'V' && rawVoiceBytes[11] == 'E')
            {
                return RepairMalformedKonataWav(rawVoiceBytes);
            }
            if ((rawVoiceBytes[0] == 'I' && rawVoiceBytes[1] == 'D' && rawVoiceBytes[2] == '3') ||
                (rawVoiceBytes[0] == 0xFF && (rawVoiceBytes[1] & 0xE0) == 0xE0))
            {
                return rawVoiceBytes;
            }

            bool isTencentSilk = rawVoiceBytes.AsSpan().StartsWith(TencentSilkHeader);
            bool isStdSilk = !isTencentSilk && rawVoiceBytes.AsSpan().StartsWith(SilkHeader);
            if (!isTencentSilk && !isStdSilk)
            {
                return null;
            }

            // Ensure Konata.Codec receives standard Tencent SILK header (\x02#!SILK_V3)
            byte[] normalized = isTencentSilk ? rawVoiceBytes : [0x02, .. rawVoiceBytes];

            if (!IsValidSilkFrameStream(normalized))
            {
                return null;
            }

            try
            {
                using var input = new MemoryStream(normalized, writable: false);
                using var pcmOut = new MemoryStream();
                using var pipeline = new AudioPipeline
                {
                    input,
                    new SilkV3Codec.Decoder(),
                    pcmOut
                };

                if (pipeline.Start().GetAwaiter().GetResult())
                {
                    byte[] pcm = pcmOut.ToArray();
                    if (pcm.Length >= 32)
                    {
                        return BuildStandardPcmWav(pcm, sampleRate: 24000, channels: 1, bitsPerSample: 16);
                    }
                }
            }
            catch { }

            return null;
        }

        internal static bool IsSafeRelativeMediaHint(string? hint)
        {
            if (string.IsNullOrWhiteSpace(hint)) return false;
            string trimmed = hint.Trim();
            if (trimmed.IndexOf('\0') >= 0) return false;
            if (Path.IsPathRooted(trimmed) || trimmed.Contains(':')) return false;
            if (trimmed.StartsWith('/') || trimmed.StartsWith('\\')) return false;

            foreach (string seg in trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg.Trim() == "..")
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsValidSilkFrameStream(ReadOnlySpan<byte> normalized)
        {
            if (normalized.Length <= TencentSilkHeader.Length || !normalized.StartsWith(TencentSilkHeader))
            {
                return false;
            }

            int offset = TencentSilkHeader.Length;
            int frameCount = 0;
            while (offset < normalized.Length)
            {
                if (offset + 2 > normalized.Length)
                {
                    return false;
                }

                ushort frameLen = BinaryPrimitives.ReadUInt16LittleEndian(normalized.Slice(offset, 2));
                if (frameLen == 0xFFFF)
                {
                    return frameCount >= 2;
                }

                if (frameLen == 0 || frameLen > 1024)
                {
                    return false;
                }

                if (offset + 2 + frameLen > normalized.Length)
                {
                    return false;
                }

                frameCount++;
                offset += 2 + frameLen;
            }

            return frameCount >= 2;
        }

        public static byte[] BuildStandardPcmWav(ReadOnlySpan<byte> pcm, int sampleRate = 24000, short channels = 1, short bitsPerSample = 16)
        {
            int blockAlign = channels * (bitsPerSample / 8);
            int byteRate = sampleRate * blockAlign;
            byte[] wav = new byte[44 + pcm.Length];

            "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + pcm.Length);
            "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
            "fmt "u8.CopyTo(wav.AsSpan(12, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), byteRate);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)blockAlign);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
            "data"u8.CopyTo(wav.AsSpan(36, 4));
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), pcm.Length);
            pcm.CopyTo(wav.AsSpan(44));
            return wav;
        }

        public static byte[] RepairMalformedKonataWav(byte[] raw)
        {
            if (raw.Length <= 42 ||
                raw[0] != 'R' || raw[1] != 'I' || raw[2] != 'F' || raw[3] != 'F' ||
                raw[8] != 'W' || raw[9] != 'A' || raw[10] != 'V' || raw[11] != 'E' ||
                raw[12] != 'f' || raw[13] != 'm' || raw[14] != 't' || raw[15] != 0 ||
                raw[34] != 'd' || raw[35] != 'a' || raw[36] != 't' || raw[37] != 'a')
            {
                return raw;
            }
            int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(24, 4));
            if (sampleRate is < 8000 or > 48000) sampleRate = 24000;
            short channels = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(22, 2));
            if (channels is < 1 or > 2) channels = 1;
            return BuildStandardPcmWav(raw.AsSpan(42), sampleRate, channels, 16);
        }

        public static byte[]? DecodeDat(byte[] data)
        {
            if (data is null || data.Length is < 16 or > 64 * 1024 * 1024) return null;
            var (ok, imageBytes, _) = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(data, string.Empty, string.Empty);
            return ok ? imageBytes : null;
        }

        private static byte[] TrimRasterTrailer(byte[] data)
        {
            if (data.Length < 16) return data;
            // JPEG: segment-aware EOI scan (strips WeChat trailing 24-byte cache metadata without cutting EXIF thumbnails)
            if (data[0] == 0xFF && data[1] == 0xD8)
            {
                int pos = 2;
                bool inScan = false;
                bool sawScan = false;
                while (pos < data.Length)
                {
                    if (inScan)
                    {
                        int nextFf = Array.IndexOf(data, (byte)0xFF, pos);
                        if (nextFf < 0) break;
                        pos = nextFf;
                    }
                    else if (data[pos] != 0xFF)
                    {
                        break;
                    }
                    while (pos < data.Length && data[pos] == 0xFF) pos++;
                    if (pos >= data.Length) break;
                    byte marker = data[pos++];
                    if (inScan && (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7))) continue;
                    if (marker == 0xD9)
                    {
                        if (sawScan && pos < data.Length) return data[..pos];
                        break;
                    }
                    if (marker is 0x00 or 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) break;
                    if (marker == 0x01) continue;
                    if (pos + 2 > data.Length) break;
                    int segLen = (data[pos] << 8) | data[pos + 1];
                    if (segLen < 2 || pos + segLen > data.Length) break;
                    pos += segLen;
                    inScan = marker == 0xDA || (inScan && marker == 0xDC);
                    if (inScan) sawScan = true;
                }
                return data;
            }
            // PNG: trim strictly after IEND chunk
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                ReadOnlySpan<byte> iend = [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
                int idx = data.AsSpan().LastIndexOf(iend);
                if (idx > 0 && idx + 8 < data.Length)
                {
                    return data[..(idx + 8)];
                }
            }
            // WEBP: RIFF size header
            if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
                data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            {
                uint riffLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
                long end = (long)riffLen + 8;
                if (end >= 12 && end < data.Length)
                {
                    return data[..(int)end];
                }
            }
            return data;
        }

        private static bool IsStrictWebImagePrefix(ReadOnlySpan<byte> data) =>
            OcrFrameRuntimeBridge.IsValidWebRasterFrame(data);

        private static bool IsWebSafeImage(ReadOnlySpan<byte> data) => IsStrictWebImagePrefix(data);
    }
}
