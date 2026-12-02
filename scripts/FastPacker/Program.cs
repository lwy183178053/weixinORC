using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace FastPacker;

internal static class Program
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static readonly HashSet<string> PreCompressedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".gz", ".7z", ".rar",
        ".mp3", ".mp4", ".ogg", ".woff2", ".br"
    };

    private static readonly Regex LocaleDirRegex = new(@"^[a-z]{2,3}(-[A-Za-z0-9]+)+$", RegexOptions.Compiled);

    private static readonly string[] VcCrtDlls =
    {
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "vcruntime140_threads.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "msvcp140_2.dll",
        "msvcp140_atomic_wait.dll",
        "msvcp140_codecvt_ids.dll"
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: FastPacker <print-config|check-status|pack> ...");
            return 1;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "print-config" => HandlePrintConfig(args),
                "check-status" => HandleCheckStatus(args),
                "find-msbuild" => HandleFindMsBuild(),
                "pack" => HandlePack(args),
                _ => UnknownCommand(args[0])
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[错误] FastPacker 执行异常: " + ex.Message);
            return 1;
        }
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine("[错误] 未知子命令: " + cmd);
        return 1;
    }

    // ------------------------------------------------------------------
    // 1. print-config <iniPath> [prefix]
    // ------------------------------------------------------------------
    private static int HandlePrintConfig(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("[错误] 缺少 ini 路径参数。");
            return 1;
        }

        string iniPath = args[1];
        string prefix = args.Length >= 3 ? args[2] : "  [编译注入]";

        // Optional staleness check: if Program.cs is newer than this binary, return 99 so caller rebuilds FastPacker
        if (args.Length >= 4 && File.Exists(args[3]))
        {
            string? selfExe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe)
                && File.GetLastWriteTimeUtc(args[3]) > File.GetLastWriteTimeUtc(selfExe))
            {
                return 99;
            }
        }

        if (!File.Exists(iniPath))
        {
            Console.WriteLine("[错误] 未找到编译期配置文件: " + iniPath);
            return 1;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in File.ReadAllLines(iniPath, Encoding.UTF8))
        {
            string t = rawLine.Trim();
            if (t.Length == 0 || t.StartsWith(';') || t.StartsWith('#') || t.StartsWith('['))
                continue;
            int idx = t.IndexOf('=');
            if (idx <= 0)
                continue;
            string k = t.Substring(0, idx).Trim();
            string v = t.Substring(idx + 1).Trim();
            map[k] = v;
        }

        map.TryGetValue("OrgLicense", out string? lic);
        map.TryGetValue("OrgName", out string? orgName);
        map.TryGetValue("ImWsUrl", out string? wsUrl);
        map.TryGetValue("ImHttpBaseUrl", out string? httpUrl);

        if (string.IsNullOrWhiteSpace(wsUrl))
        {
            Console.WriteLine("[错误] build_config.ini 中的 ImWsUrl 不能为空！");
            return 1;
        }

        string authText = string.IsNullOrWhiteSpace(lic)
            ? "未启用（标准 WS 直连模式，已忽略机构 License）"
            : (lic.Length > 8 ? lic.Substring(0, 4) + "****" + lic.Substring(lic.Length - 4) : lic) + " (编译期写入)";

        Console.WriteLine($"{prefix} 所属机构 : {orgName}");
        Console.WriteLine($"{prefix} 机构授权 : {authText}");
        Console.WriteLine($"{prefix} WS 地址  : {wsUrl}");
        Console.WriteLine($"{prefix} HTTP地址 : {httpUrl}");
        return 0;
    }

    // ------------------------------------------------------------------
    // 2. check-status <rootDir> <targetFile> <assetsJson> [restoreStamp] [selfContainedStamp]
    //    Exit codes:
    //      0 = up-to-date (no restore, no build needed)
    //      1 = build needed, NuGet restore NOT needed (--no-restore)
    //      2 = both NuGet restore AND build needed
    // ------------------------------------------------------------------
    private static int HandleCheckStatus(string[] args)
    {
        if (args.Length < 4)
            return 2;

        string rootDir = args[1];
        string targetFile = args[2];
        string assetsJson = args[3];
        string? restoreStamp = args.Length >= 5 && !string.IsNullOrWhiteSpace(args[4]) ? args[4] : null;
        string? selfContainedStamp = args.Length >= 6 && !string.IsNullOrWhiteSpace(args[5]) ? args[5] : null;

        string clientDir = Path.Combine(rootDir, "Client");
        string clientCoreDir = Path.Combine(rootDir, "Client.Core");
        string csprojPath = Path.Combine(clientDir, "Client.csproj");
        string coreCsprojPath = Path.Combine(clientCoreDir, "Client.Core.csproj");
        string coreAssetsJson = Path.Combine(clientCoreDir, "obj", "project.assets.json");
        string iniPath = Path.Combine(rootDir, "build_config.ini");

        bool needRestore = !File.Exists(assetsJson);
        if (!needRestore && Directory.Exists(clientCoreDir) && File.Exists(coreCsprojPath) && !File.Exists(coreAssetsJson))
        {
            needRestore = true;
        }
        if (!needRestore)
        {
            DateTime latestRestoreUtc = File.GetLastWriteTimeUtc(assetsJson);
            if (File.Exists(coreAssetsJson))
            {
                DateTime coreAssetsUtc = File.GetLastWriteTimeUtc(coreAssetsJson);
                if (coreAssetsUtc < latestRestoreUtc)
                    latestRestoreUtc = coreAssetsUtc;
            }
            if (restoreStamp != null && File.Exists(restoreStamp))
            {
                DateTime stampUtc = File.GetLastWriteTimeUtc(restoreStamp);
                if (stampUtc > latestRestoreUtc)
                    latestRestoreUtc = stampUtc;
            }
            if (File.Exists(csprojPath) && File.GetLastWriteTimeUtc(csprojPath) > latestRestoreUtc)
                needRestore = true;
            if (!needRestore && Directory.Exists(clientCoreDir) && File.Exists(coreCsprojPath)
                && File.GetLastWriteTimeUtc(coreCsprojPath) > latestRestoreUtc)
                needRestore = true;
        }

        if (needRestore)
            return 2;

        if (!File.Exists(targetFile))
            return 1;

        DateTime targetUtc = File.GetLastWriteTimeUtc(targetFile);

        // If a self-contained Release build stamp is requested (packaging script), ensure the current
        // Client.dll and Client.pri were actually produced by a self-contained Release build (not a framework-dependent build).
        if (selfContainedStamp != null)
        {
            if (!File.Exists(selfContainedStamp))
                return 1;
            DateTime scUtc = File.GetLastWriteTimeUtc(selfContainedStamp);
            // If Client.dll was rebuilt outside 打包发布.bat (newer than stamp by >2s), force self-contained rebuild
            if (targetUtc > scUtc.AddSeconds(2))
                return 1;

            // Ensure Release Client.pri is present and merged (>= 1 MB), not an unmerged ~157 KB dotnet-build PRI
            const long minMergedPriBytes = 1_000_000;
            string[] releasePriCandidates =
            {
                Path.Combine(Path.GetDirectoryName(targetFile) ?? string.Empty, "Client.pri"),
                Path.Combine(clientDir, "bin", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64", "Client.pri"),
                Path.Combine(clientDir, "bin", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64", "publish", "Client.pri"),
                Path.Combine(clientDir, "obj", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64", "Client.pri")
            };
            string binClientPri = releasePriCandidates[1];
            if (!File.Exists(binClientPri))
                return 1;
            foreach (string priCandidate in releasePriCandidates)
            {
                if (!string.IsNullOrEmpty(priCandidate) && File.Exists(priCandidate)
                    && new FileInfo(priCandidate).Length < minMergedPriBytes)
                {
                    return 1;
                }
            }

            if (scUtc < targetUtc)
                targetUtc = scUtc;
        }

        if (File.Exists(iniPath) && File.GetLastWriteTimeUtc(iniPath) > targetUtc)
            return 1;

        if (HasNewerSourceFile(clientDir, targetUtc))
            return 1;

        if (Directory.Exists(clientCoreDir) && HasNewerSourceFile(clientCoreDir, targetUtc))
            return 1;

        string clientLibsDir = Path.Combine(clientDir, "Libs");
        if (Directory.Exists(clientLibsDir))
        {
            foreach (string dll in Directory.EnumerateFiles(clientLibsDir, "*.dll", SearchOption.AllDirectories))
            {
                if (File.GetLastWriteTimeUtc(dll) > targetUtc)
                    return 1;
            }
        }

        return 0;
    }

    private static bool HasNewerSourceFile(string dir, DateTime referenceUtc)
    {
        var stack = new Stack<string>();
        stack.Push(dir);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (string file in Directory.EnumerateFiles(current))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".manifest", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".onnx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.GetLastWriteTimeUtc(file) > referenceUtc)
                        return true;
                }
            }

            foreach (string sub in Directory.EnumerateDirectories(current))
            {
                string name = Path.GetFileName(sub);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith('.'))
                {
                    continue;
                }
                stack.Push(sub);
            }
        }

        return false;
    }

    // ------------------------------------------------------------------
    // 2.5 find-msbuild — locate latest 64-bit Visual Studio MSBuild.exe (<2ms, avoids cmd.exe (x86) paren bugs)
    // ------------------------------------------------------------------
    private static int HandleFindMsBuild()
    {
        var roots = new[]
        {
            @"C:\Program Files\Microsoft Visual Studio",
            @"C:\Program Files (x86)\Microsoft Visual Studio"
        };

        var candidates = new List<string>();
        foreach (string vsRoot in roots)
        {
            if (!Directory.Exists(vsRoot)) continue;
            foreach (string yearDir in SafeEnumerateDirs(vsRoot))
            {
                foreach (string editionDir in SafeEnumerateDirs(yearDir))
                {
                    string p = Path.Combine(editionDir, "MSBuild", "Current", "Bin", "amd64", "MSBuild.exe");
                    if (File.Exists(p))
                        candidates.Add(p);
                }
            }
        }

        string? best = candidates.OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (!string.IsNullOrEmpty(best))
            Console.WriteLine(best);
        return 0;
    }

    // ------------------------------------------------------------------
    // 3. pack --stage-root ... --out-client ... --out-zip ... --zip-root ...
    //         --launcher-cs ... --app-icon ... --tools-cache ... [--no-zip]
    // ------------------------------------------------------------------
    private static int HandlePack(string[] args)
    {
        var opts = ParseOptions(args, 1);
        string stageRoot = RequireOpt(opts, "--stage-root");
        string stageApp = Path.Combine(stageRoot, "app");
        string outClient = RequireOpt(opts, "--out-client");
        string outZip = RequireOpt(opts, "--out-zip");
        string zipRoot = opts.TryGetValue("--zip-root", out string? zr) ? zr.Trim('/') : "智美工作台";
        string launcherCs = opts.TryGetValue("--launcher-cs", out string? lcs) ? lcs : "";
        string appIcon = opts.TryGetValue("--app-icon", out string? ico) ? ico : "";
        string toolsCache = opts.TryGetValue("--tools-cache", out string? tc) ? tc : "";
        bool noZip = opts.ContainsKey("--no-zip");

        var step2Sw = Stopwatch.StartNew();

        // 3.1 Clean PDB & local dev config files
        foreach (string pdb in Directory.EnumerateFiles(stageApp, "*.pdb", SearchOption.AllDirectories))
        {
            TryDeleteFile(pdb);
        }
        TryDeleteFile(Path.Combine(stageApp, "config.json"));
        TryDeleteFile(Path.Combine(stageApp, "org_preset.json"));
        TryDeleteFile(Path.Combine(stageApp, "settings.json"));

        // 3.2 Sweep any remaining unused foreign locale dirs (fast native check)
        int removedLocales = 0;
        foreach (string dir in Directory.EnumerateDirectories(stageApp))
        {
            string name = Path.GetFileName(dir);
            if (LocaleDirRegex.IsMatch(name)
                && !name.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("en-US", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDirectory(dir);
                removedLocales++;
            }
        }
        Console.WriteLine($"[完成] 外语语言包精简校验完成（清理残留: {removedLocales} 个，仅保留 zh-CN / en-us）");

        // 3.3 Targeted VC++ CRT lookup (<5ms vs multi-second full VS disk walk!)
        string? crtDir = FindLatestVcCrtX64Dir();
        if (crtDir != null)
        {
            int copied = 0;
            foreach (string dll in VcCrtDlls)
            {
                string src = Path.Combine(crtDir, dll);
                if (File.Exists(src))
                {
                    File.Copy(src, Path.Combine(stageApp, dll), overwrite: true);
                    copied++;
                }
            }
            Console.WriteLine($"[完成] 已附带 App-Local VC++ 运行库 ({copied} 个 DLL): {crtDir}");
        }

        // 3.4 Build or copy cached root launcher (智美工作台.exe)
        string launcherTarget = Path.Combine(stageRoot, "智美工作台.exe");
        if (!BuildOrCopyLauncher(launcherCs, appIcon, toolsCache, launcherTarget))
        {
            Console.Error.WriteLine("[错误] 编译根目录启动器 智美工作台.exe 失败。");
            return 1;
        }

        // 3.5 Write 使用说明.txt (UTF-8 without BOM)
        string readme = string.Join(Environment.NewLine, new[]
        {
            "智美员工工作台（双端 IM 连接器客户端）",
            "========================================",
            "1. 双击本目录的「智美工作台.exe」即可启动（所有运行库与资源已统一收纳在 app 文件夹内，请勿删除或移动 app 目录）。",
            "2. 机构授权已在编译打包阶段内置；启动时会自动联网校验机构授权，认证通过后进入工作台。",
            "3. 首次使用请先登录电脑版个人微信和/或企业微信，在左侧「服务 -> 接口服务」填入个人 License 完成绑定即可接入 IM 服务端。",
            "4. AI 回复、大模型、生图与语音合成均由 IM 服务端统一提供，客户端内置虚拟声卡支持个人微信原生语音条发送。"
        });
        File.WriteAllText(Path.Combine(stageRoot, "使用说明.txt"), readme, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 3.6 Swap staging directory -> output\client
        if (Directory.Exists(outClient))
        {
            try
            {
                Directory.Delete(outClient, recursive: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[错误] 无法清理旧目录 {outClient}，请先关闭正在运行的 Client.exe。（{ex.Message}）");
                return 1;
            }
        }
        Directory.Move(stageRoot, outClient);

        // 3.7 Verify critical outputs
        string clientExe = Path.Combine(outClient, "app", "Client.exe");
        string clientPri = Path.Combine(outClient, "app", "Client.pri");
        string resourcesPri = Path.Combine(outClient, "app", "resources.pri");
        string ocrModel = Path.Combine(outClient, "app", "Assets", "OcrModels", "ch_PP-OCRv5_rec_mobile.onnx");

        if (!File.Exists(clientExe))
        {
            Console.Error.WriteLine("[错误] 未找到发布产物: " + clientExe);
            return 1;
        }
        if (!File.Exists(clientPri) && !File.Exists(resourcesPri))
        {
            Console.Error.WriteLine("[错误] 缺少 WinUI 资源索引文件 (Client.pri / resources.pri)。");
            return 1;
        }
        const long minMergedPriSizeBytes = 1_000_000;
        if (File.Exists(clientPri))
        {
            long priBytes = new FileInfo(clientPri).Length;
            if (priBytes < minMergedPriSizeBytes)
            {
                Console.Error.WriteLine($"[错误] Client.pri ({priBytes} 字节) 未合并 WindowsAppSDK 资源（正常约 2.5 MB，当前疑似来自非自包含编译），已中止打包以防启动崩溃。请清理 Client\\obj\\x64\\Release 后重新发布。");
                return 1;
            }
        }
        else if (File.Exists(resourcesPri))
        {
            long priBytes = new FileInfo(resourcesPri).Length;
            if (priBytes < minMergedPriSizeBytes)
            {
                Console.Error.WriteLine($"[错误] resources.pri ({priBytes} 字节) 未合并 WindowsAppSDK 资源，已中止打包以防启动崩溃。");
                return 1;
            }
        }
        if (!File.Exists(ocrModel))
        {
            Console.Error.WriteLine("[错误] 缺少本地 OCR 模型文件: " + ocrModel);
            return 1;
        }

        step2Sw.Stop();
        Console.WriteLine($"[完成] 后处理与产物校验耗时: {step2Sw.Elapsed.TotalSeconds:F2}s");

        if (noZip)
        {
            Console.WriteLine("[跳过] 已指定 --no-zip，跳过生成便携 ZIP 压缩包。");
            return 0;
        }

        // 3.8 100% ALL-CORE PARALLEL ZIP PACKAGING
        Console.WriteLine();
        Console.WriteLine($"[3/3] 正在调用全部 {Environment.ProcessorCount} 个 CPU 逻辑核心并行压缩便携 ZIP...");
        string tmpZip = outZip + ".tmp";
        TryDeleteFile(tmpZip);

        var zipSw = Stopwatch.StartNew();
        CreateParallelZip(outClient, tmpZip, zipRoot);
        if (File.Exists(outZip))
            File.Delete(outZip);
        File.Move(tmpZip, outZip);
        zipSw.Stop();

        double mb = new FileInfo(outZip).Length / (1024.0 * 1024.0);
        Console.WriteLine($"[OK] 并行 ZIP 打包完成: {outZip} ({mb:F1} MB, 耗时 {zipSw.Elapsed.TotalSeconds:F2}s, {Environment.ProcessorCount} 线程)");
        return 0;
    }

    private static string? FindLatestVcCrtX64Dir()
    {
        var roots = new[]
        {
            @"C:\Program Files\Microsoft Visual Studio",
            @"C:\Program Files (x86)\Microsoft Visual Studio"
        };

        var candidates = new List<string>();
        foreach (string vsRoot in roots)
        {
            if (!Directory.Exists(vsRoot)) continue;
            foreach (string yearDir in SafeEnumerateDirs(vsRoot))
            {
                foreach (string editionDir in SafeEnumerateDirs(yearDir))
                {
                    string msvcRedist = Path.Combine(editionDir, "VC", "Redist", "MSVC");
                    if (!Directory.Exists(msvcRedist)) continue;
                    foreach (string verDir in SafeEnumerateDirs(msvcRedist))
                    {
                        string x64Dir = Path.Combine(verDir, "x64");
                        if (!Directory.Exists(x64Dir)) continue;
                        foreach (string crtDir in SafeEnumerateDirs(x64Dir, "Microsoft.VC*.CRT"))
                        {
                            if (crtDir.Contains("onecore", StringComparison.OrdinalIgnoreCase)
                                || crtDir.Contains("spectre", StringComparison.OrdinalIgnoreCase))
                                continue;
                            candidates.Add(crtDir);
                        }
                    }
                }
            }
        }

        return candidates
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static bool BuildOrCopyLauncher(string launcherCs, string appIcon, string toolsCache, string targetExe)
    {
        string cscExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");

        string? cachedExe = string.IsNullOrEmpty(toolsCache)
            ? null
            : Path.Combine(toolsCache, "智美工作台.exe");

        string? launcherDir = !string.IsNullOrEmpty(launcherCs) ? Path.GetDirectoryName(launcherCs) : null;
        string? prebuiltLauncher = !string.IsNullOrEmpty(launcherDir)
            ? Path.Combine(launcherDir, "智美工作台.exe")
            : null;

        bool hasSource = !string.IsNullOrEmpty(launcherCs) && File.Exists(launcherCs);
        bool cacheValid = false;
        if (cachedExe != null && File.Exists(cachedExe))
        {
            if (!hasSource)
            {
                cacheValid = true;
            }
            else
            {
                DateTime cacheUtc = File.GetLastWriteTimeUtc(cachedExe);
                bool csOlder = File.GetLastWriteTimeUtc(launcherCs) <= cacheUtc;
                bool iconOlder = string.IsNullOrEmpty(appIcon) || !File.Exists(appIcon) || File.GetLastWriteTimeUtc(appIcon) <= cacheUtc;
                cacheValid = csOlder && iconOlder;
            }
        }

        if (cacheValid && cachedExe != null)
        {
            File.Copy(cachedExe, targetExe, overwrite: true);
            Console.WriteLine("[完成] 已复用缓存启动器: 智美工作台.exe");
            return true;
        }

        if (!hasSource && prebuiltLauncher != null && File.Exists(prebuiltLauncher))
        {
            if (cachedExe != null)
            {
                string? cacheDir = Path.GetDirectoryName(cachedExe);
                if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir);
                File.Copy(prebuiltLauncher, cachedExe, overwrite: true);
            }
            File.Copy(prebuiltLauncher, targetExe, overwrite: true);
            Console.WriteLine("[完成] 已复用预编译启动器: 智美工作台.exe");
            return true;
        }

        if (!hasSource || !File.Exists(cscExe))
        {
            Console.Error.WriteLine("[错误] 未找到 Launcher.cs / csc.exe，且无可用预编译启动器 智美工作台.exe。");
            return false;
        }

        string buildOut = cachedExe ?? targetExe;
        string? buildDir = Path.GetDirectoryName(buildOut);
        if (!string.IsNullOrEmpty(buildDir))
            Directory.CreateDirectory(buildDir);

        var psi = new ProcessStartInfo
        {
            FileName = cscExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/nologo");
        psi.ArgumentList.Add("/target:winexe");
        psi.ArgumentList.Add("/platform:x64");
        psi.ArgumentList.Add("/optimize+");
        psi.ArgumentList.Add("/utf8output");
        if (!string.IsNullOrEmpty(appIcon) && File.Exists(appIcon))
            psi.ArgumentList.Add($"/win32icon:{appIcon}");
        psi.ArgumentList.Add($"/out:{buildOut}");
        psi.ArgumentList.Add(launcherCs);

        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            if (!string.IsNullOrWhiteSpace(stdout)) Console.Error.WriteLine(stdout);
            if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr);
            return false;
        }

        if (cachedExe != null && !string.Equals(buildOut, targetExe, StringComparison.OrdinalIgnoreCase))
            File.Copy(buildOut, targetExe, overwrite: true);

        Console.WriteLine("[完成] 已编译并缓存根目录启动器: 智美工作台.exe");
        return true;
    }

    // ------------------------------------------------------------------
    // Parallel Standard PKZIP Writer (UTF-8 flag 0x0800, 100% CPU cores)
    // ------------------------------------------------------------------
    private sealed class ZipPreparedEntry
    {
        public byte[] NameBytes = Array.Empty<byte>();
        public byte[] Payload = Array.Empty<byte>();
        public uint Crc32;
        public uint UncompressedSize;
        public uint CompressedSize;
        public ushort Method;
        public ushort DosTime;
        public ushort DosDate;
        public uint LocalHeaderOffset;
    }

    private static void CreateParallelZip(string sourceDir, string destZip, string rootPrefix)
    {
        string normalizedSrc = Path.GetFullPath(sourceDir).TrimEnd('\\', '/');
        string[] files = Directory.GetFiles(normalizedSrc, "*", SearchOption.AllDirectories);
        if (files.Length >= ushort.MaxValue)
            throw new InvalidOperationException($"ZIP 文件数量超出标准格式上限 ({files.Length})。");

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var entries = new ZipPreparedEntry[files.Length];

        // Schedule largest files first so big .onnx/.dll assets run concurrently across all cores with zero tail latency
        int[] workOrder = Enumerable.Range(0, files.Length)
            .OrderByDescending(i => new FileInfo(files[i]).Length)
            .ToArray();

        Parallel.ForEach(
            Partitioner.Create(workOrder, EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            idx =>
            {
                string fullPath = files[idx];
                string rel = fullPath.Substring(normalizedSrc.Length + 1).Replace('\\', '/');
                string entryName = string.IsNullOrEmpty(rootPrefix) ? rel : rootPrefix + "/" + rel;
                byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);

                byte[] raw = File.ReadAllBytes(fullPath);
                if ((ulong)raw.LongLength >= uint.MaxValue)
                    throw new InvalidOperationException("单文件超过 4GB，超出标准 ZIP 上限: " + fullPath);

                uint crc = ComputeCrc32(raw);
                ToDosDateTime(File.GetLastWriteTime(fullPath), out ushort dosTime, out ushort dosDate);

                string ext = Path.GetExtension(fullPath);
                byte[] payload;
                ushort method;
                if (raw.Length == 0 || PreCompressedExts.Contains(ext))
                {
                    payload = raw;
                    method = 0; // Store
                }
                else
                {
                    using var ms = new MemoryStream(Math.Max(64, raw.Length / 2));
                    using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    {
                        ds.Write(raw, 0, raw.Length);
                    }

                    if (ms.Length < raw.Length)
                    {
                        payload = ms.ToArray();
                        method = 8; // Deflate
                    }
                    else
                    {
                        payload = raw;
                        method = 0; // Store if incompressible
                    }
                }

                entries[idx] = new ZipPreparedEntry
                {
                    NameBytes = nameBytes,
                    Payload = payload,
                    Crc32 = crc,
                    UncompressedSize = (uint)raw.Length,
                    CompressedSize = (uint)payload.Length,
                    Method = method,
                    DosTime = dosTime,
                    DosDate = dosDate
                };
            });

        using var fs = new FileStream(destZip, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 20);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            if (fs.Position >= uint.MaxValue)
                throw new InvalidOperationException("ZIP 压缩包体积超出标准 4GB 上限。");

            e.LocalHeaderOffset = (uint)fs.Position;
            bw.Write(0x04034b50u); // Local file header signature
            bw.Write((ushort)20);  // Version needed to extract (2.0)
            bw.Write((ushort)0x0800); // General purpose bit flag: UTF-8 filename
            bw.Write(e.Method);
            bw.Write(e.DosTime);
            bw.Write(e.DosDate);
            bw.Write(e.Crc32);
            bw.Write(e.CompressedSize);
            bw.Write(e.UncompressedSize);
            bw.Write((ushort)e.NameBytes.Length);
            bw.Write((ushort)0);   // Extra field length
            bw.Write(e.NameBytes);
            bw.Write(e.Payload);
            e.Payload = Array.Empty<byte>(); // Release memory immediately as we stream out
        }

        uint centralDirOffset = (uint)fs.Position;
        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            bw.Write(0x02014b50u); // Central file header signature
            bw.Write((ushort)20);  // Version made by (MS-DOS / Windows, 2.0)
            bw.Write((ushort)20);  // Version needed
            bw.Write((ushort)0x0800); // UTF-8 filename flag
            bw.Write(e.Method);
            bw.Write(e.DosTime);
            bw.Write(e.DosDate);
            bw.Write(e.Crc32);
            bw.Write(e.CompressedSize);
            bw.Write(e.UncompressedSize);
            bw.Write((ushort)e.NameBytes.Length);
            bw.Write((ushort)0);   // Extra length
            bw.Write((ushort)0);   // Comment length
            bw.Write((ushort)0);   // Disk number start
            bw.Write((ushort)0);   // Internal file attributes
            bw.Write(0x20u);       // External file attributes (Windows archive bit)
            bw.Write(e.LocalHeaderOffset);
            bw.Write(e.NameBytes);
        }

        uint centralDirSize = (uint)fs.Position - centralDirOffset;
        bw.Write(0x06054b50u); // End of central directory signature
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)entries.Length);
        bw.Write((ushort)entries.Length);
        bw.Write(centralDirSize);
        bw.Write(centralDirOffset);
        bw.Write((ushort)0);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        uint[] table = CrcTable;
        for (int i = 0; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static void ToDosDateTime(DateTime dt, out ushort dosTime, out ushort dosDate)
    {
        if (dt.Year < 1980) dt = new DateTime(1980, 1, 1);
        else if (dt.Year > 2107) dt = new DateTime(2107, 12, 31);
        dosTime = (ushort)(((dt.Hour & 0x1F) << 11) | ((dt.Minute & 0x3F) << 5) | ((dt.Second / 2) & 0x1F));
        dosDate = (ushort)((((dt.Year - 1980) & 0x7F) << 9) | ((dt.Month & 0x0F) << 5) | (dt.Day & 0x1F));
    }

    private static Dictionary<string, string> ParseOptions(string[] args, int startIdx)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = startIdx; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
                continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                dict[a] = args[i + 1];
                i++;
            }
            else
            {
                dict[a] = "true";
            }
        }
        return dict;
    }

    private static string RequireOpt(Dictionary<string, string> opts, string key)
    {
        if (!opts.TryGetValue(key, out string? val) || string.IsNullOrWhiteSpace(val))
            throw new ArgumentException("缺少必填参数: " + key);
        return val;
    }

    private static IEnumerable<string> SafeEnumerateDirs(string path, string pattern = "*")
    {
        try { return Directory.EnumerateDirectories(path, pattern); }
        catch { return Array.Empty<string>(); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
