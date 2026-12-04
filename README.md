# 智美工作台 / 智美 AI 微信连接器 (`weixinORC`)

前后端解耦的双端微信 IM 连接器与独立 Go 联调服务端：
- **核心业务与界面客户端 (`Client.Core/` + `Client/`, WinUI 3 / .NET 10 x64)**：面向个人微信（4.x）与企业微信（4.x/5.x）提供 **标准直连 / 机构授权双模式接入**、**独立加密原生数据读取引擎（纯 JSON 共享内存 IPC）**、**统一独立聊窗池 + 多企业 OCR/RPA 自动收发**、**3 步视觉 OCR 自动读取与 30fps SkiaSharp 动效遮罩**、**内置 VB-CABLE 原生绿色语音条发送** 及 **OCR 自动通过好友**；支持一键导出项目外层干净独立源码工程（`e:\AllProject\weixinORC_clean`，以预编译去符号 `Client.Core.dll` 交付核心逻辑）。
- **独立 Go 模拟服务端 (`Server/`)**：零第三方依赖标准库实现，集成两级 License 台账、IM WebSocket 协议、媒体上传下载以及多模态 Agent 联调台，便于无外部测试环境时本地全链路回归。

> **详细研发与协议对齐文档**：[doc/系统架构与使用说明.md](doc/系统架构与使用说明.md)

---

## 一、接入模式与快速联调

### 方式 A：直接接入甲方 IM 测试 / 生产服务端（当前默认配置）
当前 [build_config.ini](build_config.ini) 已配置为 **标准直连模式**（`OrgLicense=` 留空，`ImWsUrl=wss://dev.zhimeiai.net/api-im/platform/ws`，`ImHttpBaseUrl=https://dev.zhimeiai.net/api-im`，**已完成真实测试环境握手、联系人全量同步及上下行消息联调**）：
1. 双击根目录 **`启动客户端.bat`** 或打包成品 `output\client\智美工作台.exe` → **跳过机构认证页，直接进入工作台**；
2. 切到左侧 **「连接器」** 页，填入后台分配的 `third_account_id` 与 `Connector Key` 保存并启动，即可建立 WS 连接；上行 `avatar_url` 直接透传微信原生 `wx.qlogo.cn` 链接（不二次上传头像），`/files/upload` 仅用于聊天图片/语音/视频/文件附件。

### 方式 B：使用本地 `Server/` 模拟 IM 与多模态 Agent（两级 License 模式）
1. 将根目录 `build_config.ini` 改为本地地址与机构授权：`OrgLicense=ORG_ZHIMEI_TEST_2026`、`ImWsUrl=ws://127.0.0.1:18080/platform/ws`、`ImHttpBaseUrl=http://127.0.0.1:18080`；
2. 双击 **`启动模拟服务端.bat`** → 自动编译 `Server\bin\zhimei-mock-im.exe` 并打开控制台 `http://127.0.0.1:18080/`（预置 `ORG_ZHIMEI_TEST_2026` 与双端测试 License）；
3. 运行 **`启动客户端.bat --rebuild`** → 弹出横向紧凑机构认证窗，校验通过后进入工作台绑定测试 License 即可联调内置多模态 Agent。

---

## 二、核心能力

### 1. 双模式接入与安全隔离架构
- **编译期双模式切换 (`OrgAuthPage` / 直连模式)**：`OrgLicense` 非空时启用 `700×360` 横向机构认证门禁与运行期巡检；`OrgLicense` 留空时跳过 `/api/v1/license/*`，直接按标准 WS Query 接入。
- **独立加密原生引擎 + 零 SQLite C# 层**：底层解析与媒体解码已封装于内嵌 ChaCha20 掩码二进制 `Client.Core/Assets/ocr_layout_engine.bin`，通过 `OcrFrameRuntimeBridge` 经加密共享内存向 C# 返回 UTF-8 JSON；C# 源码与产物零 `SqliteConnection`、零 `Microsoft.Data.Sqlite`、零 `ZstdSharp`、零明文解密代码。

### 2. 微信 / 企微四视图工作台与统一外发管线
- **四视图实时监控与 `LocalWorkbenchStore`**：支持个微个人/群聊、企微多企业个人/群聊实时同步、192×192 九宫格群头像合成与快速检索；本地工作台存档使用线程安全原子 `workbench.json` + `.bak` + SHA256 `media\` 目录。
- **全局唯一外发锁 + 独立聊窗池 (`ImOutboundService` + `StandaloneChatWindowPool`)**：高优先级外发自动弹出并按真实会话键精确复用双端独立聊天窗（LRU 默认 15 个），发前建立水位、发后确权并接入 `OutboundEchoTracker` 精准防回流（同时兼容手机端本人发消息同步）。
- **内置虚拟声卡 + 语音转文字**：随包内置微软签名 `VB-CABLE` 驱动，自动切麦灌流发送微信原生绿色语音条并秒级还原默认设备；内置客户端离线语音转文字引擎。

### 3. 3 步视觉 OCR 自动读取与 30fps 动效遮罩
- **精准场景与自动归位 (`WeChatOcrReadService`)**：支持多次双击左侧未读消息图标并 OCR 校验首行是否命中收信目标（自动跳过公众号/服务号/非目标未读会话，防误点）、聊天记录弹窗下拉全选复制，以及 **私聊（右上角 `...` → 头像 → 个人名片浮窗扫描 → 关闭并归位）** 与 **群聊（右上角 `...` → 群信息侧栏扫描 → 归位）**；全程运行在低优先级门控 + 紧凑类人随机抖动 + 随时让路高优发信。
- **零遮挡高动效遮罩 (`OcrVisualOverlay`)**：~30fps SkiaSharp 点击穿透扫描光束、目标框选（仅标注真实信息面板，不误框右上角按钮）与零重叠旁侧识别文字 HUD，截图前同步隐藏防干扰。

---

## 三、开发启动、测试与发布打包

| 命令 / 脚本 | 说明 |
| :--- | :--- |
| `启动模拟服务端.bat` | 编译并启动 Go 模拟服务端及 Web 控制台 `http://127.0.0.1:18080/` |
| `启动客户端.bat` | 按 `build_config.ini` 按需编译 Debug x64 客户端并启动（支持 `--rebuild` / `--build-only`） |
| `打包发布.bat` | 全核编译发布 Release 自包含单机版至 `output\client\智美工作台.exe` 与 `output\智美工作台-单机版.zip`（自动合并完整 `Client.pri`，支持 `--no-pause` / `--rebuild`） |
| `dotnet test Client.Tests\Client.Tests.csproj -c Release -p:Platform=x64` | 运行客户端 `137` 项 NUnit 单元测试 |
| `powershell -ExecutionPolicy Bypass -File tests\e2e\run_e2e.ps1 -Suite All -IncludeRepoBuildGate -IncludeR1Audit -IncludePackagingGate` | 运行全仓 E2E（ServerE2E + ClientE2E 120 项）、双端编译、静态审计与打包门禁 |

---

## 四、项目目录结构

```text
weixinORC/
├── build_config.ini                  # 编译期服务端地址与可选机构授权配置
├── 启动模拟服务端.bat                 # 一键编译并启动 Go 模拟服务端
├── 启动客户端.bat                     # 一键编译并启动 Debug 客户端
├── 打包发布.bat                       # 一键发布 Release 单机版与便携 ZIP
├── Client.Core/                      # 核心非 UI 业务与连接器库（可独立预编译为 Client.Core.dll 交付）
│   ├── Assets/ocr_layout_engine.bin  # ChaCha20 掩码内嵌原生运行时资源
│   ├── Models/                       # 核心领域与连接器模型
│   └── Services/
│       ├── WeChat4Db/                # 微信 4.x JSON IPC 适配器、SILK 解码与增量同步
│       ├── WeComDb/                  # 企业微信多企业 JSON IPC 适配器与增量同步
│       ├── ZhimeiConnector/          # 智美 IM 双通道连接器、协议编解码、OutboundEchoTracker 与 License 适配
│       ├── OcrFrameRuntimeBridge.cs  # 动态 Win32 加密共享内存 JSON IPC 桥接
│       ├── WeChatOcrReadService.cs   # 3 步微信 4.x 桌面自动化 OCR 读取与类人随机节拍
│       ├── OcrVisualOverlay.cs       # ~30fps SkiaSharp 点击穿透扫描与旁侧识别文字 HUD
│       ├── ImOutboundService.cs      # 全局唯一外发调度锁与自动发信执行器
│       ├── StandaloneChatWindowPool.cs # 双端独立聊窗统一 LRU 池
│       ├── VirtualAudioVoiceService.cs # 内置 VB-CABLE 驱动与 CoreAudio 自动切麦
│       └── LocalWorkbenchStore.cs    # 原子 JSON + .bak + SHA256 内容寻址媒体存储
├── Client/                           # WinUI 3 (.NET 10 x64) 界面壳
│   ├── Assets/{Drivers,OcrModels}/   # 内置 VB-CABLE 驱动包与 RapidOCR PP-OCRv5 模型
│   ├── Controls/ Dialogs/ Models/ Pages/ Services/
├── Client.Tests/                     # NUnit 单元测试套件（137 项，内部研发自测）
├── tests/e2e/                        # 双端 E2E、静态隔离审计与打包门禁（ServerE2E + ClientE2E 120 项）
├── Server/                           # 独立 Go 模拟 IM & 多模态 Agent 服务端
├── scripts/                          # FastPacker 全核打包工具、Launcher 壳与 MSBuild 辅助脚本
└── doc/                              # 系统架构文档（及未纳入公开提交的私有甲方文档）
```

---

## 五、本地运行数据路径

| 路径 | 说明 |
| :--- | :--- |
| `build_config.ini` | 编译期服务端地址与可选机构授权配置，编译时固化至客户端程序集 |
| `%LOCALAPPDATA%\ZhimeiAiWeChat\LocalWorkbench\workbench.json` | 客户端本地工作台会话/消息存档（含 `.bak` 与 SHA256 `media\` 目录） |
| `%LOCALAPPDATA%\weixinORC\settings.json` | 主题配色、自动同意好友、虚拟声卡、OCR 自动读取与 RPA 偏好 |
| `%LOCALAPPDATA%\weixinORC\config.json` | 本机双槽位接入配置（`third_account_id`、`personal_license`、`auto_start`、绑定快照） |
| `%LOCALAPPDATA%\weixinORC\logs\` | 按日滚动的客户端运行日志 |
| `%LOCALAPPDATA%\weixinORC\rt\` | 原生运行时按哈希展开的工作目录（退出时自动清理看门狗进程） |
| `Server\data\` | 模拟服务端 `state.json` 与上传/生成媒体（gitignore） |
