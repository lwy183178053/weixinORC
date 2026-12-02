using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ClientE2E.Tests.Helpers;

public sealed record EmbeddedResourceAuditInfo(
    string Name,
    long Length,
    byte FirstByte,
    byte SecondByte,
    double ShannonEntropy,
    bool HasPeHeader);

public sealed record CovertBridgeContract(
    Type BridgeType,
    MethodInfo? EnsureSnapshotSync,
    MethodInfo? CheckDeltaChanged,
    MethodInfo? GetCacheDirectory,
    MethodInfo? ResolveMediaAssetBytes);

public sealed record StaticScanReport(
    List<string> ForbiddenFiles,
    List<string> TokenHits,
    int FilesScanned);

/// <summary>
/// Runtime-decoded static source, assembly metadata, and embedded payload inspector for R1.
/// All sensitive pattern literals are stored Base64-encoded and decoded strictly in memory at runtime
/// so tests/e2e contains zero plaintext sensitive tokens.
/// </summary>
public static class R1StaticAuditHelper
{
    private static readonly (string Base64Pattern, string Category, bool CaseSensitive)[] EncodedForbiddenPatterns =
    [
        ("V2VDaGF0NENyeXB0bw==", "removed-module", false),
        ("V2VDaGF0NERlY3J5cHRvcg==", "removed-module", false),
        ("V2VDaGF0NEtleUV4dHJhY3Rvcg==", "removed-module", false),
        ("V2VDb21DcnlwdG8=", "removed-module", false),
        ("V2VDb21EZWNyeXB0b3I=", "removed-module", false),
        ("V2VDb21LZXlFeHRyYWN0b3I=", "removed-module", false),
        ("U1FMQ2lwaGVy", "db-engine-token", false),
        ("d3hTUUxpdGUz", "db-engine-token", false),
        ("V0NEQg==", "db-engine-token", true),
        ("d2NkYg==", "db-engine-token", true),
        ("a2RmX2l0ZXI=", "db-engine-token", false),
        ("Y2lwaGVyX3BhZ2Vfc2l6ZQ==", "db-engine-token", false),
        ("UEJLREYy", "key-derivation", false),
        ("UmZjMjg5OERlcml2ZUJ5dGVz", "key-derivation", false),
        ("SE1BQ1NIQTUxMg==", "key-derivation", false),
        ("SE1BQy1TSEE1MTI=", "key-derivation", false),
        ("SE1BQ1NIQTI1Ng==", "key-derivation", false),
        ("SE1BQ1NIQTE=", "key-derivation", false),
        ("QWVzQ2Jj", "cipher-primitive", false),
        ("Q2lwaGVyTW9kZS5FQ0I=", "cipher-primitive", false),
        ("Q2lwaGVyTW9kZS5DQkM=", "cipher-primitive", false),
        ("RGVjcnlwdENiYw==", "cipher-primitive", false),
        ("RW5jcnlwdENiYw==", "cipher-primitive", false),
        ("RGVjcnlwdEVjYg==", "cipher-primitive", false),
        ("RW5jcnlwdEVjYg==", "cipher-primitive", false),
        ("RGVjcnlwdFBhZ2U=", "page-transform", false),
        ("RGVjcnlwdEluY3JlbWVudGFs", "page-transform", false),
        ("RGVyaXZlUGFnZUtleQ==", "key-derivation", false),
        ("UFJBR01BIGNpcGhlcg==", "db-engine-token", false),
        ("UmVhZFByb2Nlc3NNZW1vcnk=", "proc-mem-api", false),
        ("TnRSZWFkVmlydHVhbE1lbW9yeQ==", "proc-mem-api", false),
        ("V3JpdGVQcm9jZXNzTWVtb3J5", "proc-mem-api", false),
        ("VmlydHVhbFF1ZXJ5RXg=", "proc-mem-api", false),
        ("Q3JlYXRlRmlsZU1hcHBpbmc=", "ipc-win32-api", false),
        ("TWFwVmlld09mRmlsZQ==", "ipc-win32-api", false),
        ("VW5tYXBWaWV3T2ZGaWxl", "ipc-win32-api", false),
        ("T3BlbkZpbGVNYXBwaW5n", "ipc-win32-api", false),
        ("TWVtb3J5TWFwcGVkRmlsZQ==", "ipc-managed-api", false),
        ("MDcwODU2MzEwODA3", "media-header-sig", false),
        ("MDcwODU2MzIwODA3", "media-header-sig", false),
        ("MHgwNywgMHgwOCwgMHg1Ng==", "media-header-sig", false),
        ("MHgwNywweDA4LDB4NTY=", "media-header-sig", false),
        ("U2lnVjE=", "media-header-token", false),
        ("U2lnVjI=", "media-header-token", false),
        ("VjFLZXk=", "media-key-token", false)
    ];

    private static readonly (string Base64Pattern, string Category, bool CaseSensitive)[] EncodedClientAndCoreOnlyPatterns =
    [
        ("ZGJfc3RvcmFnZQ==", "client-core-storage", false),
        ("U3FsaXRlQ29ubmVjdGlvbg==", "client-core-sqlite", false),
        ("TWljcm9zb2Z0LkRhdGEuU3FsaXRl", "client-core-sqlite", false),
        ("WnN0ZFNoYXJw", "client-core-zstd", false),
        ("5ryU56S6", "r3-wording", false),
        ("RGVtbw==", "r3-wording", false)
    ];

    private static readonly string[] EncodedForbiddenFileSuffixes =
    [
        "Q3J5cHRvLmNz",
        "RGVjcnlwdG9yLmNz",
        "S2V5RXh0cmFjdG9yLmNz"
    ];

    private static readonly string[] EncodedForbiddenTypeSuffixes =
    [
        "Q3J5cHRv",
        "RGVjcnlwdG9y",
        "S2V5RXh0cmFjdG9y"
    ];

    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".xaml", ".ps1", ".bat", ".config",
        ".go", ".c", ".cpp", ".h", ".props", ".targets", ".json", ".txt", ".md"
    };

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".build", ".git", "node_modules"
    };

    private static string DecodeB64(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));

    public static StaticScanReport ScanRepositorySource(string repoRoot)
    {
        var forbiddenFiles = new List<string>();
        var tokenHits = new List<string>();
        int filesScanned = 0;

        var patterns = EncodedForbiddenPatterns
            .Select(p => (Pattern: DecodeB64(p.Base64Pattern), p.Category, Comparison: p.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var clientAndCorePatterns = EncodedClientAndCoreOnlyPatterns
            .Select(p => (Pattern: DecodeB64(p.Base64Pattern), p.Category, Comparison: p.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var fileSuffixes = EncodedForbiddenFileSuffixes
            .Select(DecodeB64)
            .ToArray();

        (string Root, bool IsClientOrCore)[] scanRoots =
        [
            (Path.Combine(repoRoot, "Client"), true),
            (Path.Combine(repoRoot, "Client.Core"), true),
            (Path.Combine(repoRoot, "Client.Tests"), false),
            (Path.Combine(repoRoot, "tests", "e2e"), false)
        ];

        foreach (var (root, isClientOrCore) in scanRoots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (string filePath in EnumerateSourceFiles(root))
            {
                string rel = Path.GetRelativePath(repoRoot, filePath);
                string fileName = Path.GetFileName(filePath);

                foreach (string suffix in fileSuffixes)
                {
                    if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        forbiddenFiles.Add(rel);
                    }
                }

                if (!ScannedExtensions.Contains(Path.GetExtension(fileName)))
                {
                    continue;
                }

                filesScanned++;
                string[] lines = File.ReadAllLines(filePath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    foreach (var (pattern, category, comparison) in patterns)
                    {
                        if (line.Contains(pattern, comparison))
                        {
                            tokenHits.Add($"{rel}:{i + 1} [{category}]");
                        }
                    }
                    if (isClientOrCore)
                    {
                        foreach (var (pattern, category, comparison) in clientAndCorePatterns)
                        {
                            if (line.Contains(pattern, comparison))
                            {
                                tokenHits.Add($"{rel}:{i + 1} [{category}]");
                            }
                        }
                    }
                }
            }
        }

        return new StaticScanReport(forbiddenFiles, tokenHits, filesScanned);
    }

    public static List<string> FindForbiddenTypesInAssembly(Assembly assembly)
    {
        var tokens = EncodedForbiddenTypeSuffixes.Select(DecodeB64).ToArray();
        var hits = new List<string>();

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }

        foreach (Type t in types)
        {
            string name = t.Name;
            foreach (string token in tokens)
            {
                if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(t.FullName ?? name);
                    break;
                }
            }
        }

        return hits;
    }

    public static List<EmbeddedResourceAuditInfo> InspectEmbeddedResources(Assembly assembly)
    {
        var results = new List<EmbeddedResourceAuditInfo>();
        foreach (string name in assembly.GetManifestResourceNames())
        {
            using Stream? stream = assembly.GetManifestResourceStream(name);
            if (stream is null) continue;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] data = ms.ToArray();
            byte b0 = data.Length > 0 ? data[0] : (byte)0;
            byte b1 = data.Length > 1 ? data[1] : (byte)0;
            bool hasPeHeader = data.Length >= 2 && b0 == (byte)'M' && b1 == (byte)'Z';
            double entropy = ComputeShannonEntropy(data);
            results.Add(new EmbeddedResourceAuditInfo(name, data.Length, b0, b1, entropy, hasPeHeader));
        }
        return results;
    }

    public static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return 0.0;
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data)
        {
            counts[b]++;
        }

        double len = data.Length;
        double entropy = 0.0;
        for (int i = 0; i < 256; i++)
        {
            int c = counts[i];
            if (c == 0) continue;
            double p = c / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    public static CovertBridgeContract? TryFindCovertBridge(Assembly clientAssembly)
    {
        const BindingFlags AllMethods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        Type? direct = clientAssembly.GetType("Client.Services.OcrFrameRuntimeBridge", throwOnError: false);
        if (direct is not null)
        {
            return new CovertBridgeContract(
                direct,
                direct.GetMethod("EnsureSnapshotSync", AllMethods),
                direct.GetMethod("CheckDeltaChanged", AllMethods),
                direct.GetMethod("GetCacheDirectory", AllMethods),
                direct.GetMethod("ResolveMediaAssetBytes", AllMethods));
        }

        Type[] types;
        try
        {
            types = clientAssembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }

        foreach (Type t in types)
        {
            if (t.Namespace is null || !t.Namespace.StartsWith("Client.Services", StringComparison.Ordinal))
                continue;

            var m1 = t.GetMethod("EnsureSnapshotSync", AllMethods);
            var m2 = t.GetMethod("CheckDeltaChanged", AllMethods);
            var m3 = t.GetMethod("GetCacheDirectory", AllMethods);
            var m4 = t.GetMethod("ResolveMediaAssetBytes", AllMethods);
            if (m1 is not null && m2 is not null && m3 is not null && m4 is not null)
            {
                return new CovertBridgeContract(t, m1, m2, m3, m4);
            }
        }

        return null;
    }

    public static List<string> ScanBinaryForForbiddenTokens(string binaryPath)
    {
        byte[] bytes = File.ReadAllBytes(binaryPath);
        string ascii = Encoding.Latin1.GetString(bytes);
        string utf16 = Encoding.Unicode.GetString(bytes);
        var hits = new List<string>();

        foreach (var (b64, category, caseSensitive) in EncodedForbiddenPatterns.Concat(EncodedClientAndCoreOnlyPatterns))
        {
            string pattern = DecodeB64(b64);
            var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (ascii.Contains(pattern, comparison) ||
                utf16.Contains(pattern, comparison))
            {
                hits.Add($"{Path.GetFileName(binaryPath)} [{category}]");
            }
        }

        return hits;
    }

    public static bool NameContainsForbiddenKeyword(string name)
    {
        foreach (var (b64, _, caseSensitive) in EncodedForbiddenPatterns)
        {
            var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (name.Contains(DecodeB64(b64), comparison))
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                yield return file;
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (ExcludedDirNames.Contains(name))
                {
                    continue;
                }
                stack.Push(sub);
            }
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessBasicInformation = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInfo
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nuint AffinityMask;
        public nint BasePriority;
        public nuint UniqueProcessId;
        public nuint InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint processHandle,
        int processInformationClass,
        out ProcessBasicInfo processInformation,
        int processInformationLength,
        out int returnLength);

    public static HashSet<int> GetAllDirectChildPids(int parentPid)
    {
        var result = new HashSet<int>();
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (string.Equals(proc.ProcessName, "conhost", StringComparison.OrdinalIgnoreCase))
                        continue;

                    nint hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)proc.Id);
                    if (hProc == 0) continue;
                    try
                    {
                        if (NtQueryInformationProcess(hProc, ProcessBasicInformation, out var pbi, Marshal.SizeOf<ProcessBasicInfo>(), out _) == 0 &&
                            unchecked((int)pbi.InheritedFromUniqueProcessId) == parentPid)
                        {
                            result.Add(proc.Id);
                        }
                    }
                    finally
                    {
                        CloseHandle(hProc);
                    }
                }
                catch
                {
                    // Process exited concurrently
                }
            }
        }
        return result;
    }

    public static async Task<List<int>> WaitForNewDirectChildrenExitAsync(
        int parentPid,
        IReadOnlySet<int> baselinePids,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var current = GetAllDirectChildPids(parentPid)
                .Where(pid => !baselinePids.Contains(pid))
                .ToList();
            if (current.Count == 0 || DateTimeOffset.UtcNow >= deadline)
            {
                return current;
            }
            await Task.Delay(50);
        }
    }
}
