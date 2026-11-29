# 智美工作台 / 智美 AI 微信连接器 (`weixinORC`)

一款纯单机、免后端的 Windows 桌面客户端（**WinUI 3 / .NET 10 x64 单 EXE**），面向个人微信（4.x）与企业微信（4.x/5.x）提供**非 Hook 只读监听、多企业 OCR/RPA 自动操作、全本地 SQLite 存储、群 `@` AI 自动回复**以及**智美 IM 平台直连（WebSocket）**能力。

> **免后端单程序架构**：已移除历史 Go 后端，双击发布目录根下的 `智美工作台.exe`（或开发目录的 `Client.exe`）即可运行。所有客户/群聊档案、消息与媒体默认保存在 `%LOCALAPPDATA%\weixinORC\`，大模型密钥经 Windows DPAPI 加密后直连 OpenAI 兼容接口。

---

## 一、核心功能

### 1. 微信 / 企微统一四视图工作台
左侧导航提供四个视觉、交互比例与发送链路完全统一的 IM 视图（左列表 `268px` · 中会话 · 右资料 `356px`；窗口逻辑最小 `1120×680` 且自动适配 DPI 与切页防溢出）：
- **微信个人 / 微信群聊**：按微信标签或群聊分类导入并实时监听个人微信 4.x；输入框直接通过 OCR 自动发文字/图片（选图或 `Ctrl+V` 粘贴）与**现场录音/选音频发微信原生绿色语音条**，发送成功后自动同步回显；右侧顶部统一「AI回复 开/关」与删除按钮，并支持图片全屏预览、语音播放与转文字、全文搜索与快捷跳转。
- **企微个人 / 企微群聊**：按所属企业分组导入并实时监听企业微信 4.x/5.x；接入 `Avator\*.db` 本地缓存、`avatar_store_v3.db` 预渲染头像与 **192×192 成员九宫格群头像合成**；与微信群聊完全统一左侧简洁「AI」徽章与右侧顶部「AI回复 开/关」+ 移除按钮，并内置**多企业 OCR 自动切换**与**固定窗口尺寸归一化**（每次 OCR 操作前自动将微信/企微归位到标准逻辑分辨率以提升识别稳定性）。

### 2. 内置虚拟声卡与微信 4.x 原生语音条发送
- **开箱内置驱动**：随包内置微软签名 `Assets\Drivers\VBCABLE_Driver_Pack45.zip`，启动自动加载并立即保持用户原有扬声器与麦克风不变；可在 **设置 → 通用** 随时选择设备或一键检测。
- **自动切麦与全格式灌流**：发送语音前自动将默认录音设备临时切换为虚拟麦（`CABLE Output`），点击微信 4.x 声波图标 → 视觉校验绿色 `↑` 发送圆钮 → 静音 1:1 灌流（支持 `WAV / MP3 / M4A / SILK / OGG` 解码、防吞字与 54 秒自动分段）→ 点击绿色 `↑` 发送 → 完成后立即切回原默认麦克风；未加载虚拟声卡或企微端自动降级为音频文件发送。

### 3. 双端实时监听与新好友自动通过
- **双端监听 (`WeChatSyncPage`)**：并列监控本地 `Weixin.exe` 与 `WXWork.exe` 运行状态、账号信息与增量同步；非注入/非 Hook，仅只读解密本地数据库与 WAL 增量帧。
- **OCR 自动通过好友**：支持按备注前缀、标签、关键词过滤与闲时触发，借助内置 **RapidOCR PP-OCRv5 离线模型**定位并自动处理个人微信好友申请。

### 4. 双端多模态 AI 自动回复 Agent（独立 API 可配）
- **主对话模型**：在 **设置 → 大模型** 配置任意 OpenAI 兼容接口（密钥经 Windows DPAPI 加密）。
- **本地自动回复 Agent (`AutoReplyPage`)**：同时托管**个人微信群**与**企业微信群**，支持「智能多模态 / 仅文字 / 优先语音」三种模式；除主对话模型外，可独立配置 **图片生成 API**（`/images/generations`）与 **语音合成引擎**（Windows 本地离线语音免 API，或独立 OpenAI 兼容 `/audio/speech` API），实现按需自动回复文字、AI 图片与语音。

### 5. 智美 IM 连接器、内置协议文档与统一外发管线
- **唯一 OCR/RPA 外发入口 (`ImOutboundService`)**：智美 IM WebSocket 下行、双端自动回复与 4 个聊天页全部经由统一调度中心与全局唯一桌面互斥锁执行，消除多套适配逻辑与并发抢鼠键冲突；同时覆盖**文字、图片、文件/视频与微信原生绿色语音条**的发送后 WAL 落库确权与防回流去重：
  - **个人微信 (`wechat`)**：上下行均对齐文本、图片（`.dat` 解密 / `CF_HDROP` 粘贴）、**原生绿色语音条**（上行 SILK→WAV 含时长；下行虚拟声卡自动切麦灌流）、视频、文件与群 `@`。
  - **企业微信 (`wechat_work`)**：启动连接器即自动开启 `WeComSync` 实时 WAL 监听；上下行对齐文本、图片、文件/视频、群 `@` 与多企业自动切换（企微 PC 无原生语音条，下行音频自动作为文件附件发送）。
- **智美 IM 接口服务 (`ConnectorBridgePage`)**：精简为**「接口启动」**与**「模拟测试系统」**两大板块：
  - **接口启动**：支持机构级 `org_preset.json` + 员工账号级 `config.json`（`connector_key`）二级授权、账号绑定校验、端点测连通、心跳保活与断线重连、企微主企业切换、实时脱敏日志、托盘静默运行与锁屏/安全验证保护。
  - **模拟测试系统**：内置零依赖本地环回模拟智美 IM 服务端（`LocalMockImServerService`，支持 WebSocket + `/files/upload` + 媒体下载），不改动正式 `config.json` 即可一键模拟接入，完整联调服务端同步指令（含 `get_group_info` / `sync_group_members`）、上行与下行文本/图片/语音/文件/@群成员（支持**一键生成测试图 / 一键生成 2.2s 测试音 / 现场麦克风录音**直测原生语音条），并提供实时协议抓包与 JSON 检查器。
- **内置接口文档 (`ApiDocsPage`)**：左侧「接口 → 接口文档」提供 8 章完整智美 IM 直连协议速查（含双端能力矩阵、鉴权错误码、信封心跳、上行消息、联系人/群同步、平台事件、下行回执与文件上传），支持关键词搜索与一键复制 JSON / Markdown。

---

## 二、环境要求

- **操作系统**：Windows 10 (1809+) / Windows 11（x64）
- **开发编译**：.NET `10.0` SDK（含 Windows Desktop SDK）
- **目标软件**：Windows 微信 4.x（`Weixin.exe`）和/或 企业微信 4.x/5.x（`WXWork.exe`）
- **成品运行**：通过 `打包发布.bat` 生成的自包含发布包无需目标机器预装 .NET 10 或 Windows App Runtime。

---

## 三、快速启动与打包

### 1. 开发启动（Debug x64）
双击根目录 `启动客户端.bat`（支持传参 `--rebuild` 强制重新编译），或在 PowerShell 中运行：

```powershell
# 编译 Debug x64（自动复制 RapidOCR PP-OCRv5 离线模型）
dotnet build Client\Client.csproj -c Debug -p:Platform=x64 -v minimal

# 启动客户端
.\Client\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Client.exe
```

也可直接用 Visual Studio 打开 `Client\Client.slnx`，选择 `x64` 平台运行调试。

### 2. 单机免后端版一键打包
双击或命令行执行 `打包发布.bat`（支持 `--no-pause` 无交互模式）：

```cmd
打包发布.bat --no-pause
```

输出产物位于 `output\`（已加入 `.gitignore`），采用清爽根目录结构并自动清理 80+ 冗余外语语言包（仅保留 `zh-CN` / `en-us`）：
- `output\client\智美工作台.exe` — 根目录轻量启动入口（无黑框、带应用图标）
- `output\client\使用说明.txt` — 随包快速使用说明
- `output\client\app\` — 统一收纳 `Client.exe`、WinUI 3 自包含运行库、VC++ CRT、RapidOCR PP-OCRv5 模型与内置虚拟声卡驱动
- `output\智美工作台-单机版.zip` — 可直接分发的便携压缩包

### 3. 机构专属连接器打包（预置 `org_preset.json`）
面向多员工分发时，可使用 `scripts/package-org-connector.ps1` 自动写入机构级预置配置并生成便携 ZIP（不包含任何员工个人密钥）：

```powershell
.\scripts\package-org-connector.ps1 `
    -OrgName "示例机构" `
    -OrgLicence "ORG_LICENCE_VALUE" `
    -PlatformMode both `
    -ReuseExistingPublish
```

### 4. 本地 Mock IM 联调服务（可选）
无需真实线上 IM 服务端即可用零依赖 Python 脚本验证连接器鉴权、心跳、上下行消息与文件上传：

```powershell
python scripts\mock_zhimei_im_server.py --port 18080
```

---

## 四、项目目录结构

```text
weixinORC/
├── Client/                          # WinUI 3 (.NET 10 x64) 独立桌面客户端
│   ├── Assets/Drivers/              # 内置微软签名 VB-CABLE 虚拟声卡驱动包
│   ├── Assets/OcrModels/            # RapidOCR PP-OCRv5 离线中文识别模型与字典
│   ├── Controls/                    # 自定义控件（分隔条、富文本消息气泡视图等）
│   ├── Dialogs/                     # 设置（含虚拟声卡检测）、历史搜索、导入与图片预览弹窗
│   ├── Models/                      # 本地工作台、双端监听与自动回复数据模型
│   ├── Pages/                       # 工作台壳、微信/企微四视图、双端监听、自动回复、接口服务
│   └── Services/
│       ├── WeChat4Db/               # 微信 4.x SQLCipher4 只读解密、WAL 合并与媒体/SILK 解码
│       ├── WeComDb/                 # 企业微信 4.x/5.x 多企业只读解密与会话解析
│       ├── ZhimeiConnector/         # 智美 IM WS 协议、二级配置与内置模拟 IM 测试服务端
│       ├── ImOutboundService.cs     # 全局唯一 OCR/RPA 下行与外发调度中心（单互斥锁）
│       ├── AutoReplyAgentService.cs # 本地多模态自动回复 Agent（独立生图/TTS/离线语音）
│       ├── VirtualAudioVoiceService.cs # 内置声卡加载、默认麦自动切回、灌流与麦克风录音
│       ├── LocalWorkbenchStore.cs   # 本地 SQLite 工作台存储（workbench.db + media）
│       ├── LocalDirectAiService.cs  # OpenAI 兼容主大模型直连与语音转写服务
│       ├── WeChatAutoReplyExecutor.cs / WeComAutoReplyExecutor.cs  # 双端 OCR + RPA 执行器
│       └── RapidOcrEngine.cs / WindowsSessionGuard.cs / SystemTrayService.cs
├── doc/                             # 技术文档
│   ├── 系统架构与使用说明.md          # 整体架构、本地存储、OCR/RPA 与连接器部署说明
│   └── 微信数据库表结构说明.md        # Windows 微信 4.x SQLCipher 数据库表结构详解
├── scripts/
│   ├── Launcher.cs                  # 根目录轻量无黑框启动器源码（编译为 智美工作台.exe）
│   ├── package-org-connector.ps1    # 机构专属连接器一键打包脚本
│   └── mock_zhimei_im_server.py     # 本地 Mock 智美 IM WebSocket/HTTP 联调服务
├── 启动客户端.bat                    # 一键编译并启动 Debug 客户端
└── 打包发布.bat                      # 一键编译 Release 自包含客户端并生成单机版 ZIP
```

---

## 五、本地数据与配置路径

| 路径 | 说明 |
| :--- | :--- |
| `%LOCALAPPDATA%\weixinORC\workbench.db` | 本地 SQLite 数据库（客户、群聊、消息、去重索引、自动回复配置） |
| `%LOCALAPPDATA%\weixinORC\media\` | 本地缓存头像、压缩图片、音频 WAV |
| `%LOCALAPPDATA%\weixinORC\settings.json` | 主题配色、监听开关、自动通过策略、虚拟声卡启动加载开关 |
| `%LOCALAPPDATA%\weixinORC\ai_settings.json` | 主对话大模型配置（API Key 经 Windows DPAPI 加密） |
| `%LOCALAPPDATA%\weixinORC\agent_providers.json` | 自动回复 Agent 多模态配置（独立生图/TTS 密钥 DPAPI 加密、虚拟声卡偏好） |
| `%LOCALAPPDATA%\weixinORC\config.json` | 连接器本机账号配置（若程序根目录或 `app\` 同目录存在便携 `config.json` 则优先读取） |
| `<程序根目录或 app\>\org_preset.json` | 机构专属版预置配置（打包脚本默认写入根目录，与 `智美工作台.exe` 同级） |
| `%LOCALAPPDATA%\weixinORC\logs\` | 按日滚动的运行日志（敏感凭据自动脱敏） |

---

## 六、延伸文档

- [系统架构与使用说明](doc/系统架构与使用说明.md) — 完整模块职责、企微多企业 OCR 切换原理、智美 IM 连接器与部署指南
- [微信数据库表结构说明](doc/微信数据库表结构说明.md) — Windows 微信 4.x SQLCipher4 加密机制、WAL 合并与 `.dat` 图片解密详解
