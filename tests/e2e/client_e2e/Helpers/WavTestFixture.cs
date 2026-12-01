using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Konata.Codec.Audio;
using Konata.Codec.Audio.Codecs;
using NUnit.Framework;

namespace ClientE2E.Tests.Helpers;

public static class WavTestFixture
{
    private static readonly object SpeechLock = new();
    private static byte[]? _cachedChineseSpeechWav;

    public static byte[] GetOrGenerateChineseSpeechWav(string repoRoot)
    {
        lock (SpeechLock)
        {
            if (_cachedChineseSpeechWav is { Length: > 44 })
            {
                return _cachedChineseSpeechWav;
            }

            string cacheDir = Path.Combine(repoRoot, "tests", "e2e", ".build", "speech_cache");
            Directory.CreateDirectory(cacheDir);
            string wavPath = Path.Combine(cacheDir, "zh_sample_speech.wav");

            if (!File.Exists(wavPath) || new FileInfo(wavPath).Length <= 44)
            {
                const string script = @"
param([string]$OutPath)
Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
$zh = $synth.GetInstalledVoices() | Where-Object { $_.VoiceInfo.Culture.Name -like 'zh*' } | Select-Object -First 1
if ($null -ne $zh) { $synth.SelectVoice($zh.VoiceInfo.Name) }
$synth.Rate = -1
$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(24000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
$synth.SetOutputToWaveFile($OutPath, $fmt)
$synth.Speak('你好，请问今天营业时间是什么时候，谢谢。')
$synth.SetOutputToNull()
$synth.Dispose()
";
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes($"& {{ {script} }} -OutPath '{wavPath.Replace("'", "''")}'"));
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe for SAPI speech generation");
                string err = proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(30_000) || proc.ExitCode != 0 || !File.Exists(wavPath))
                {
                    throw new InvalidOperationException($"SAPI Chinese speech generation failed (exit={proc.ExitCode}): {err}");
                }
            }

            _cachedChineseSpeechWav = File.ReadAllBytes(wavPath);
            return _cachedChineseSpeechWav;
        }
    }

    public static byte[] BuildSilentPcmWav(int durationSeconds = 3, int sampleRate = 24000)
    {
        int pcmBytes = durationSeconds * sampleRate * 2; // 16-bit mono
        byte[] pcm = new byte[pcmBytes];
        return BuildStandardPcmWav(pcm, sampleRate, channels: 1, bitsPerSample: 16);
    }

    public static byte[] BuildTonePcmWav(int durationSeconds = 2, int sampleRate = 24000, double freqHz = 440.0)
    {
        int totalSamples = durationSeconds * sampleRate;
        byte[] pcm = new byte[totalSamples * 2];
        for (int i = 0; i < totalSamples; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * 12000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
        }
        return BuildStandardPcmWav(pcm, sampleRate, channels: 1, bitsPerSample: 16);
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
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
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

    /// <summary>
    /// Constructs the exact 42-byte malformed WAV header ("RIFF...WAVEfmt\0..." + "data" at offset 34)
    /// matching Konata's legacy header defect handled by VoiceTranscriptionService & WeChat4MediaDecoder.
    /// </summary>
    public static byte[] BuildLegacy42ByteBrokenWav(byte[] standard44ByteWav)
    {
        if (standard44ByteWav.Length <= 44) throw new ArgumentException("Need > 44 bytes", nameof(standard44ByteWav));
        int pcmLen = standard44ByteWav.Length - 44;
        short channels = BinaryPrimitives.ReadInt16LittleEndian(standard44ByteWav.AsSpan(22, 2));
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(standard44ByteWav.AsSpan(24, 4));
        int byteRate = BinaryPrimitives.ReadInt32LittleEndian(standard44ByteWav.AsSpan(28, 4));
        short blockAlign = BinaryPrimitives.ReadInt16LittleEndian(standard44ByteWav.AsSpan(32, 2));

        byte[] broken = new byte[42 + pcmLen];
        "RIFF"u8.CopyTo(broken.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(4, 4), 34 + pcmLen);
        "WAVE"u8.CopyTo(broken.AsSpan(8, 4));
        broken[12] = (byte)'f'; broken[13] = (byte)'m'; broken[14] = (byte)'t'; broken[15] = 0x00;
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(broken.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(broken.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(broken.AsSpan(32, 2), blockAlign);
        broken[34] = (byte)'d'; broken[35] = (byte)'a'; broken[36] = (byte)'t'; broken[37] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(38, 4), pcmLen);
        Buffer.BlockCopy(standard44ByteWav, 44, broken, 42, pcmLen);
        return broken;
    }

    public static byte[] EncodeWavToSilkV3(byte[] standard44ByteWav, bool includeTencentPrefixByte = true)
    {
        if (standard44ByteWav.Length <= 44) throw new ArgumentException("WAV payload too short", nameof(standard44ByteWav));
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(standard44ByteWav.AsSpan(24, 4));
        short channels = BinaryPrimitives.ReadInt16LittleEndian(standard44ByteWav.AsSpan(22, 2));
        using var pcmIn = new MemoryStream(standard44ByteWav, 44, standard44ByteWav.Length - 44, writable: false);
        using var silkOut = new MemoryStream();
        using var pipeline = new AudioPipeline
        {
            pcmIn,
            new AudioResampler(
                new AudioInfo(AudioFormat.Signed16Bit, channels == 2 ? AudioChannel.Stereo : AudioChannel.Mono, sampleRate),
                AudioInfo.SilkV3()),
            new SilkV3Codec.Encoder(),
            silkOut
        };
        if (!pipeline.Start().GetAwaiter().GetResult())
        {
            throw new InvalidOperationException("Konata SilkV3Codec.Encoder pipeline failed");
        }

        byte[] encoded = silkOut.ToArray();
        bool hasTencentByte = encoded.Length >= 10 && encoded[0] == 0x02 && encoded[1] == (byte)'#';
        if (includeTencentPrefixByte && !hasTencentByte)
        {
            return [0x02, .. encoded];
        }
        if (!includeTencentPrefixByte && hasTencentByte)
        {
            return encoded[1..];
        }
        return encoded;
    }

    public static void AssertStandardPcmWavHeader(byte[] wav, int expectedSampleRate = 24000, short expectedChannels = 1, short expectedBits = 16)
    {
        if (wav.Length < 44) throw new AssertionException($"WAV too short: {wav.Length}");
        if (Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") throw new AssertionException("Missing RIFF magic");
        if (Encoding.ASCII.GetString(wav, 8, 4) != "WAVE") throw new AssertionException("Missing WAVE magic");
        if (Encoding.ASCII.GetString(wav, 12, 4) != "fmt ") throw new AssertionException("Missing 'fmt ' chunk");
        if (Encoding.ASCII.GetString(wav, 36, 4) != "data") throw new AssertionException("Missing 'data' chunk at 36");

        short audioFmt = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20, 2));
        short channels = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22, 2));
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24, 4));
        short bits = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34, 2));
        int riffSize = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4, 4));
        int dataSize = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40, 4));

        if (audioFmt != 1) throw new AssertionException($"Expected PCM format 1, got {audioFmt}");
        if (channels != expectedChannels) throw new AssertionException($"Expected {expectedChannels} ch, got {channels}");
        if (sampleRate != expectedSampleRate) throw new AssertionException($"Expected {expectedSampleRate} Hz, got {sampleRate}");
        if (bits != expectedBits) throw new AssertionException($"Expected {expectedBits}-bit, got {bits}");
        if (dataSize != wav.Length - 44) throw new AssertionException($"data chunk size mismatch: header={dataSize}, actual={wav.Length - 44}");
        if (riffSize != wav.Length - 8) throw new AssertionException($"RIFF size mismatch: header={riffSize}, actual={wav.Length - 8}");
    }
}
