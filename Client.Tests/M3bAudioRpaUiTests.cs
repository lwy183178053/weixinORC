using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Client.Services;
using Client.Services.WeChat4Db;
using Konata.Codec.Audio;
using Konata.Codec.Audio.Codecs;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed partial class M3bAudioRpaUiTests
{
    [Test]
    public void Bug01_VoicePlaybackService_PreparePlayableAudioBytes_SupportsSilkKonataWavMp3AmrAndRejectsShort()
    {
        // 1. < 12 bytes rejected
        Assert.That(VoicePlaybackService.PreparePlayableAudioBytes(new byte[11], out _), Is.Null);
        Assert.That(VoicePlaybackService.PreparePlayableAudioBytes(null, out _), Is.Null);

        // 2. SILK v3 (both \x02#!SILK_V3 and #!SILK_V3) -> decoded to audio/wav
        byte[] pcm = BuildSinePcm(24000, 1, 16, 120);
        byte[] tencentSilk = EncodeSilk(pcm, prependStx: true);
        byte[]? wavFromTencentSilk = VoicePlaybackService.PreparePlayableAudioBytes(tencentSilk, out string mimeTencent);
        Assert.That(wavFromTencentSilk, Is.Not.Null);
        Assert.That(mimeTencent, Is.EqualTo("audio/wav"));
        Assert.That(wavFromTencentSilk!.AsSpan(0, 4).SequenceEqual("RIFF"u8), Is.True);

        byte[] rawSilk = EncodeSilk(pcm, prependStx: false);
        byte[]? wavFromRawSilk = VoicePlaybackService.PreparePlayableAudioBytes(rawSilk, out string mimeRaw);
        Assert.That(wavFromRawSilk, Is.Not.Null);
        Assert.That(mimeRaw, Is.EqualTo("audio/wav"));

        // 3. Malformed 42-byte-header Konata WAV repaired -> audio/wav
        byte[] konata = new byte[42 + 40];
        "RIFF"u8.CopyTo(konata.AsSpan(0, 4));
        "WAVEfmt\0"u8.CopyTo(konata.AsSpan(8, 8));
        BinaryPrimitives.WriteInt16LittleEndian(konata.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(konata.AsSpan(24, 4), 24000);
        "data"u8.CopyTo(konata.AsSpan(34, 4));
        byte[]? repairedKonata = VoicePlaybackService.PreparePlayableAudioBytes(konata, out string mimeKonata);
        Assert.That(repairedKonata, Is.Not.Null);
        Assert.That(mimeKonata, Is.EqualTo("audio/wav"));
        Assert.That(repairedKonata![15], Is.EqualTo((byte)' '));

        // 4. Standard WAV -> audio/wav
        byte[] stdWav = WeChat4MediaDecoder.BuildStandardPcmWav(pcm, 24000, 1, 16);
        byte[]? preparedWav = VoicePlaybackService.PreparePlayableAudioBytes(stdWav, out string mimeStd);
        Assert.That(preparedWav, Is.Not.Null);
        Assert.That(mimeStd, Is.EqualTo("audio/wav"));

        // 5. MP3 (ID3) -> audio/mpeg
        byte[] mp3 = new byte[24];
        "ID3"u8.CopyTo(mp3);
        Assert.That(VoicePlaybackService.PreparePlayableAudioBytes(mp3, out string mimeMp3), Is.Not.Null);
        Assert.That(mimeMp3, Is.EqualTo("audio/mpeg"));

        // 6. AMR (#!AMR, < 44 bytes!) -> audio/amr (no <44 rejection!)
        byte[] amr = Encoding.ASCII.GetBytes("#!AMR\n1234567890");
        Assert.That(amr.Length, Is.LessThan(44));
        Assert.That(VoicePlaybackService.PreparePlayableAudioBytes(amr, out string mimeAmr), Is.Not.Null);
        Assert.That(mimeAmr, Is.EqualTo("audio/amr"));
    }

    [Test]
    public void Bug02_VirtualAudioVoiceService_TryParsePcmWav_HandlesValidFloatAndRejectsOverflowOrTruncated()
    {
        // 1. Valid 16-bit PCM WAV
        byte[] pcm16 = BuildSinePcm(24000, 1, 16, 50);
        byte[] validWav = WeChat4MediaDecoder.BuildStandardPcmWav(pcm16, 24000, 1, 16);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(validWav, out int sr, out short ch, out short bps, out byte[] parsedPcm), Is.True);
        Assert.That(sr, Is.EqualTo(24000));
        Assert.That(ch, Is.EqualTo(1));
        Assert.That(bps, Is.EqualTo(16));
        Assert.That(parsedPcm, Is.EqualTo(pcm16));

        // 2. Valid 32-bit IEEE float WAV -> converts cleanly to 16-bit PCM
        byte[] floatWav = BuildFloat32Wav(sampleRate: 16000, channels: 1, samples: [0.0f, 0.5f, -0.5f, 1.0f]);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(floatWav, out int fsr, out short fch, out short fbps, out byte[] floatPcm), Is.True);
        Assert.That(fsr, Is.EqualTo(16000));
        Assert.That(fch, Is.EqualTo(1));
        Assert.That(fbps, Is.EqualTo(16));
        Assert.That(floatPcm.Length, Is.EqualTo(8));

        // 3. Overflow JUNK chunk (0x7FFFFFFF and 0xFFFFFFFF) -> must return false cleanly without OOM/AOORE
        byte[] junkOverflow = BuildWavWithSingleCorruptChunk("JUNK", 0x7FFFFFFF);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(junkOverflow, out _, out _, out _, out _), Is.False);

        byte[] junkMaxUint = BuildWavWithSingleCorruptChunk("JUNK", 0xFFFFFFFF);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(junkMaxUint, out _, out _, out _, out _), Is.False);

        // 4. Overflow data chunk (0x7FFFFFFF and 0xFFFFFFFF) -> must return false cleanly without OOM
        byte[] dataOverflow = (byte[])validWav.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(dataOverflow.AsSpan(40, 4), 0x7FFFFFFF);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(dataOverflow, out _, out _, out _, out _), Is.False);

        byte[] dataMaxUint = (byte[])validWav.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(dataMaxUint.AsSpan(40, 4), 0xFFFFFFFF);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(dataMaxUint, out _, out _, out _, out _), Is.False);

        // 5. Truncated data chunk -> rejected
        byte[] truncated = validWav[..(validWav.Length - 10)];
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(truncated, out _, out _, out _, out _), Is.False);

        // 6. bitsPerSample == 0 -> rejected
        byte[] zeroBps = (byte[])validWav.Clone();
        BinaryPrimitives.WriteInt16LittleEndian(zeroBps.AsSpan(34, 2), 0);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(zeroBps, out _, out _, out _, out _), Is.False);
    }

    [Test]
    public void Bug25_VirtualAudioVoiceService_TryParsePcmWav_SupportsDataChunkBeforeFmtChunk()
    {
        // 1. Valid 76-byte RIFF/WAVE with "data" (32 bytes) BEFORE "fmt " (16 bytes, 16000Hz, 1ch, 16-bit)
        byte[] pcmPayload = new byte[32];
        for (int i = 0; i < pcmPayload.Length; i++)
        {
            pcmPayload[i] = (byte)(i + 1);
        }

        byte[] wav = BuildWavDataBeforeFmt(pcmPayload, sampleRate: 16000, channels: 1, bitsPerSample: 16);
        Assert.That(wav.Length, Is.EqualTo(76));

        bool ok = VirtualAudioVoiceService.TryParsePcmWav(wav, out int sr, out short ch, out short bps, out byte[] parsedPcm);
        Assert.That(ok, Is.True);
        Assert.That(sr, Is.EqualTo(16000));
        Assert.That(ch, Is.EqualTo(1));
        Assert.That(bps, Is.EqualTo(16));
        Assert.That(parsedPcm, Is.EqualTo(pcmPayload));

        // 2. Odd-sized "data" chunk (33 bytes + 1 RIFF pad byte) BEFORE "fmt " -> still aligns to "fmt " cleanly
        byte[] oddPayload = new byte[33];
        oddPayload.AsSpan().Fill(0x5A);
        byte[] oddWav = BuildWavDataBeforeFmt(oddPayload, sampleRate: 16000, channels: 1, bitsPerSample: 16);
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(oddWav, out int oddSr, out short oddCh, out short oddBps, out byte[] parsedOdd), Is.True);
        Assert.That(oddSr, Is.EqualTo(16000));
        Assert.That(oddCh, Is.EqualTo(1));
        Assert.That(oddBps, Is.EqualTo(16));
        Assert.That(parsedOdd, Is.EqualTo(oddPayload));

        // 3. "data" BEFORE truncated "fmt " -> still rejected cleanly
        byte[] truncatedFmt = wav[..^4];
        Assert.That(VirtualAudioVoiceService.TryParsePcmWav(truncatedFmt, out _, out _, out _, out _), Is.False);
    }

    [Test]
    public void Bug03_ShouldSendRecordedVoice_CancelsOnEscapeOrCancelToken()
    {
        int cancelCalls = 0;

        Assert.That(
            WeChatAutoReplyExecutor.ShouldSendRecordedVoice(isCancelRequested: true, isEscPressed: false, () => cancelCalls++),
            Is.False);
        Assert.That(cancelCalls, Is.EqualTo(1));

        Assert.That(
            WeChatAutoReplyExecutor.ShouldSendRecordedVoice(isCancelRequested: false, isEscPressed: true, () => cancelCalls++),
            Is.False);
        Assert.That(cancelCalls, Is.EqualTo(2));

        Assert.That(
            WeChatAutoReplyExecutor.ShouldSendRecordedVoice(isCancelRequested: false, isEscPressed: false, () => cancelCalls++),
            Is.True);
        Assert.That(cancelCalls, Is.EqualTo(2));
    }

    [Test]
    public async Task Bug04_ClipboardBackupScope_RestoresOnceWhenTouchedAndIgnoresDisabled()
    {
        string currentClipboard = "user-original";
        int setCount = 0;

        // 1. Touched -> RestoreAsync restores once, subsequent Dispose does not double-restore
        using (var scope = new OcrRpaHelper.ClipboardBackupScope(
            shouldRestore: true,
            getClipboardText: () => currentClipboard,
            setClipboardText: val =>
            {
                setCount++;
                currentClipboard = val;
                return true;
            }))
        {
            currentClipboard = "rpa-overwritten";
            scope.MarkTouched();
            await scope.RestoreAsync(delayMs: 0);
            Assert.That(currentClipboard, Is.EqualTo("user-original"));
            Assert.That(setCount, Is.EqualTo(1));
        }
        Assert.That(setCount, Is.EqualTo(1));

        // 2. Untouched -> neither RestoreAsync nor Dispose touches clipboard
        currentClipboard = "untouched-value";
        setCount = 0;
        using (var untouchedScope = new OcrRpaHelper.ClipboardBackupScope(
            shouldRestore: true,
            getClipboardText: () => currentClipboard,
            setClipboardText: _ => { setCount++; return true; }))
        {
            await untouchedScope.RestoreAsync(delayMs: 0);
        }
        Assert.That(setCount, Is.EqualTo(0));

        // 3. shouldRestore == false -> never reads or writes clipboard
        int getCount = 0;
        using (var disabledScope = new OcrRpaHelper.ClipboardBackupScope(
            shouldRestore: false,
            getClipboardText: () => { getCount++; return "x"; },
            setClipboardText: _ => { setCount++; return true; }))
        {
            disabledScope.MarkTouched();
            await disabledScope.RestoreAsync(delayMs: 0);
        }
        Assert.That(getCount, Is.EqualTo(0));
        Assert.That(setCount, Is.EqualTo(0));
    }

    [Test]
    public void Bug05_RapidOcrEngine_DoubleDisposeAndRecognizeAfterDispose_ThrowsObjectDisposedCleanly()
    {
        var engine = new RapidOcrEngine();
        engine.Dispose();
        engine.Dispose(); // idempotent

        using var bmp = new Windows.Graphics.Imaging.SoftwareBitmap(
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 16, 16);
        Assert.ThrowsAsync<ObjectDisposedException>(async () => await engine.RecognizeAsync(bmp));
        Assert.ThrowsAsync<ObjectDisposedException>(async () => await engine.RecognizeTightTitleAsync(bmp));
    }

    [Test]
    public async Task Bug06_WeChatFriendAutoAccept_PeriodicLoop_SurvivesTransientExceptions()
    {
        int ticks = 0;
        var errors = new List<string>();
        using var cts = new CancellationTokenSource();

        await WeChatFriendAutoAcceptService.RunPeriodicTickLoopAsync(
            TimeSpan.FromMilliseconds(10),
            _ =>
            {
                ticks++;
                if (ticks <= 2)
                {
                    throw new InvalidOperationException($"err-{ticks}");
                }
                if (ticks >= 4)
                {
                    cts.Cancel();
                }
                return Task.FromResult(true);
            },
            cts.Token,
            ex => errors.Add(ex.Message));

        Assert.That(ticks, Is.EqualTo(4));
        Assert.That(errors, Is.EqualTo((string[])["err-1", "err-2"]));
    }

    [Test]
    public void Bug07_UiDialogsAndOrgAuth_DoNotUseDisposedCtsTokenOrIsCancellationRequested()
    {
        // Verify value-type CancellationToken struct survives cts.Dispose() without throwing
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        cts.Cancel();
        cts.Dispose();
        Assert.That(token.IsCancellationRequested, Is.True);

        string repoRoot = FindRepoRoot();
        string[] files =
        [
            Path.Combine(repoRoot, "Client", "Dialogs", "ImportWeChatFriendsDialog.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Dialogs", "ImportWeChatGroupsDialog.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Dialogs", "ImportWeComContactsDialog.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Dialogs", "ImportWeComGroupsDialog.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "OrgAuthPage.xaml.cs")
        ];

        foreach (string file in files)
        {
            string src = File.ReadAllText(file);
            Assert.That(src, Does.Not.Contain("cts.IsCancellationRequested"), $"Disposed cts read found in {file}");
        }
    }

    [Test]
    public void Bug08_UiAsyncVoidHandlers_HaveCatchGuards()
    {
        string repoRoot = FindRepoRoot();
        string[] files =
        [
            Path.Combine(repoRoot, "Client", "Controls", "WeChatMessageContentView.cs"),
            Path.Combine(repoRoot, "Client", "Dialogs", "SettingsDialog.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "ConnectorBridgePage.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "CustomersPage.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "GroupsPage.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "WeComContactsPage.xaml.cs"),
            Path.Combine(repoRoot, "Client", "Pages", "WeComGroupsPage.xaml.cs")
        ];

        foreach (string file in files)
        {
            string src = File.ReadAllText(file);
            foreach (Match m in AsyncVoidHeaderRegex().Matches(src))
            {
                int lineStart = m.Index;
                int openBrace = src.IndexOf('{', lineStart);
                int lambdaArrow = src.IndexOf("=>", lineStart, StringComparison.Ordinal);
                if (lambdaArrow > 0 && (openBrace < 0 || lambdaArrow < openBrace))
                {
                    int nextLineEnd = src.IndexOf('\n', lambdaArrow);
                    string tail = nextLineEnd > lambdaArrow ? src[lambdaArrow..nextLineEnd] : src[lambdaArrow..];
                    Assert.Fail($"Expression-bodied async void without try/catch in {Path.GetFileName(file)}: {tail.Trim()}");
                }
                Assert.That(openBrace, Is.GreaterThan(0), $"Missing body brace in {Path.GetFileName(file)}");
                string body = ExtractBraceBlock(src, openBrace);
                Assert.That(body, Does.Contain("catch"), $"async void handler missing catch in {Path.GetFileName(file)} near index {lineStart}");
            }
        }
    }

    // ---- Helpers ----

    [GeneratedRegex(@"async\s+void\s+\w+\s*\(")]
    private static partial Regex AsyncVoidHeaderRegex();

    private static string ExtractBraceBlock(string src, int openBraceIndex)
    {
        int depth = 0;
        for (int i = openBraceIndex; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return src[openBraceIndex..(i + 1)];
                }
            }
        }
        return src[openBraceIndex..];
    }

    private static byte[] BuildSinePcm(int sampleRate, int channels, int bitsPerSample, int durationMs)
    {
        int samples = sampleRate * durationMs / 1000;
        byte[] pcm = new byte[samples * channels * (bitsPerSample / 8)];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(Math.Sin(2 * Math.PI * 440.0 * i / sampleRate) * 8000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
        }
        return pcm;
    }

    private static byte[] EncodeSilk(byte[] pcm, bool prependStx)
    {
        using var pcmStream = new MemoryStream(pcm, writable: false);
        using var silkStream = new MemoryStream();
        using var pipeline = new AudioPipeline
        {
            pcmStream,
            new SilkV3Codec.Encoder(),
            silkStream
        };
        bool ok = pipeline.Start().GetAwaiter().GetResult();
        Assert.That(ok, Is.True, "SilkV3Codec.Encoder failed");
        byte[] raw = silkStream.ToArray();
        if (prependStx && raw.AsSpan().StartsWith("#!SILK_V3"u8))
        {
            return [0x02, .. raw];
        }
        return raw;
    }

    private static byte[] BuildFloat32Wav(int sampleRate, short channels, float[] samples)
    {
        int dataBytes = samples.Length * 4;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 3); // IEEE float
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * 4));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 32);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(wav.AsSpan(44 + i * 4, 4), samples[i]);
        }
        return wav;
    }

    private static byte[] BuildWavWithSingleCorruptChunk(string chunkId, uint chunkSize)
    {
        byte[] wav = new byte[48];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 40);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        Encoding.ASCII.GetBytes(chunkId, wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), chunkSize);
        return wav;
    }

    private static byte[] BuildWavDataBeforeFmt(byte[] pcmPayload, int sampleRate, short channels, short bitsPerSample)
    {
        int pad = pcmPayload.Length & 1;
        int dataChunkTotal = 8 + pcmPayload.Length + pad;
        int fmtChunkTotal = 24;
        byte[] wav = new byte[12 + dataChunkTotal + fmtChunkTotal];

        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), wav.Length - 8);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));

        // "data" chunk first
        "data"u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), pcmPayload.Length);
        pcmPayload.CopyTo(wav.AsSpan(20));

        // "fmt " chunk second
        int fmtOffset = 12 + dataChunkTotal;
        "fmt "u8.CopyTo(wav.AsSpan(fmtOffset, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(fmtOffset + 4, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(fmtOffset + 8, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(fmtOffset + 10, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(fmtOffset + 12, 4), sampleRate);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(fmtOffset + 16, 4), sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(fmtOffset + 20, 2), blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(fmtOffset + 22, 2), bitsPerSample);
        return wav;
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Client", "Client.csproj")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate weixinORC repository root.");
    }
}
