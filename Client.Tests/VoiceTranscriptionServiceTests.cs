using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Konata.Codec.Audio;
using Konata.Codec.Audio.Codecs;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed class VoiceTranscriptionServiceTests
{
    private string _tempRoot = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(TestContext.CurrentContext.WorkDirectory, "stt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Test]
    public void TryCanonicalizePcmWav_ValidStandardAndWrappedWavs_Produces44ByteCanonicalWav()
    {
        byte[] pcm = BuildSinePcm(sampleRate: 24000, channels: 1, bitsPerSample: 16, durationMs: 250);
        byte[] standard = WeChat4MediaDecoder.BuildStandardPcmWav(pcm, sampleRate: 24000, channels: 1, bitsPerSample: 16);

        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(standard, out byte[] canonicalStd, out string errStd), Is.True, errStd);
        Assert.That(canonicalStd, Is.EqualTo(standard));

        // 1. Leading odd-length JUNK chunk + extended 18-byte fmt + trailing LIST/INFO chunk
        byte[] wrapped = BuildCustomWav(
            pcm,
            sampleRate: 24000,
            channels: 1,
            bitsPerSample: 16,
            audioFormat: 1,
            leadingJunk: [1, 2, 3, 4, 5],
            extraFmtBytes: [0, 0],
            trailingList: Encoding.ASCII.GetBytes("INFOINAM\x04\x00\x00\x00test"),
            dataBeforeFmt: false);

        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(wrapped, out byte[] canonicalWrapped, out string errWrapped), Is.True, errWrapped);
        Assert.That(canonicalWrapped, Is.EqualTo(standard));

        // 2. Leading even-length JUNK + data chunk placed BEFORE fmt chunk
        byte[] reordered = BuildCustomWav(
            pcm,
            sampleRate: 24000,
            channels: 1,
            bitsPerSample: 16,
            audioFormat: 1,
            leadingJunk: [10, 20, 30, 40],
            extraFmtBytes: [],
            trailingList: [],
            dataBeforeFmt: true);

        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(reordered, out byte[] canonicalReordered, out string errReordered), Is.True, errReordered);
        Assert.That(canonicalReordered, Is.EqualTo(standard));
    }

    [Test]
    public void KonataMalformedWav_Repair_Handles43And44PlusByteBuffers()
    {
        // 42-byte broken Konata header + 100 bytes PCM (total 142 bytes)
        byte[] pcm = BuildSinePcm(sampleRate: 24000, channels: 1, bitsPerSample: 16, durationMs: 50);
        byte[] konata = BuildMalformedKonataWav(pcm, sampleRate: 24000, channels: 1);

        byte[] repaired = WeChat4MediaDecoder.RepairMalformedKonataWav(konata);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(repaired, out byte[] canonical, out string err), Is.True, err);
        Assert.That(canonical.Length, Is.EqualTo(44 + pcm.Length));

        // 43-byte malformed Konata WAV (1 byte PCM < blockAlign=2) must NOT bypass DecodeSilkToWav (>=44 off-by-one)
        byte[] konata43 = BuildMalformedKonataWav([0x42], sampleRate: 24000, channels: 1);
        Assert.That(konata43.Length, Is.EqualTo(43));
        byte[]? decoded43 = WeChat4MediaDecoder.DecodeSilkToWav(konata43);
        Assert.That(decoded43, Is.Not.Null);
        Assert.That(decoded43![15], Is.EqualTo((byte)' ')); // Repaired fmt  header
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(decoded43, out _, out _), Is.False); // 1 byte < blockAlign(2)
    }

    [Test]
    public void TryCanonicalizePcmWav_RejectsInvalidAndOverflowFormats()
    {
        byte[] pcm = BuildSinePcm(sampleRate: 16000, channels: 1, bitsPerSample: 16, durationMs: 100);

        // Too short
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(new byte[20], out _, out _), Is.False);

        // Non-RIFF
        byte[] badMagic = WeChat4MediaDecoder.BuildStandardPcmWav(pcm, 16000, 1, 16);
        badMagic[0] = (byte)'X';
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(badMagic, out _, out _), Is.False);

        // IEEE Float (audioFormat = 3)
        byte[] ieeeFloat = BuildCustomWav(pcm, 16000, 1, 32, audioFormat: 3, [], [], [], dataBeforeFmt: false);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(ieeeFloat, out _, out string floatErr), Is.False);
        Assert.That(floatErr, Does.Contain("PCM"));

        // 24-bit PCM
        byte[] pcm24 = new byte[240];
        byte[] wav24 = BuildCustomWav(pcm24, 16000, 1, 24, audioFormat: 1, [], [], [], dataBeforeFmt: false);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(wav24, out _, out _), Is.False);

        // >2 channels and 0 channels
        byte[] ch6 = BuildCustomWav(pcm, 16000, 6, 16, audioFormat: 1, [], [], [], dataBeforeFmt: false);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(ch6, out _, out _), Is.False);
        byte[] ch0 = BuildCustomWav(pcm, 16000, 0, 16, audioFormat: 1, [], [], [], dataBeforeFmt: false);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(ch0, out _, out _), Is.False);

        // sampleRate == 0
        byte[] sr0 = BuildCustomWav(pcm, 0, 1, 16, audioFormat: 1, [], [], [], dataBeforeFmt: false);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(sr0, out _, out _), Is.False);

        // Empty data
        byte[] emptyData = WeChat4MediaDecoder.BuildStandardPcmWav([], 16000, 1, 16);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(emptyData, out _, out _), Is.False);

        // fmt chunk < 16 bytes
        byte[] shortFmt = BuildRawChunkWav([("fmt "u8.ToArray(), new byte[12]), ("data"u8.ToArray(), pcm)]);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(shortFmt, out _, out _), Is.False);

        // Truncated data chunk
        byte[] truncated = WeChat4MediaDecoder.BuildStandardPcmWav(pcm, 16000, 1, 16);
        Array.Resize(ref truncated, truncated.Length - 20);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(truncated, out _, out _), Is.False);

        // 0xFFFFFFFF chunkSize overflow
        byte[] overflow = WeChat4MediaDecoder.BuildStandardPcmWav(pcm, 16000, 1, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(40, 4), 0xFFFFFFFFu);
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(overflow, out _, out _), Is.False);
    }

    [Test]
    public void SanitizePowerShellStderr_StripsClixmlAndScriptSourceNoise()
    {
        const string clixml =
            "#< CLIXML\r\n" +
            "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
            "<S S=\"Error\">Audio format invalid_x000D__x000A_</S>" +
            "<S S=\"Error\">At line:1 char:5_x000D__x000A_</S>" +
            "<S S=\"Error\">+ $engine.SetInputToWaveStream($fs)_x000D__x000A_</S>" +
            "<S S=\"Error\">所在位置 行:1 字符: 5_x000D__x000A_</S>" +
            "<S S=\"Verbose\">Should be ignored</S>" +
            "</Objs>";

        string sanitized = VoiceTranscriptionService.SanitizePowerShellStderr(clixml);
        Assert.That(sanitized, Is.EqualTo("Audio format invalid"));
        Assert.That(sanitized, Does.Not.Contain("CLIXML"));
        Assert.That(sanitized, Does.Not.Contain("<Objs"));
        Assert.That(sanitized, Does.Not.Contain("_x000D_"));
        Assert.That(sanitized, Does.Not.Contain("At line:"));
    }

    [Test]
    public void MergeAndExtractTranscript_PreservesPrefixWithoutDuplication()
    {
        string first = VoiceTranscriptionService.MergeTranscriptIntoContent("🎤 [语音 3\"]", "你好，请问在吗");
        Assert.That(first, Is.EqualTo("🎤 [语音 3\"]\n你好，请问在吗"));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript(first), Is.True);
        Assert.That(VoiceTranscriptionService.TryExtractTranscript(first), Is.EqualTo("你好，请问在吗"));

        string second = VoiceTranscriptionService.MergeTranscriptIntoContent(first, "  已经更新的文字\r\n第二行  ");
        Assert.That(second, Is.EqualTo("🎤 [语音 3\"]\n已经更新的文字\n第二行"));
        Assert.That(VoiceTranscriptionService.TryExtractTranscript(second), Is.EqualTo("已经更新的文字\n第二行"));

        string secLabel = VoiceTranscriptionService.MergeTranscriptIntoContent("🎤 [语音 12秒]", "测试内容");
        Assert.That(secLabel, Is.EqualTo("🎤 [语音 12秒]\n测试内容"));

        string plainLabel = VoiceTranscriptionService.MergeTranscriptIntoContent("[语音]", "测试");
        Assert.That(plainLabel, Is.EqualTo("[语音]\n测试"));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript("🎤 [语音 3\"]"), Is.False);
    }

    [Test]
    public async Task TranscribeAudioBytesAsync_RealWindowsOfflineSapi_CoversSingleMultiWrappedSilkSilenceAndCancel()
    {
        if (!HasInstalledWindowsRecognizer())
        {
            Assert.Ignore("No Windows SpeechRecognitionEngine recognizer installed on this host.");
        }

        // 1. Single-utterance real Chinese speech WAV via Windows SpeechSynthesizer
        byte[] speech1 = SynthesizeChineseSpeechWav("你好世界测试语音识别");
        var res1 = await VoiceTranscriptionService.TranscribeAudioBytesAsync(speech1);
        Assert.That(res1.Success, Is.True, res1.ErrorMessage);
        Assert.That(res1.IsCancelled, Is.False);
        Assert.That(res1.Text, Is.Not.Empty);

        // 2. Multi-utterance WAV (2 utterances separated by 1.2s silence)
        byte[] speech2 = SynthesizeChineseSpeechWav("今天天气真好");
        byte[] multiUtterance = JoinWavsWithSilence(speech1, speech2, silenceMs: 1200);
        var resMulti = await VoiceTranscriptionService.TranscribeAudioBytesAsync(multiUtterance);
        Assert.That(resMulti.Success, Is.True, resMulti.ErrorMessage);
        Assert.That(resMulti.Text, Is.Not.Empty);

        // 3. Wrapped WAV with leading odd JUNK + trailing LIST/INFO chunk
        byte[] pcm1 = ExtractPcmPayload(speech1, out int sr, out short ch, out short bps);
        byte[] wrapped = BuildCustomWav(
            pcm1,
            (uint)sr,
            (ushort)ch,
            (ushort)bps,
            audioFormat: 1,
            leadingJunk: [1, 2, 3, 4, 5, 6, 7],
            extraFmtBytes: [0, 0],
            trailingList: Encoding.ASCII.GetBytes("INFOICMT\x04\x00\x00\x00note"),
            dataBeforeFmt: false);
        var resWrapped = await VoiceTranscriptionService.TranscribeAudioBytesAsync(wrapped);
        Assert.That(resWrapped.Success, Is.True, resWrapped.ErrorMessage);
        Assert.That(resWrapped.Text, Is.Not.Empty);

        // 4. SILK v3 round-trip via Konata.Codec SilkV3Codec.Encoder
        byte[] pcm24k = ExtractPcmPayload(SynthesizeChineseSpeechWav("测试企业微信语音转文字", sampleRate: 24000), out _, out _, out _);
        byte[] silkBytes = EncodePcmToTencentSilk(pcm24k);
        var resSilk = await VoiceTranscriptionService.TranscribeAudioBytesAsync(silkBytes);
        Assert.That(resSilk.Success, Is.True, resSilk.ErrorMessage);
        Assert.That(resSilk.Text, Is.Not.Empty);

        // 5. Pure silence WAV fails cleanly without CLIXML leakage
        byte[] silence = WeChat4MediaDecoder.BuildStandardPcmWav(new byte[24000 * 2], 24000, 1, 16);
        var resSilence = await VoiceTranscriptionService.TranscribeAudioBytesAsync(silence);
        Assert.That(resSilence.Success, Is.False);
        Assert.That(resSilence.IsCancelled, Is.False);
        Assert.That(resSilence.ErrorMessage, Does.Not.Contain("CLIXML"));
        Assert.That(resSilence.ErrorMessage, Does.Not.Contain("<Objs"));

        // 6. Mid-flight CancellationToken cancellation cleans up temp WAV and powershell.exe
        string sttDir = VoiceTranscriptionService.GetTempSttDirectory();
        if (Directory.Exists(sttDir))
        {
            foreach (string leftover in Directory.GetFiles(sttDir, "wx_stt_*.wav"))
            {
                try { File.Delete(leftover); } catch { }
            }
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var sw = Stopwatch.StartNew();
        var resCancel = await VoiceTranscriptionService.TranscribeAudioBytesAsync(multiUtterance, cts.Token);
        sw.Stop();

        Assert.That(resCancel.Success, Is.False);
        Assert.That(resCancel.IsCancelled, Is.True);
        Assert.That(resCancel.ErrorMessage, Is.EqualTo("已取消语音转文字。"));
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));

        // Verify zero temp WAVs and zero orphaned child powershell.exe processes belonging to this test process
        await Task.Delay(250);
        string[] remainingTempFiles = Directory.Exists(sttDir) ? Directory.GetFiles(sttDir, "wx_stt_*.wav") : [];
        Assert.That(remainingTempFiles, Is.Empty, "Temp WAV files leaked after cancellation.");
        string childPsCountText = RunPowerShellStdout(
            $"@(Get-CimInstance Win32_Process -Filter \"Name='powershell.exe' AND ParentProcessId={Environment.ProcessId}\" | Where-Object {{ $_.ProcessId -ne $PID }}).Count");
        Assert.That(int.TryParse(childPsCountText.Trim(), out int childPsCount), Is.True);
        Assert.That(childPsCount, Is.EqualTo(0), "Orphaned child powershell.exe process remained after cancellation.");
    }

    [Test]
    public async Task TranscribeVoiceBubbleCoreAsync_EnforcesConcurrencyGuardAndCatchesPersistenceError()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bubble = new ChatBubbleItem
        {
            Id = 42,
            AudioUrl = "local://media/audio/dummy.wav",
            Content = "🎤 [语音 4\"]"
        };

        Task<string> firstCall = ChatPageSharedHelper.TranscribeVoiceBubbleCoreAsync(
            bubble,
            async merged =>
            {
                await Task.Yield();
                throw new InvalidOperationException("disk full");
            },
            async (_, _) =>
            {
                await gate.Task;
                return new VoiceTranscriptionResult
                {
                    Success = true,
                    Text = "测试并发控制",
                    EngineLabel = "本机离线识别"
                };
            });

        // Second concurrent click on the same bubble must return immediately without spawning a 2nd transcriber
        string secondResult = await ChatPageSharedHelper.TranscribeVoiceBubbleCoreAsync(
            bubble,
            null,
            (_, _) => Task.FromResult(new VoiceTranscriptionResult { Success = true, Text = "should not run" }));
        Assert.That(secondResult, Is.EqualTo("该条语音正在转文字中，请稍候..."));

        gate.SetResult(true);
        string firstResult = await firstCall;
        Assert.That(bubble.Content, Is.EqualTo("🎤 [语音 4\"]\n测试并发控制"));
        Assert.That(firstResult, Does.Contain("已识别文字，但本地持久化保存失败：disk full"));
    }

    [Test]
    public void LocalWorkbenchStore_UpdateGroupMessageContentPreservesSender_AndWeComTranscriptsRoundTrip()
    {
        using var store = new LocalWorkbenchStore(_tempRoot);

        var grpRes = store.SyncWeChatGroups(
            [
                new WeChatSyncGroupPayload
                {
                    OwnerWxid = "wxid_owner",
                    GroupKey = "12345@chatroom",
                    GroupName = "测试群"
                }
            ],
            "wxid_owner");
        long groupId = grpRes.Items[0].Id;

        store.SyncGroupMessages(
            groupId,
            [
                new WeChatSyncMessagePayload
                {
                    ExternalId = "wx4:s:1001",
                    SenderName = "张三",
                    Direction = "outgoing",
                    Content = "🎤 [语音 6\"]",
                    AudioUrl = "local://media/audio/abc.wav",
                    SentAt = "2026-12-01T00:00:00Z"
                }
            ]);

        var listBefore = store.ListGroupMessages(groupId);
        Assert.That(listBefore.Items, Has.Count.EqualTo(1));
        long msgId = listBefore.Items[0].Id;

        var updated = store.UpdateGroupMessageContent(groupId, msgId, "🎤 [语音 6\"]\n群语音转写结果");
        Assert.That(updated, Is.Not.Null);
        Assert.That(updated!.Content, Is.EqualTo("🎤 [语音 6\"]\n群语音转写结果"));
        Assert.That(updated.SenderName, Is.EqualTo("张三"));
        Assert.That(updated.Direction, Is.EqualTo("outgoing"));
        Assert.That(updated.AudioUrl, Is.EqualTo("local://media/audio/abc.wav"));

        // WeCom voice transcript persistence round-trip + overwrite
        store.SaveWeComVoiceTranscript("corp_acct_1", "conv_single_u1", 9001, "🎤 [语音]\n第一版");
        store.SaveWeComVoiceTranscript("corp_acct_1", "conv_single_u1", 9001, "🎤 [语音]\n第二版");
        store.SaveWeComVoiceTranscript("corp_acct_1", "conv_single_u1", 9002, "🎤 [语音]\n另一条");

        var loaded = store.LoadWeComVoiceTranscripts("corp_acct_1", "conv_single_u1");
        Assert.That(loaded, Has.Count.EqualTo(2));
        Assert.That(loaded[9001], Is.EqualTo("🎤 [语音]\n第二版"));
        Assert.That(loaded[9002], Is.EqualTo("🎤 [语音]\n另一条"));

        // Customer message content-only update preserves direction & audio_url
        var custRes = store.SyncWeChatCustomers(
            [
                new WeChatSyncCustomerPayload
                {
                    OwnerWxid = "wxid_owner",
                    NativeId = "wxid_cust_1",
                    WechatName = "客户A"
                }
            ],
            "wxid_owner");
        long custId = custRes.Items[0].Id;
        store.SyncCustomerMessages(
            custId,
            [
                new WeChatSyncMessagePayload
                {
                    ExternalId = "wx4:s:2001",
                    Direction = "incoming",
                    Content = "🎤 [语音 2\"]",
                    AudioUrl = "local://media/audio/cust.wav",
                    SentAt = "2026-12-01T00:00:00Z"
                }
            ]);
        var cMsgs = store.ListCustomerMessages(custId);
        Assert.That(cMsgs.Items, Has.Count.EqualTo(1));
        var updatedCust = store.UpdateCustomerMessageContent(custId, cMsgs.Items[0].Id, "🎤 [语音 2\"]\n客户语音内容");
        Assert.That(updatedCust, Is.Not.Null);
        Assert.That(updatedCust!.Content, Is.EqualTo("🎤 [语音 2\"]\n客户语音内容"));
        Assert.That(updatedCust.Direction, Is.EqualTo("incoming"));
        Assert.That(updatedCust.AudioUrl, Is.EqualTo("local://media/audio/cust.wav"));
    }

    [Test]
    public async Task TranscribeAudioBytesAsync_ShortPreCancelledAndUnsupportedFormats_ReturnsCleanErrors()
    {
        var shortRes = await VoiceTranscriptionService.TranscribeAudioBytesAsync([1, 2, 3]);
        Assert.That(shortRes.Success, Is.False);
        Assert.That(shortRes.IsCancelled, Is.False);
        Assert.That(shortRes.ErrorMessage, Is.Not.Empty);

        using var preCancelled = new CancellationTokenSource();
        await preCancelled.CancelAsync();
        var cancelRes = await VoiceTranscriptionService.TranscribeAudioBytesAsync(new byte[64], preCancelled.Token);
        Assert.That(cancelRes.Success, Is.False);
        Assert.That(cancelRes.IsCancelled, Is.True);
        Assert.That(cancelRes.ErrorMessage, Is.EqualTo("已取消语音转文字。"));

        byte[] unknownBlob = Encoding.ASCII.GetBytes("UNSUPPORTED_ENCRYPTED_AUDIO_BLOB_123456");
        var unsupportedRes = await VoiceTranscriptionService.TranscribeAudioBytesAsync(unknownBlob);
        Assert.That(unsupportedRes.Success, Is.False);
        Assert.That(unsupportedRes.IsCancelled, Is.False);
        Assert.That(unsupportedRes.ErrorMessage, Does.Not.Contain("CLIXML"));
    }

    // ---- Test Helpers ----

    private static bool HasInstalledWindowsRecognizer()
    {
        string result = RunPowerShellStdout(
            "Add-Type -AssemblyName System.Speech; [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers().Count");
        return int.TryParse(result.Trim(), out int count) && count > 0;
    }

    private byte[] SynthesizeChineseSpeechWav(string text, int sampleRate = 16000)
    {
        string outPath = Path.Combine(_tempRoot, $"tts_{Guid.NewGuid():N}.wav");
        string escapedPath = outPath.Replace("'", "''");
        string escapedText = text.Replace("'", "''");
        string script =
            $"Add-Type -AssemblyName System.Speech; " +
            $"$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
            $"$v = $s.GetInstalledVoices() | Where-Object {{ $_.VoiceInfo.Culture.Name -like 'zh*' }} | Select-Object -First 1; " +
            $"if ($null -ne $v) {{ $s.SelectVoice($v.VoiceInfo.Name) }}; " +
            $"$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo({sampleRate}, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono); " +
            $"$s.SetOutputToWaveFile('{escapedPath}', $fmt); " +
            $"$s.Speak('{escapedText}'); " +
            $"$s.SetOutputToNull(); $s.Dispose()";

        RunPowerShellStdout(script);
        return File.ReadAllBytes(outPath);
    }

    private static string RunPowerShellStdout(string script)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        })!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(20000);
        if (proc.ExitCode != 0)
        {
            Assert.Fail($"PowerShell helper failed (exit {proc.ExitCode}): {stderr}");
        }
        return stdout;
    }

    private static byte[] EncodePcmToTencentSilk(byte[] pcm24k16BitMono)
    {
        using var input = new MemoryStream(pcm24k16BitMono, writable: false);
        using var output = new MemoryStream();
        using var pipeline = new AudioPipeline
        {
            input,
            new SilkV3Codec.Encoder(),
            output
        };
        bool ok = pipeline.Start().GetAwaiter().GetResult();
        Assert.That(ok, Is.True, "SilkV3Codec.Encoder failed");
        byte[] encoded = output.ToArray();
        if (encoded.AsSpan().StartsWith("#!SILK_V3"u8))
        {
            return [0x02, .. encoded];
        }
        return encoded;
    }

    private static byte[] BuildSinePcm(int sampleRate, short channels, short bitsPerSample, int durationMs)
    {
        int totalFrames = (sampleRate * durationMs) / 1000;
        int blockAlign = channels * (bitsPerSample / 8);
        byte[] pcm = new byte[totalFrames * blockAlign];
        for (int i = 0; i < totalFrames; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 8000.0);
            for (int c = 0; c < channels; c++)
            {
                int pos = (i * blockAlign) + (c * 2);
                if (bitsPerSample == 16)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(pos, 2), sample);
                }
            }
        }
        return pcm;
    }

    private static byte[] ExtractPcmPayload(byte[] wav, out int sampleRate, out short channels, out short bitsPerSample)
    {
        Assert.That(VoiceTranscriptionService.TryCanonicalizePcmWav(wav, out byte[] canonical, out string err), Is.True, err);
        channels = BinaryPrimitives.ReadInt16LittleEndian(canonical.AsSpan(22, 2));
        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(canonical.AsSpan(24, 4));
        bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(canonical.AsSpan(34, 2));
        return canonical[44..];
    }

    private static byte[] JoinWavsWithSilence(byte[] wav1, byte[] wav2, int silenceMs)
    {
        byte[] pcm1 = ExtractPcmPayload(wav1, out int sr1, out short ch1, out short bps1);
        byte[] pcm2 = ExtractPcmPayload(wav2, out int sr2, out short ch2, out short bps2);
        Assert.That(sr2, Is.EqualTo(sr1));
        Assert.That(ch2, Is.EqualTo(ch1));
        Assert.That(bps2, Is.EqualTo(bps1));

        int silenceBytes = (sr1 * ch1 * (bps1 / 8) * silenceMs) / 1000;
        byte[] joinedPcm = new byte[pcm1.Length + silenceBytes + pcm2.Length];
        Buffer.BlockCopy(pcm1, 0, joinedPcm, 0, pcm1.Length);
        Buffer.BlockCopy(pcm2, 0, joinedPcm, pcm1.Length + silenceBytes, pcm2.Length);
        return WeChat4MediaDecoder.BuildStandardPcmWav(joinedPcm, sr1, ch1, bps1);
    }

    private static byte[] BuildMalformedKonataWav(byte[] pcm, int sampleRate, short channels)
    {
        byte[] buf = new byte[42 + pcm.Length];
        "RIFF"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 34 + pcm.Length);
        "WAVE"u8.CopyTo(buf.AsSpan(8, 4));
        buf[12] = (byte)'f'; buf[13] = (byte)'m'; buf[14] = (byte)'t'; buf[15] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(32, 2), (short)(channels * 2));
        "data"u8.CopyTo(buf.AsSpan(34, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(38, 4), pcm.Length);
        pcm.CopyTo(buf.AsSpan(42));
        return buf;
    }

    private static byte[] BuildCustomWav(
        byte[] pcm,
        uint sampleRate,
        ushort channels,
        ushort bitsPerSample,
        ushort audioFormat,
        byte[] leadingJunk,
        byte[] extraFmtBytes,
        byte[] trailingList,
        bool dataBeforeFmt)
    {
        byte[] fmtPayload = new byte[16 + extraFmtBytes.Length];
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint byteRate = sampleRate * blockAlign;
        BinaryPrimitives.WriteUInt16LittleEndian(fmtPayload.AsSpan(0, 2), audioFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(fmtPayload.AsSpan(2, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(8, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(fmtPayload.AsSpan(12, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmtPayload.AsSpan(14, 2), bitsPerSample);
        extraFmtBytes.CopyTo(fmtPayload.AsSpan(16));

        var chunks = new List<(byte[] Id, byte[] Payload)>();
        if (leadingJunk.Length > 0) chunks.Add(("JUNK"u8.ToArray(), leadingJunk));
        if (dataBeforeFmt)
        {
            chunks.Add(("data"u8.ToArray(), pcm));
            chunks.Add(("fmt "u8.ToArray(), fmtPayload));
        }
        else
        {
            chunks.Add(("fmt "u8.ToArray(), fmtPayload));
            chunks.Add(("data"u8.ToArray(), pcm));
        }
        if (trailingList.Length > 0) chunks.Add(("LIST"u8.ToArray(), trailingList));
        return BuildRawChunkWav(chunks);
    }

    private static byte[] BuildRawChunkWav(List<(byte[] Id, byte[] Payload)> chunks)
    {
        using var body = new MemoryStream();
        body.Write("WAVE"u8);
        Span<byte> sizeBuf = stackalloc byte[4];
        foreach (var (id, payload) in chunks)
        {
            body.Write(id, 0, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, (uint)payload.Length);
            body.Write(sizeBuf);
            body.Write(payload, 0, payload.Length);
            if ((payload.Length & 1) == 1)
            {
                body.WriteByte(0);
            }
        }

        byte[] bodyBytes = body.ToArray();
        byte[] wav = new byte[8 + bodyBytes.Length];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)bodyBytes.Length);
        bodyBytes.CopyTo(wav.AsSpan(8));
        return wav;
    }
}
