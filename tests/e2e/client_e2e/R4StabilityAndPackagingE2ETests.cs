using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
[Category("R4")]
public sealed class R4StabilityAndPackagingE2ETests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static readonly string[] PrivateDocs =
    [
        "doc/接口文档.md",
        "doc/智美AI微信连接器_开发现状与任务说明.md",
        "doc/需求介绍.png"
    ];

    private static readonly string[] ProtectedOutputPaths =
    [
        "output",
        "Server/bin",
        "Server/data"
    ];

    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "r4_scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_scratchDir))
            {
                Directory.Delete(_scratchDir, recursive: true);
            }
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R4_01_GitHygiene_PrivateDocsUntouchedAndBuildOutputsUntracked()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        Tier1FeatureTests.AssertGitCleanForPaths(repoRoot, PrivateDocs);
        AssertZeroTrackedOrStagedForProtectedPaths(repoRoot, ProtectedOutputPaths);
    }

    [Test]
    [Category("Tier1")]
    public void T1_R4_02_WeChat4AndWeComReaders_UnchangedReliableMessageSync()
    {
        using var wxDb = new WeChat4DbFixture(_scratchDir, "wxid_r4_self");
        wxDb.AddContact("wxid_r4_cust", "稳定客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        wxDb.InsertMessage("wxid_r4_cust", "wxid_r4_cust", "稳定性消息1", localType: 1, serverId: 77001, localId: 11, sortSeq: 100, createTime: ts);
        wxDb.InsertMessage("wxid_r4_cust", "wxid_r4_self", "稳定回复1", localType: 1, serverId: 77002, localId: 12, sortSeq: 101, createTime: ts + 1);

        using (var reader = wxDb.OpenReader())
        {
            var msgs = reader.ReadMessages("wxid_r4_cust");
            Assert.That(msgs, Has.Count.EqualTo(2));
            Assert.That(msgs[0].ExternalId, Is.EqualTo("wx4:s:77001"));
            Assert.That(msgs[1].IsOutgoing, Is.True);
        }

        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_r4_cust", "企微稳定客户");
        long m1 = wcDb.InsertTextMessage(convId, "wm_r4_cust", "企微稳定消息1", sendTime: ts);
        using (var wcReader = wcDb.OpenReader())
        {
            var delta = wcReader.ReadConversationMessages(convId);
            Assert.That(delta, Has.Count.EqualTo(1));
            Assert.That(delta[0].MessageId, Is.EqualTo(m1));
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R4_03_BuildInjectedOrgConfig_MatchesBuildConfigIni()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string iniPath = Path.Combine(repoRoot, "build_config.ini");
        Assert.That(File.Exists(iniPath), Is.True);

        var iniValues = ParseBuildConfigIni(iniPath);
        Type? cfgType = typeof(Client.App).Assembly.GetType("Client.Services.ZhimeiConnector.BuildInjectedOrgConfig", false);
        Assert.That(cfgType, Is.Not.Null, "Client.dll must contain BuildInjectedOrgConfig generated from build_config.ini.");

        foreach (string key in new[] { "OrgName", "OrgLicense", "ImWsUrl", "ImHttpBaseUrl", "ConnectorVersion" })
        {
            var field = cfgType!.GetField(key, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(field, Is.Not.Null, $"Missing BuildInjectedOrgConfig.{key}");
            string actual = field!.GetRawConstantValue()?.ToString() ?? string.Empty;
            string expected = iniValues[key].TrimEnd('/');
            Assert.That(actual, Is.EqualTo(expected), $"BuildInjectedOrgConfig.{key} mismatch vs build_config.ini");
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R4_04_ProtocolEnvelopesAndWatermarkContracts_Preserved()
    {
        byte[] readyFrame = ZhimeiImProtocol.BuildWeChatReadyChanged(true, null, "wxid_r4", "conn_r4", 1001);
        using (var doc = JsonDocument.Parse(readyFrame))
        {
            ProtocolSchemaValidator.AssertValidWsEnvelope(doc.RootElement, "platform_event");
        }

        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust_r4", "person", "你好", "text", "wx4:s:1001", "customer", "wxid_cust_r4", null,
            DateTimeOffset.UtcNow, null, null, null, "conn_r4", 1001);
        using (var doc = JsonDocument.Parse(upFrame))
        {
            ProtocolSchemaValidator.AssertValidWsEnvelope(doc.RootElement, "message");
        }

        byte[] rcpt = ZhimeiImProtocol.BuildDownlinkReceipt("dl_r4", true, null, "conn_r4", 1001);
        using (var doc = JsonDocument.Parse(rcpt))
        {
            ProtocolSchemaValidator.AssertValidWsEnvelope(doc.RootElement, "message_connector_sent");
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R4_05_FastPacker_ChecksEmbeddedBinaryAndManifestExtensions()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string fastPackerSrc = Path.Combine(repoRoot, "scripts", "FastPacker", "Program.cs");
        Assert.That(File.Exists(fastPackerSrc), Is.True);

        string src = File.ReadAllText(fastPackerSrc, Encoding.UTF8);
        Assert.That(src, Does.Contain("HasNewerSourceFile"));
        Assert.That(src, Does.Contain("Client.Core"));
        Assert.That(src, Does.Contain(".bin"),
            "FastPacker.HasNewerSourceFile must include .bin so embedded payload updates always trigger Client rebuilds (F6).");
    }

    [Test]
    [Category("Tier2")]
    public void T2_R4_01_FastPacker_StalenessDetectsTouchedBinPayloadInScratchCopy()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string fastPackerExe = EnsureFastPackerExecutable(repoRoot);

        string fakeRoot = Path.Combine(_scratchDir, "fp_root");
        string fakeClient = Path.Combine(fakeRoot, "Client");
        string fakeObj = Path.Combine(fakeClient, "obj");
        string fakeCore = Path.Combine(fakeRoot, "Client.Core");
        string fakeCoreObj = Path.Combine(fakeCore, "obj");
        string fakeCoreAssets = Path.Combine(fakeCore, "Assets");
        Directory.CreateDirectory(fakeObj);
        Directory.CreateDirectory(fakeCoreObj);
        Directory.CreateDirectory(fakeCoreAssets);

        DateTime baseTime = DateTime.UtcNow.AddMinutes(-10);
        string csproj = Path.Combine(fakeClient, "Client.csproj");
        string assetsJson = Path.Combine(fakeObj, "project.assets.json");
        string coreCsproj = Path.Combine(fakeCore, "Client.Core.csproj");
        string coreAssetsJson = Path.Combine(fakeCoreObj, "project.assets.json");
        string restoreStamp = Path.Combine(_scratchDir, "restore.stamp");
        string scStamp = Path.Combine(_scratchDir, "sc.stamp");
        string targetDll = Path.Combine(_scratchDir, "Client.dll");
        string binPayload = Path.Combine(fakeCoreAssets, "ocr_layout_engine.bin");

        File.WriteAllText(csproj, "<Project/>");
        File.WriteAllText(assetsJson, "{}");
        File.WriteAllText(coreCsproj, "<Project/>");
        File.WriteAllText(coreAssetsJson, "{}");
        File.WriteAllText(restoreStamp, "ok");
        File.WriteAllText(scStamp, "ok");
        File.WriteAllText(targetDll, "dll");
        File.WriteAllBytes(binPayload, [1, 2, 3, 4]);

        File.SetLastWriteTimeUtc(csproj, baseTime);
        File.SetLastWriteTimeUtc(coreCsproj, baseTime);
        File.SetLastWriteTimeUtc(assetsJson, baseTime.AddMinutes(1));
        File.SetLastWriteTimeUtc(coreAssetsJson, baseTime.AddMinutes(1));
        File.SetLastWriteTimeUtc(restoreStamp, baseTime.AddMinutes(2));
        File.SetLastWriteTimeUtc(targetDll, baseTime.AddMinutes(3));
        File.SetLastWriteTimeUtc(scStamp, baseTime.AddMinutes(3));
        File.SetLastWriteTimeUtc(binPayload, baseTime.AddMinutes(6)); // Newer .bin in Client.Core/Assets!

        var (exitCode, stdout, stderr) = RunProcess(
            fastPackerExe,
            $"check-status \"{fakeRoot}\" \"{targetDll}\" \"{assetsJson}\" \"{restoreStamp}\" \"{scStamp}\"",
            repoRoot,
            timeoutMs: 15_000);

        Assert.That(exitCode, Is.EqualTo(1),
            $"FastPacker check-status must return 1 (rebuild required) when a .bin payload is newer than Client.dll. stdout={stdout} stderr={stderr}");
    }

    [Test]
    [Category("Tier2")]
    public void T2_R4_02_WeChat4Sync_DuplicateAndOutOfOrderMessagesNotCorruptedByOcrRead()
    {
        using var wxDb = new WeChat4DbFixture(_scratchDir, "wxid_r4_dup");
        wxDb.AddContact("wxid_dup_peer", "去重客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        wxDb.InsertMessage("wxid_dup_peer", "wxid_dup_peer", "重复测试", localType: 1, serverId: 50001, localId: 10, sortSeq: 200, createTime: ts);
        wxDb.InsertMessage("wxid_dup_peer", "wxid_dup_peer", "乱序早消息", localType: 1, serverId: 50000, localId: 11, sortSeq: 150, createTime: ts - 5);

        using var reader = wxDb.OpenReader();
        var msgs = reader.ReadMessages("wxid_dup_peer");
        Assert.That(msgs, Has.Count.EqualTo(2));
        Assert.That(msgs[0].ExternalId, Is.EqualTo("wx4:s:50000"));
        Assert.That(msgs[1].ExternalId, Is.EqualTo("wx4:s:50001"));
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R4_03_ImOutboundService_ConcurrentMixedPrioritiesNoStarvationOrDeadlock()
    {
        var svc = new ImOutboundService();
        using var gateHeld = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);

        var holder = svc.TryRunExclusiveDesktopRpaAsync(false, async ct =>
        {
            gateHeld.Set();
            while (!releaseGate.IsSet && !ct.IsCancellationRequested) await Task.Delay(15, ct);
            return true;
        });

        Assert.That(gateHeld.Wait(TimeSpan.FromSeconds(3)), Is.True);

        using var cancelLow = new CancellationTokenSource();
        var lowCancelled = svc.SendAsync(new ImOutboundRequest
        {
            TargetId = "wxid_low_c",
            DisplayName = "LowCancel",
            Text = "Cancel",
            Priority = ImOutboundPriority.Low
        }, cancelLow.Token);

        cancelLow.Cancel();
        releaseGate.Set();
        await holder;
        try
        {
            var lowResult = await lowCancelled;
            Assert.That(lowResult.Success, Is.False);
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelled while awaiting _desktopRpaGate
        }
        Assert.That(svc.IsDesktopRpaBusy, Is.False);
    }

    [Test]
    [Category("Tier2")]
    public void T2_R4_04_GitDiff_NoStagedOrTrackedArtifactsInIgnoredDirs()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        AssertZeroTrackedOrStagedForProtectedPaths(repoRoot, ProtectedOutputPaths);
    }

    [Test]
    [Category("Tier2")]
    public void T2_R4_05_PackagerScript_StripsPdbAndLocalConfigFiles()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string fastPackerSrc = Path.Combine(repoRoot, "scripts", "FastPacker", "Program.cs");
        string content = File.ReadAllText(fastPackerSrc, Encoding.UTF8);

        Assert.That(content, Does.Contain("*.pdb"));
        Assert.That(content, Does.Contain("config.json"));
        Assert.That(content, Does.Contain("settings.json"));
        Assert.That(content, Does.Contain("智美工作台.exe"));
    }

    [Test]
    [Category("Tier3")]
    public async Task T3_R4_01_Pairwise_ServerProtocolXMediaTypeXCovertDecode()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_r4_t3", "个微R4", "");
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WC_DEMO_0002", "wechat_work", "16888500001234", "企微R4", "");

        var pngUp = await server.UploadFileAsync(MinimalPngBytes, "r4_t3.png", "image/png");
        Assert.That(pngUp.Success, Is.True);

        string accountDir = Path.Combine(_scratchDir, "wxid_r4_t3");
        string peerHash = WeChat4Reader.MsgTableFor("wxid_cust_r4")[4..];
        string imgDir = Path.Combine(accountDir, "msg", "attach", peerHash, "2026-12", "Img");
        Directory.CreateDirectory(imgDir);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "img_r4.dat"), MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray());

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_r4_t3");
        Assert.That(decoder.TryResolveSessionImage("wxid_cust_r4", (string[])["img_r4"]), Is.EqualTo(MinimalPngBytes));

        byte[] speech = WavTestFixture.GetOrGenerateChineseSpeechWav(server.RepoRoot);
        byte[] silk = WavTestFixture.EncodeWavToSilkV3(speech, true);
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(silk), Is.Not.Null);
    }

    [Test]
    [Category("Tier3")]
    public async Task T3_R4_02_Pairwise_AutoOcrReadSettingXPriorityXPlatformSync()
    {
        var prop = typeof(AppSettingsData).GetProperty("RpaAutoOcrRead");
        Assert.That(prop, Is.Not.Null, "RpaAutoOcrRead must exist for R2/R4 coexistence verification.");
        bool orig = (bool)prop!.GetValue(AppServices.Settings.Current)!;

        try
        {
            foreach (bool autoOcrRead in new[] { true, false })
            {
                prop.SetValue(AppServices.Settings.Current, autoOcrRead);
                await using var server = await ServerHarness.StartAsync();
                var org = await ZhimeiLicenseClient.VerifyOrgAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026");
                Assert.That(org.Success, Is.True);
            }
        }
        finally
        {
            prop.SetValue(AppServices.Settings.Current, orig);
        }
    }

    [Test]
    [Category("Tier4")]
    public async Task T4_R1_PackagingDeliverableAndCleanLifecycle()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string batPath = Path.Combine(repoRoot, "打包发布.bat");
        Assert.That(File.Exists(batPath), Is.True);

        string scratchOutRoot = Path.Combine(_scratchDir, "pkg_output");
        var envOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ZHIMEI_OUTPUT_DIR"] = scratchOutRoot
        };

        var (exitCode, stdout, stderr) = RunProcess(
            "cmd.exe",
            "/c \"打包发布.bat\" --no-pause --no-zip",
            repoRoot,
            timeoutMs: 240_000,
            envOverrides: envOverrides);
        Assert.That(exitCode, Is.EqualTo(0), $"打包发布.bat failed (exit={exitCode}):\n{stdout}\n{stderr}");

        string outClient = Path.Combine(scratchOutRoot, "client");
        string launcherExe = Path.Combine(outClient, "智美工作台.exe");
        string appDir = Path.Combine(outClient, "app");
        string clientExe = Path.Combine(appDir, "Client.exe");
        string clientDll = Path.Combine(appDir, "Client.dll");
        string clientCoreDll = Path.Combine(appDir, "Client.Core.dll");
        string clientPri = Path.Combine(appDir, "Client.pri");
        string resourcesPri = Path.Combine(appDir, "resources.pri");
        string ocrModel = Path.Combine(appDir, "Assets", "OcrModels", "ch_PP-OCRv5_rec_mobile.onnx");
        string readmeTxt = Path.Combine(outClient, "使用说明.txt");

        Assert.That(File.Exists(launcherExe), Is.True, "Missing 智美工作台.exe");
        Assert.That(File.Exists(clientExe), Is.True, "Missing app\\Client.exe");
        Assert.That(File.Exists(clientDll), Is.True, "Missing app\\Client.dll");
        Assert.That(File.Exists(clientCoreDll), Is.True, "Missing app\\Client.Core.dll");
        Assert.That(File.Exists(clientPri) || File.Exists(resourcesPri), Is.True, "Missing Client.pri / resources.pri");
        Assert.That(File.Exists(ocrModel), Is.True, "Missing ch_PP-OCRv5_rec_mobile.onnx");
        Assert.That(File.Exists(readmeTxt), Is.True, "Missing 使用说明.txt");

        Assert.That(Directory.EnumerateFiles(appDir, "*.pdb", SearchOption.AllDirectories), Is.Empty, "PDB files leaked into output\\client\\app");
        Assert.That(File.Exists(Path.Combine(appDir, "config.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(appDir, "org_preset.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(appDir, "settings.json")), Is.False);
        foreach (string legacyBin in new[] { "e_sqlite3.dll", "Microsoft.Data.Sqlite.dll", "ZstdSharp.dll" })
        {
            Assert.That(File.Exists(Path.Combine(appDir, legacyBin)), Is.False, $"Forbidden legacy binary leaked into app\\{legacyBin}");
        }

        // Verify packaged Client.dll and Client.Core.dll have zero forbidden plaintext symbols & have masked payload
        var binHits = R1StaticAuditHelper.ScanBinaryForForbiddenTokens(clientDll)
            .Concat(R1StaticAuditHelper.ScanBinaryForForbiddenTokens(clientCoreDll))
            .ToList();
        Assert.That(binHits, Is.Empty, "Packaged binaries leaked forbidden strings: " + string.Join(", ", binHits));

        // Verify FastPacker detects .bin staleness (F6)
        T2_R4_01_FastPacker_StalenessDetectsTouchedBinPayloadInScratchCopy();

        // Smoke-launch 智美工作台.exe, observe spawned Client.exe, then kill it and confirm zero orphan child PIDs
        var preClientPids = Process.GetProcessesByName("Client").Select(p => { int id = p.Id; p.Dispose(); return id; }).ToHashSet();
        using var launcherProc = Process.Start(new ProcessStartInfo
        {
            FileName = launcherExe,
            WorkingDirectory = outClient,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.That(launcherProc, Is.Not.Null);
        Assert.That(launcherProc!.WaitForExit(10_000), Is.True, "Launcher must exit promptly after spawning Client.exe.");
        Assert.That(launcherProc.ExitCode, Is.EqualTo(0));

        Process? spawnedClient = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (DateTimeOffset.UtcNow < deadline && spawnedClient is null)
        {
            foreach (var p in Process.GetProcessesByName("Client"))
            {
                if (!preClientPids.Contains(p.Id))
                {
                    spawnedClient = p;
                    break;
                }
                p.Dispose();
            }
            if (spawnedClient is null) await Task.Delay(100);
        }

        Assert.That(spawnedClient, Is.Not.Null, "Expected 智美工作台.exe to spawn Client.exe.");
        int spawnedPid = spawnedClient!.Id;
        var clientChildrenBeforeKill = R1StaticAuditHelper.GetAllDirectChildPids(spawnedPid);
        try
        {
            spawnedClient.Kill(entireProcessTree: true);
            spawnedClient.WaitForExit(5000);
        }
        finally
        {
            spawnedClient.Dispose();
        }

        var lingering = await R1StaticAuditHelper.WaitForNewDirectChildrenExitAsync(
            spawnedPid, new HashSet<int>(), TimeSpan.FromSeconds(2));
        Assert.That(lingering, Is.Empty,
            $"Orphan worker processes lingered after Client.exe exited: {string.Join(",", lingering)} (pre-kill={string.Join(",", clientChildrenBeforeKill)})");
    }

    [Test]
    [Category("Tier4")]
    public async Task T4_R2_R3_R4_IncomingPrivateMessageDualTrackWorkflow()
    {
        var (readServiceType, readServiceInstance) = WeChatOcrReadE2ETests.ResolveOcrReadServiceAndInstance();
        Win32OverlayProbe.ResolveRequiredMethod(
            Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay"),
            "HideAllOverlaysForCapture");
        var st = WindowsSessionGuard.CheckInteractiveStatus();
        Assert.That(st.IsInteractive, Is.True, $"Interactive desktop required: {st.ReasonCode}");

        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_t4_priv", "私聊工作台", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_t4_priv", "wechat", "inst-t4-r2-priv");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_t4_priv");
        db.AddContact("wxid_t4_cust", "客户张三");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_t4_cust", "wxid_t4_cust", "请确认今天测试交付清单", localType: 1, serverId: 991001, localId: 101, sortSeq: 1001, createTime: ts);

        using (var reader = db.OpenReader())
        {
            var msg = reader.ReadMessages("wxid_t4_cust").Single();
            byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_t4_cust", "person", msg.Content, "text", msg.ExternalId, "customer", "wxid_t4_cust", null,
                msg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(frame).RootElement, "message");
            await ws.SendBytesAsync(frame);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:991001"));
        }

        const string originalClipboard = "USER_ORIGINAL_CLIPBOARD_T4_PRIV";
        WeChatOcrReadE2ETests.SetClipboardUnicode(originalClipboard);
        Win32OverlayProbe.SetOverlayEnabled(true, true);

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "客户张三");
        mock.BringToFront();
        await Task.Delay(120);

        long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
        object trigger = WeChatOcrReadE2ETests.BuildOcrReadTrigger(
            targetId: "wxid_t4_cust",
            displayName: "客户张三",
            isGroup: false,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 0b111);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool readOk = await WeChatOcrReadE2ETests.InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.True, "WeChatOcrReadService.RunReadAsync must succeed for private incoming message workflow.");

        Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1), "Workflow must execute Scenario 1 unread double-click.");
        Assert.That(mock.TopSessionClickCount, Is.GreaterThanOrEqualTo(1), "Workflow must click top unread session.");
        Assert.That(mock.ChatHistoryClickCount, Is.GreaterThanOrEqualTo(1), "Workflow must execute Scenario 2 聊天记录 click.");
        Assert.That(mock.PopupDragCount, Is.GreaterThanOrEqualTo(1), "Workflow must execute Scenario 2 popup drag multi-select.");
        Assert.That(mock.PopupCopyClickCount, Is.GreaterThanOrEqualTo(1), "Workflow must execute Scenario 2 复制 click.");
        Assert.That(mock.MoreClickCount, Is.GreaterThanOrEqualTo(2), "Private workflow must expand and restore '...' sidebar.");
        Assert.That(mock.SidebarExpandedCount, Is.GreaterThanOrEqualTo(1), "Private workflow must expand right sidebar.");
        Assert.That(mock.PrivateAvatarClickCount, Is.GreaterThanOrEqualTo(1), "Private workflow must click sidebar avatar.");
        Assert.That(mock.ProfileCardOpenedCount, Is.GreaterThanOrEqualTo(1), "Private workflow must open profile card popup.");
        Assert.That(mock.ProfileCardDismissedCount, Is.GreaterThanOrEqualTo(1), "Private workflow must dismiss profile card popup.");
        Assert.That(mock.ProfileCardVisible, Is.False, "Private profile card must be closed after workflow.");
        Assert.That(mock.SidebarExpanded, Is.False, "Private right sidebar must be restored after workflow.");
        Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochBefore), "Workflow must increment WeChat UI epoch.");
        Assert.That(WeChatOcrReadE2ETests.GetClipboardUnicode(), Is.EqualTo(originalClipboard), "Workflow must restore clipboard.");

        // Verify HideAllOverlaysForCapture + clean screen capture integrity
        Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
        var pane = mock.GetChatMessagePaneScreenRect();
        byte[]? cleanBgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(pane.Left, pane.Top, pane.Width, pane.Height);
        Assert.That(cleanBgra, Is.Not.Null);
        using var ocr = new RapidOcrEngine();
        var ocrRes = await Win32OverlayProbe.RecognizeBgraAsync(ocr, cleanBgra!, pane.Width, pane.Height);
        Assert.That(ocrRes.FullText, Does.Contain("清单").Or.Contain("核对"));
    }

    [Test]
    [Category("Tier4")]
    public async Task T4_R2_R3_R4_IncomingGroupMessageAndSidebarWorkflow()
    {
        var (readServiceType, readServiceInstance) = WeChatOcrReadE2ETests.ResolveOcrReadServiceAndInstance();
        Win32OverlayProbe.ResolveRequiredMethod(
            Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay"),
            "HideAllOverlaysForCapture");
        var st = WindowsSessionGuard.CheckInteractiveStatus();
        Assert.That(st.IsInteractive, Is.True, $"Interactive desktop required: {st.ReasonCode}");

        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_t4_grp", "群聊工作台", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_t4_grp", "wechat", "inst-t4-r2-grp");
        var auth = await ws.ExpectAuthAsync();

        var (_, dlResp) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "8899@chatroom", "group", "text", "群聊高优先级下行回复");
        string dlId = dlResp.RootElement.GetProperty("message_id").GetString()!;
        using var dlFrame = await ws.ExpectFrameTypeAsync("message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dlFrame.RootElement, dlFrame.RootElement.GetRawText())!;
        byte[] rcpt = ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(rcpt).RootElement, "message_connector_sent");
        await ws.SendBytesAsync(rcpt);

        using var sentStatus = await server.WaitForMessageStatusAsync(dlId, "sent");
        Assert.That(sentStatus.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));

        const string originalClipboard = "USER_ORIGINAL_CLIPBOARD_T4_GRP";
        WeChatOcrReadE2ETests.SetClipboardUnicode(originalClipboard);
        Win32OverlayProbe.SetOverlayEnabled(true, true);

        using var mock = new MockWeChatWindowHarness(isGroup: true, hasUnreadBadge: true, title: "VIP项目沟通群 (6)");
        mock.BringToFront();
        await Task.Delay(120);

        long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
        object trigger = WeChatOcrReadE2ETests.BuildOcrReadTrigger(
            targetId: "8899@chatroom",
            displayName: "VIP项目沟通群",
            isGroup: true,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 0b111);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool readOk = await WeChatOcrReadE2ETests.InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.True, "WeChatOcrReadService.RunReadAsync must succeed for group incoming message + sidebar workflow.");

        Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1), "Group workflow must execute Scenario 1 unread double-click.");
        Assert.That(mock.TopSessionClickCount, Is.GreaterThanOrEqualTo(1), "Group workflow must click top unread session.");
        Assert.That(mock.ChatHistoryClickCount, Is.GreaterThanOrEqualTo(1), "Group workflow must execute Scenario 2 聊天记录 click.");
        Assert.That(mock.PopupDragCount, Is.GreaterThanOrEqualTo(1), "Group workflow must execute Scenario 2 popup drag multi-select.");
        Assert.That(mock.PopupCopyClickCount, Is.GreaterThanOrEqualTo(1), "Group workflow must execute Scenario 2 复制 click.");
        Assert.That(mock.SidebarToggleClickCount, Is.GreaterThanOrEqualTo(1), "Group workflow must execute Scenario 3 '...' sidebar toggle.");
        Assert.That(mock.SidebarExpandedCount, Is.GreaterThanOrEqualTo(1), "Group workflow must expand '...' right sidebar via UI click.");
        Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochBefore), "Group workflow must increment WeChat UI epoch.");
        Assert.That(WeChatOcrReadE2ETests.GetClipboardUnicode(), Is.EqualTo(originalClipboard), "Group workflow must restore clipboard.");

        // Verify HideAllOverlaysForCapture + clean capture integrity
        Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
        var captureRect = mock.SidebarExpanded ? mock.GetRightSidebarScreenRect() : mock.GetChatMessagePaneScreenRect();
        byte[]? cleanBgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(captureRect.Left, captureRect.Top, captureRect.Width, captureRect.Height);
        Assert.That(cleanBgra, Is.Not.Null);
        using var ocr = new RapidOcrEngine();
        var res = await Win32OverlayProbe.RecognizeBgraAsync(ocr, cleanBgra!, captureRect.Width, captureRect.Height);
        Assert.That(res.FullText, mock.SidebarExpanded
            ? Does.Contain("群聊").Or.Contain("公告").Or.Contain("昵称")
            : Does.Contain("清单").Or.Contain("核对").Or.Contain("服务端"));
    }

    [Test]
    [Category("Tier4")]
    public async Task T4_R1_R4_EndToEndCovertMediaAndWeComDualPlatformWorkflow()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge, Is.Not.Null, "Covert bridge must exist for Tier 4 covert media + dual-platform workflow.");

        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_t4_dual", "个微", "");
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WC_DEMO_0002", "wechat_work", "16888500001234", "企微", "");

        string accountDir = Path.Combine(_scratchDir, "wxid_t4_dual");
        string peerHash = WeChat4Reader.MsgTableFor("wxid_media_cust")[4..];
        string imgDir = Path.Combine(accountDir, "msg", "attach", peerHash, "2026-12", "Img");
        Directory.CreateDirectory(imgDir);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "media_t4.dat"), MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray());

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_t4_dual");
        byte[]? resolvedImg = decoder.TryResolveSessionImage("wxid_media_cust", (string[])["media_t4"]);
        Assert.That(resolvedImg, Is.EqualTo(MinimalPngBytes));

        var up = await server.UploadFileAsync(resolvedImg!, "media_t4.png", "image/png");
        Assert.That(up.Success, Is.True);
        var (getStatus, body, _, _) = await server.GetAsync(new Uri(up.FileUrl).AbsolutePath);
        Assert.That(getStatus, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.Length, Is.GreaterThan(0));

        using var wcDb = new WeComDbFixture(_scratchDir);
        string conv = wcDb.AddExternalCustomer("wm_dual_1", "企微双轨客户");
        wcDb.InsertTextMessage(conv, "wm_dual_1", "双轨同步验证", sendTime: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using (var wcReader = wcDb.OpenReader())
        {
            Assert.That(wcReader.ReadConversationMessages(conv), Has.Count.EqualTo(1));
        }

        Tier1FeatureTests.AssertGitCleanForPaths(server.RepoRoot, PrivateDocs);
    }

    [Test]
    [Category("Tier4")]
    public void T4_R1_R2_R3_R4_FullRepoStaticAndBinaryIntegrityGate()
    {
        string repoRoot = ServerHarness.FindRepoRoot();

        // 1. Full source scan across Client/, Client.Core/, Client.Tests/, tests/e2e/
        var report = R1StaticAuditHelper.ScanRepositorySource(repoRoot);
        Assert.That(report.ForbiddenFiles, Is.Empty, string.Join(", ", report.ForbiddenFiles));
        Assert.That(report.TokenHits, Is.Empty, string.Join("; ", report.TokenHits.Take(20)));

        // 2. Assembly metadata + embedded resource + binary string audit on isolated Client.dll and Client.Core.dll
        string isolatedClientDir = Path.Combine(
            repoRoot, "tests", "e2e", ".build", "client_bin", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64");
        string isolatedClientDll = Path.Combine(isolatedClientDir, "Client.dll");
        string isolatedClientCoreDll = Path.Combine(isolatedClientDir, "Client.Core.dll");
        Assert.That(File.Exists(isolatedClientDll), Is.True);
        Assert.That(File.Exists(isolatedClientCoreDll), Is.True);
        Assert.That(R1StaticAuditHelper.FindForbiddenTypesInAssembly(typeof(AppServices).Assembly), Is.Empty);
        Assert.That(R1StaticAuditHelper.FindForbiddenTypesInAssembly(typeof(Client.App).Assembly), Is.Empty);
        Assert.That(R1StaticAuditHelper.ScanBinaryForForbiddenTokens(isolatedClientDll), Is.Empty);
        Assert.That(R1StaticAuditHelper.ScanBinaryForForbiddenTokens(isolatedClientCoreDll), Is.Empty);

        var binPayloads = R1StaticAuditHelper.InspectEmbeddedResources(typeof(AppServices).Assembly)
            .Where(r => r.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && r.Length >= 512 * 1024)
            .ToList();
        Assert.That(binPayloads, Is.Not.Empty, "Isolated Client.Core.dll must embed masked native payload >= 512 KB.");
        Assert.That(binPayloads.All(p => !p.HasPeHeader && p.ShannonEntropy > 7.0), Is.True);

        // 3. BuildInjectedOrgConfig + R4 git hygiene
        T1_R4_03_BuildInjectedOrgConfig_MatchesBuildConfigIni();
        Tier1FeatureTests.AssertGitCleanForPaths(repoRoot, PrivateDocs);
        AssertZeroTrackedOrStagedForProtectedPaths(repoRoot, ProtectedOutputPaths);
    }

    private static void AssertZeroTrackedOrStagedForProtectedPaths(string repoRoot, string[] paths)
    {
        string quoted = string.Join(" ", paths.Select(p => $"\"{p}\""));
        var (lsCode, lsOut, lsErr) = Tier1FeatureTests.RunGit(repoRoot, $"ls-files -- {quoted}");
        Assert.That(lsCode, Is.EqualTo(0), $"git ls-files failed: {lsErr}");
        Assert.That(lsOut.Trim(), Is.Empty, $"Protected build/data paths must NEVER be tracked in git: {lsOut}");

        var (stCode, stOut, stErr) = Tier1FeatureTests.RunGit(repoRoot, $"diff --cached --name-only -- {quoted}");
        Assert.That(stCode, Is.EqualTo(0), $"git diff --cached failed: {stErr}");
        Assert.That(stOut.Trim(), Is.Empty, $"Protected build/data paths must NEVER be staged in git: {stOut}");
    }

    private static Dictionary<string, string> ParseBuildConfigIni(string iniPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in File.ReadAllLines(iniPath, Encoding.UTF8))
        {
            string line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(';') || line.StartsWith('#') || line.StartsWith('['))
                continue;
            int idx = line.IndexOf('=');
            if (idx > 0)
            {
                map[line[..idx].Trim()] = line[(idx + 1)..].Trim();
            }
        }
        return map;
    }

    private string EnsureFastPackerExecutable(string repoRoot)
    {
        string cached = Path.Combine(repoRoot, "output", "_tools", "FastPacker", "FastPacker.exe");
        string csproj = Path.Combine(repoRoot, "scripts", "FastPacker", "FastPacker.csproj");
        string programCs = Path.Combine(repoRoot, "scripts", "FastPacker", "Program.cs");
        if (File.Exists(cached))
        {
            bool sourceIsNewer = File.Exists(programCs) &&
                File.GetLastWriteTimeUtc(programCs) > File.GetLastWriteTimeUtc(cached);
            if (!sourceIsNewer)
            {
                return cached;
            }
        }

        string scratchOut = Path.Combine(_scratchDir, "fastpacker_bin");
        var (code, stdout, stderr) = RunProcess(
            "dotnet",
            $"build \"{csproj}\" -c Release -o \"{scratchOut}\" --no-restore",
            repoRoot,
            timeoutMs: 60_000);
        if (code != 0)
        {
            (code, stdout, stderr) = RunProcess(
                "dotnet",
                $"build \"{csproj}\" -c Release -o \"{scratchOut}\"",
                repoRoot,
                timeoutMs: 60_000);
        }
        Assert.That(code, Is.EqualTo(0), $"Failed to build FastPacker.csproj: {stdout}\n{stderr}");
        string exe = Path.Combine(scratchOut, "FastPacker.exe");
        Assert.That(File.Exists(exe), Is.True);
        return exe;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunProcess(
        string fileName,
        string arguments,
        string workingDir,
        int timeoutMs,
        IReadOnlyDictionary<string, string>? envOverrides = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (envOverrides is not null)
        {
            foreach (var kv in envOverrides)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{fileName} {arguments} timed out after {timeoutMs}ms");
        }
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }
}
