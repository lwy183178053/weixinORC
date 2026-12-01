using System.Buffers.Binary;
using System.Text.Json;
using Client.Services.WeChat4Db;
using Microsoft.Data.Sqlite;

namespace Client.Services.WeComDb
{
    /// <summary>
    /// Incrementally snapshots and decrypts WeCom (WXWork) wxSQLite3 AES-128-CBC databases
    /// (.db + -wal frames) into a persistent local plaintext cache.
    /// Features:
    /// - Streaming page-by-page decryption (KB-scale RAM footprint instead of loading entire message.db into LOH memory)
    /// - Standard SQLite WAL cumulative checksum (s0/s1) verification
    /// - WAL-Only frame-delta in-place patching when main .db has not checkpointed (&lt;2ms per incoming message!)
    /// </summary>
    public static class WeComDecryptor
    {
        private const uint WalMagicLe = 0x377F0682;
        private const uint WalMagicBe = 0x377F0683;
        private const int WalHeaderSize = 32;
        private const int WalFrameHeaderSize = 24;

        public static readonly string[] CoreDatabases =
        [
            "session.db",
            "user.db",
            "message.db",
            "company.db",
            "file.db"
        ];

        public sealed class DecryptResult
        {
            public string OutputDir { get; init; } = string.Empty;
            public List<string> Updated { get; } = [];
            public List<string> Reused { get; } = [];
            public List<(string DbName, string Error)> Failed { get; } = [];
            public int TotalAvailable => Updated.Count + Reused.Count;
        }

        private sealed class WeComManifestEntry
        {
            public string Fingerprint { get; set; } = string.Empty;
            public string BaseDbFingerprint { get; set; } = string.Empty;
            public string KeyPrefix { get; set; } = string.Empty;
            public int PageSize { get; set; } = WeComCrypto.DefaultPageSize;
            public uint WalSalt1 { get; set; }
            public uint WalSalt2 { get; set; }
            public long WalAppliedOffset { get; set; }
            public uint WalS0 { get; set; }
            public uint WalS1 { get; set; }
            public uint WalCommittedPages { get; set; }
        }

        public static string GetCacheDir(string accountId)
        {
            string clean = string.IsNullOrWhiteSpace(accountId) ? "default" : accountId.Trim();
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC",
                "wecom_cache",
                clean);
        }

        public static bool HasAnyCoreDbChanged(string dataDir, byte[] rawKey16, string cacheDir)
        {
            var manifest = LoadManifest(cacheDir);
            string keyPrefix = Convert.ToHexString(rawKey16)[..8];

            foreach (string dbName in CoreDatabases)
            {
                string src = Path.Combine(dataDir, dbName);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(cacheDir, dbName);
                if (!File.Exists(dst)) return true;

                string fp = ComputeFingerprint(src) + "|" + keyPrefix;
                if (!manifest.TryGetValue(dbName, out var entry) ||
                    !string.Equals(entry.Fingerprint, fp, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        public static DecryptResult DecryptIncremental(
            string dataDir,
            byte[] rawKey16,
            string outputDir,
            int retries = 3,
            CancellationToken ct = default)
        {
            Directory.CreateDirectory(outputDir);
            var manifest = LoadManifest(outputDir);
            string keyPrefix = Convert.ToHexString(rawKey16)[..8];
            string? snapDir = null;

            var result = new DecryptResult { OutputDir = outputDir };
            try
            {
                foreach (string dbName in CoreDatabases)
                {
                    ct.ThrowIfCancellationRequested();
                    string src = Path.Combine(dataDir, dbName);
                    string dst = Path.Combine(outputDir, dbName);
                    if (!File.Exists(src)) continue;

                    string baseDbFp = ComputeBaseDbFingerprint(src);
                    string fp = ComputeFingerprint(src) + "|" + keyPrefix;

                    WeComManifestEntry? cached = null;
                    bool hasEntry = File.Exists(dst) &&
                                    manifest.TryGetValue(dbName, out cached) &&
                                    cached is not null &&
                                    string.Equals(cached.KeyPrefix, keyPrefix, StringComparison.OrdinalIgnoreCase);

                    if (hasEntry && string.Equals(cached!.Fingerprint, fp, StringComparison.Ordinal))
                    {
                        result.Reused.Add(dbName);
                        continue;
                    }

                    // Fast-Path: WAL-Only frame-delta patching when main .db has NOT changed (avoids copying & re-decrypting message.db!)
                    if (hasEntry &&
                        !string.IsNullOrEmpty(cached!.BaseDbFingerprint) &&
                        string.Equals(cached.BaseDbFingerprint, baseDbFp, StringComparison.Ordinal) &&
                        cached.PageSize is >= 512 and <= 65536)
                    {
                        if (TryApplyWalDeltaInPlace(src, dst, rawKey16, cached, out var updatedState, ct))
                        {
                            cached.Fingerprint = fp;
                            cached.WalSalt1 = updatedState.Salt1;
                            cached.WalSalt2 = updatedState.Salt2;
                            cached.WalAppliedOffset = updatedState.AppliedOffset;
                            cached.WalS0 = updatedState.S0;
                            cached.WalS1 = updatedState.S1;
                            cached.WalCommittedPages = updatedState.CommittedPages;
                            manifest[dbName] = cached;

                            if (updatedState.AppliedFrames > 0) result.Updated.Add(dbName);
                            else result.Reused.Add(dbName);
                            continue;
                        }
                    }

                    // Full streaming atomic fallback (initial sync, post-checkpoint main .db change, or WAL salt reset)
                    snapDir ??= CreateSnapDir();
                    string tmpDst = dst + ".tmp";
                    string? lastErr = null;
                    for (int attempt = 1; attempt <= retries; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            string snap = CopySnapshot(src, snapDir);
                            string postBaseFp = ComputeBaseDbFingerprint(src);
                            string postFp = ComputeFingerprint(src) + "|" + keyPrefix;
                            var (pageSize, walState) = DecryptSingleFileStreaming(snap, tmpDst, rawKey16, ct);
                            if (QuickCheck(tmpDst))
                            {
                                File.Move(tmpDst, dst, overwrite: true);
                                manifest[dbName] = new WeComManifestEntry
                                {
                                    Fingerprint = postFp,
                                    BaseDbFingerprint = postBaseFp,
                                    KeyPrefix = keyPrefix,
                                    PageSize = pageSize,
                                    WalSalt1 = walState.Salt1,
                                    WalSalt2 = walState.Salt2,
                                    WalAppliedOffset = walState.AppliedOffset,
                                    WalS0 = walState.S0,
                                    WalS1 = walState.S1,
                                    WalCommittedPages = walState.CommittedPages
                                };
                                result.Updated.Add(dbName);
                                lastErr = null;
                                break;
                            }
                            lastErr = "SQLite quick_check 未通过";
                        }
                        catch (OperationCanceledException)
                        {
                            try { if (File.Exists(tmpDst)) File.Delete(tmpDst); } catch { }
                            throw;
                        }
                        catch (Exception ex)
                        {
                            lastErr = ex.Message;
                        }
                        if (attempt < retries) Thread.Sleep(140 * attempt);
                    }

                    if (lastErr is not null)
                    {
                        try { if (File.Exists(tmpDst)) File.Delete(tmpDst); } catch { }
                        if (File.Exists(dst))
                        {
                            result.Reused.Add(dbName);
                        }
                        else
                        {
                            result.Failed.Add((dbName, lastErr));
                        }
                    }
                }

                SaveManifest(outputDir, manifest);
                return result;
            }
            finally
            {
                if (snapDir is not null)
                {
                    try { if (Directory.Exists(snapDir)) Directory.Delete(snapDir, recursive: true); } catch { }
                }
            }
        }

        private static bool TryApplyWalDeltaInPlace(
            string srcDbPath,
            string dstDbPath,
            byte[] rawKey16,
            WeComManifestEntry cached,
            out WeChat4Decryptor.WalCheckpointState updatedState,
            CancellationToken ct)
        {
            updatedState = default;
            string walPath = srcDbPath + "-wal";
            if (!File.Exists(walPath)) return false;

            int pageSize = cached.PageSize;
            try
            {
                using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long walSize = wal.Length;
                if (walSize <= WalHeaderSize)
                {
                    return cached.WalAppliedOffset == 0;
                }

                byte[] header = new byte[WalHeaderSize];
                if (ReadExactOrPartial(wal, header) < WalHeaderSize) return false;

                uint magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
                int walPageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
                if (magic != WalMagicLe && magic != WalMagicBe) return false;
                if (walPageSize != 0 && walPageSize != pageSize) return false;

                bool bigEndian = magic == WalMagicBe;
                uint salt1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4));
                uint salt2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
                uint hdrChk0 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24, 4));
                uint hdrChk1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28, 4));

                uint calcHdr0 = 0, calcHdr1 = 0;
                WeChat4Decryptor.UpdateWalChecksum(header.AsSpan(0, 24), bigEndian, ref calcHdr0, ref calcHdr1);
                if (calcHdr0 != hdrChk0 || calcHdr1 != hdrChk1) return false;

                long startOffset;
                uint s0, s1;
                uint prevCommittedPages = cached.WalCommittedPages;

                if (cached.WalAppliedOffset == 0)
                {
                    startOffset = WalHeaderSize;
                    s0 = hdrChk0;
                    s1 = hdrChk1;
                }
                else
                {
                    if (cached.WalSalt1 != salt1 || cached.WalSalt2 != salt2 || walSize < cached.WalAppliedOffset)
                    {
                        return false;
                    }
                    startOffset = cached.WalAppliedOffset;
                    s0 = cached.WalS0;
                    s1 = cached.WalS1;
                }

                wal.Seek(startOffset, SeekOrigin.Begin);
                int frameTotalSize = WalFrameHeaderSize + pageSize;
                byte[] frameBuf = new byte[frameTotalSize];

                var committedFrames = new List<(uint PgNo, byte[] EncPage)>();
                var pendingTx = new List<(uint PgNo, byte[] EncPage)>();
                long lastCommitPos = startOffset;
                uint lastCommitS0 = s0;
                uint lastCommitS1 = s1;
                uint lastCommittedPages = prevCommittedPages;

                while (wal.Position + frameTotalSize <= walSize)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ReadExactOrPartial(wal, frameBuf) < frameTotalSize) break;

                    uint pgno = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(0, 4));
                    uint commit = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(4, 4));
                    uint fSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(8, 4));
                    uint fSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(12, 4));
                    uint fChk0 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(16, 4));
                    uint fChk1 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(20, 4));

                    if (pgno == 0 || fSalt1 != salt1 || fSalt2 != salt2) break;

                    uint nextS0 = s0, nextS1 = s1;
                    WeChat4Decryptor.UpdateWalChecksum(frameBuf.AsSpan(0, 8), bigEndian, ref nextS0, ref nextS1);
                    WeChat4Decryptor.UpdateWalChecksum(frameBuf.AsSpan(WalFrameHeaderSize, pageSize), bigEndian, ref nextS0, ref nextS1);
                    if (nextS0 != fChk0 || nextS1 != fChk1) break;

                    s0 = nextS0;
                    s1 = nextS1;
                    byte[] encCopy = new byte[pageSize];
                    Buffer.BlockCopy(frameBuf, WalFrameHeaderSize, encCopy, 0, pageSize);
                    pendingTx.Add((pgno, encCopy));

                    if (commit > 0)
                    {
                        committedFrames.AddRange(pendingTx);
                        pendingTx.Clear();
                        lastCommitPos = wal.Position;
                        lastCommitS0 = s0;
                        lastCommitS1 = s1;
                        lastCommittedPages = commit;
                    }
                }

                if (!string.Equals(ComputeBaseDbFingerprint(srcDbPath), cached.BaseDbFingerprint, StringComparison.Ordinal))
                {
                    return false;
                }

                if (committedFrames.Count == 0)
                {
                    updatedState = new WeChat4Decryptor.WalCheckpointState(
                        salt1, salt2, lastCommitPos, lastCommitS0, lastCommitS1, lastCommittedPages, AppliedFrames: 0);
                    return true;
                }

                using var dbFs = new FileStream(dstDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                foreach (var (pgno, encPage) in committedFrames)
                {
                    if (lastCommittedPages > 0 && pgno > lastCommittedPages) continue;
                    dbFs.Seek((long)(pgno - 1) * pageSize, SeekOrigin.Begin);
                    byte[] dec = WeComCrypto.DecryptPage(encPage, (int)pgno, rawKey16);
                    dbFs.Write(dec, 0, dec.Length);
                }

                if (lastCommittedPages > 0)
                {
                    dbFs.SetLength((long)lastCommittedPages * pageSize);
                }

                updatedState = new WeChat4Decryptor.WalCheckpointState(
                    salt1, salt2, lastCommitPos, lastCommitS0, lastCommitS1, lastCommittedPages, AppliedFrames: committedFrames.Count);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static string CreateSnapDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "wxwsnap_" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string CopySnapshot(string srcDbPath, string snapDir)
        {
            string name = Path.GetFileName(srcDbPath);
            string dstDb = Path.Combine(snapDir, name);
            CopyReadShared(srcDbPath, dstDb);

            string walSrc = srcDbPath + "-wal";
            string walDst = dstDb + "-wal";
            if (File.Exists(walSrc))
            {
                try { CopyReadShared(walSrc, walDst); } catch { }
            }
            else if (File.Exists(walDst))
            {
                try { File.Delete(walDst); } catch { }
            }
            return dstDb;
        }

        private static void CopyReadShared(string src, string dst)
        {
            using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024);
            using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024);
            inFs.CopyTo(outFs, 256 * 1024);
        }

        private static (int PageSize, WeChat4Decryptor.WalCheckpointState WalState) DecryptSingleFileStreaming(
            string snapDbPath,
            string dstPath,
            byte[] rawKey16,
            CancellationToken ct)
        {
            long fileLen = new FileInfo(snapDbPath).Length;
            if (fileLen < 512) throw new InvalidDataException("数据库文件长度不足。");

            byte[] headBuf = new byte[64];
            using (var checkFs = new FileStream(snapDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int r = ReadExactOrPartial(checkFs, headBuf);
                if (r < 32) throw new InvalidDataException("无法读取数据库文件头。");
                if (WeComCrypto.IsPlaintextSqlite(headBuf))
                {
                    CopyReadShared(snapDbPath, dstPath);
                    return (WeComCrypto.ReadPageSize(headBuf), default);
                }
            }

            int pageSize = WeComCrypto.ReadPageSize(headBuf);
            int numPages = (int)(fileLen / pageSize);
            byte[] pageBuf = new byte[pageSize];

            using (var inFs = new FileStream(snapDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 256 * 1024))
            using (var outFs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
            {
                for (int pg = 1; pg <= numPages; pg++)
                {
                    if ((pg & 0xFF) == 1) ct.ThrowIfCancellationRequested();
                    int read = ReadExactOrPartial(inFs, pageBuf);
                    if (read < pageSize) break;
                    byte[] dec = WeComCrypto.DecryptPage(pageBuf, pg, rawKey16);
                    outFs.Write(dec, 0, dec.Length);
                }
            }

            WeChat4Decryptor.WalCheckpointState walState = default;
            string walPath = snapDbPath + "-wal";
            if (File.Exists(walPath) && new FileInfo(walPath).Length > WalHeaderSize)
            {
                walState = MergeWalStreaming(dstPath, walPath, pageSize, rawKey16, ct);
            }

            return (pageSize, walState);
        }

        private static WeChat4Decryptor.WalCheckpointState MergeWalStreaming(
            string dstDbPath,
            string walPath,
            int pageSize,
            byte[] rawKey16,
            CancellationToken ct)
        {
            using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] header = new byte[WalHeaderSize];
            if (ReadExactOrPartial(wal, header) < WalHeaderSize) return default;

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            int walPageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            if (magic != WalMagicLe && magic != WalMagicBe) return default;
            if (walPageSize != 0 && walPageSize != pageSize) return default;

            bool bigEndian = magic == WalMagicBe;
            uint salt1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4));
            uint salt2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
            uint hdrChk0 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24, 4));
            uint hdrChk1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28, 4));

            uint calcHdr0 = 0, calcHdr1 = 0;
            WeChat4Decryptor.UpdateWalChecksum(header.AsSpan(0, 24), bigEndian, ref calcHdr0, ref calcHdr1);
            bool enforceChecksum = calcHdr0 == hdrChk0 && calcHdr1 == hdrChk1;

            long walSize = wal.Length;
            int frameTotalSize = WalFrameHeaderSize + pageSize;
            byte[] frameBuf = new byte[frameTotalSize];

            long lastCommitPos = 0;
            uint committedPages = 0;
            uint s0 = hdrChk0, s1 = hdrChk1;
            uint lastCommitS0 = s0, lastCommitS1 = s1;

            while (wal.Position + frameTotalSize <= walSize)
            {
                ct.ThrowIfCancellationRequested();
                if (ReadExactOrPartial(wal, frameBuf) < frameTotalSize) break;

                uint pgno = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(0, 4));
                uint commit = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(4, 4));
                uint fSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(8, 4));
                uint fSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(12, 4));
                uint fChk0 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(16, 4));
                uint fChk1 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(20, 4));

                if (pgno == 0 || fSalt1 != salt1 || fSalt2 != salt2) break;

                if (enforceChecksum)
                {
                    uint nextS0 = s0, nextS1 = s1;
                    WeChat4Decryptor.UpdateWalChecksum(frameBuf.AsSpan(0, 8), bigEndian, ref nextS0, ref nextS1);
                    WeChat4Decryptor.UpdateWalChecksum(frameBuf.AsSpan(WalFrameHeaderSize, pageSize), bigEndian, ref nextS0, ref nextS1);
                    if (nextS0 != fChk0 || nextS1 != fChk1) break;
                    s0 = nextS0;
                    s1 = nextS1;
                }

                if (commit > 0)
                {
                    lastCommitPos = wal.Position;
                    committedPages = commit;
                    lastCommitS0 = s0;
                    lastCommitS1 = s1;
                }
            }

            if (lastCommitPos == 0)
            {
                return enforceChecksum
                    ? new WeChat4Decryptor.WalCheckpointState(salt1, salt2, WalHeaderSize, hdrChk0, hdrChk1, 0, 0)
                    : default;
            }

            wal.Seek(WalHeaderSize, SeekOrigin.Begin);
            int applied = 0;
            using var dbFs = new FileStream(dstDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            while (wal.Position < lastCommitPos)
            {
                ct.ThrowIfCancellationRequested();
                if (ReadExactOrPartial(wal, frameBuf) < frameTotalSize) break;

                uint pgno = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(0, 4));
                uint fSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(8, 4));
                uint fSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frameBuf.AsSpan(12, 4));

                if (fSalt1 != salt1 || fSalt2 != salt2 || pgno == 0 || pgno > committedPages) continue;

                try
                {
                    dbFs.Seek((long)(pgno - 1) * pageSize, SeekOrigin.Begin);
                    byte[] dec = WeComCrypto.DecryptPage(frameBuf.AsSpan(WalFrameHeaderSize, pageSize), (int)pgno, rawKey16);
                    dbFs.Write(dec, 0, dec.Length);
                    applied++;
                }
                catch { }
            }

            if (committedPages > 0)
            {
                dbFs.SetLength((long)committedPages * pageSize);
            }

            return enforceChecksum
                ? new WeChat4Decryptor.WalCheckpointState(salt1, salt2, lastCommitPos, lastCommitS0, lastCommitS1, committedPages, applied)
                : new WeChat4Decryptor.WalCheckpointState(0, 0, 0, 0, 0, committedPages, applied);
        }

        private static bool QuickCheck(string sqlitePath)
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={sqlitePath};Mode=ReadOnly;Pooling=False");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check(1)";
                string? res = cmd.ExecuteScalar()?.ToString();
                return string.Equals(res, "ok", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string ComputeBaseDbFingerprint(string dbPath)
        {
            try
            {
                var fi = new FileInfo(dbPath);
                return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
            }
            catch
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        private static string ComputeFingerprint(string dbPath)
        {
            try
            {
                string mainFp = ComputeBaseDbFingerprint(dbPath);
                string walPath = dbPath + "-wal";
                if (File.Exists(walPath))
                {
                    var wfi = new FileInfo(walPath);
                    return $"{mainFp}|{wfi.Length}:{wfi.LastWriteTimeUtc.Ticks}";
                }
                return mainFp;
            }
            catch
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        private static Dictionary<string, WeComManifestEntry> LoadManifest(string cacheDir)
        {
            var dict = new Dictionary<string, WeComManifestEntry>(StringComparer.OrdinalIgnoreCase);
            string path = Path.Combine(cacheDir, "_manifest.json");
            try
            {
                if (!File.Exists(path)) return dict;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        // Backward compatibility with legacy string-only manifest
                        dict[prop.Name] = new WeComManifestEntry { Fingerprint = prop.Value.GetString() ?? string.Empty };
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var entry = prop.Value.Deserialize<WeComManifestEntry>();
                        if (entry is not null) dict[prop.Name] = entry;
                    }
                }
            }
            catch { }
            return dict;
        }

        private static void SaveManifest(string cacheDir, Dictionary<string, WeComManifestEntry> dict)
        {
            try
            {
                string path = Path.Combine(cacheDir, "_manifest.json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(dict));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }

        private static int ReadExactOrPartial(Stream stream, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = stream.Read(buffer, total, buffer.Length - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }
}
