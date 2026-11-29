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

### 3. 后台默认双端同步、自动同意好友与集中日志面板
- **开箱自动同步**：启动即默认开启个人微信与企业微信聊天记录、图片及头像的只读增量同步（非注入/非 Hook，仅只读解密本地数据库与 WAL 帧），并在「服务 → 接口服务」实时展示当前登录账号的头像、昵称、微信号、`wxid` 及企微企业名称/员工名/企微 ID。
- **默认开启 OCR 自动通过好友**：内置 **RapidOCR PP-OCRv5 离线模型**，默认后台开启自动监测并同意个人微信新好友申请（通过后自动向 IM 服务端增量补推 `contact_update`），无需繁琐配置，可在 **设置 → 通用** 一键启停。
- **统一运行日志中心**：所有模块日志统一归类至 6 大分类（接口通道 / 自动回复 / 双端同步 / 好友通过 / 操控与语音 / 系统），已精简冗余逐帧/点击底层噪音，集中收敛到 **设置 → 运行日志** 进行筛选、环境自检、导出与复制。

### 4. 双端多模态 AI 自动回复 Agent（独立 API 可配）
- **主对话模型**：在 **设置 → 大模型** 配置任意 OpenAI 兼容接口（密钥经 Windows DPAPI 加密）。
- **本地自动回复 Agent (`AutoReplyPage`)**：同时托管**个人微信群**与**企业微信群**，支持「智能多模态 / 仅文字 / 优先语音」三种模式；除主对话模型外，可独立配置 **图片生成 API**（`/images/generations`）与 **语音合成引擎**（Windows 本地离线语音免 API，或独立 OpenAI 兼容 `/audio/speech` API），实现按需自动回复文字、AI 图片与语音。

### 5. 智美 IM 双通道连接器、独立 Go 模拟服务端与统一外发管线
- **唯一 OCR/RPA 外发入口 (`ImOutboundService`)**：智美 IM WebSocket 下行、双端自动回复、自动同意好友与 4 个聊天页全部经由统一调度中心与全局唯一优先级桌面互斥锁执行（**IM 下行最高优先级**，本地自动回复可独立并行运行、好友通过自动礼让），彻底消除抢鼠键冲突；同时覆盖**文字、图片、文件/视频与微信原生绿色语音条**的发送后 WAL 落库确权与防回流去重：
  - **个人微信 (`wechat`)**：上下行均对齐文本、图片（`.dat` 解密 / `CF_HDROP` 粘贴）、**原生绿色语音条**（上行 SILK→WAV 含时长；下行虚拟声卡自动切麦灌流）、视频、文件与群 `@`；自动同意新好友成功后自动向 IM 服务端增量补推 `contact_update`。
  - **企业微信 (`wechat_work`)**：1 个个人 License 绑定 1 个指定企业空间（多企业登录时可在界面选择绑定目标企业），上下行与档案同步严格隔离在该企业内，下行发送时自动切至绑定企业窗口执行（企微 PC 无原生语音条，下行音频自动作为文件附件发送）。
- **启动小窗机构认证门禁 + 双槽位个人 License (`OrgAuthPage` / `ConnectorBridgePage`)**：
  - **强制启动机构认证**：应用启动时默认先弹出紧凑型小窗口（`420×520`，可自由拖动与关闭），自动联网请求 `/api/v1/license/org/verify` 校验编译期内置的机构 License；服务端不可达或机构被删除/停用时严格停留在认证页无法进入工作台（断网场景支持网络恢复自动重连与倒计时重试，也可手动点击「重试认证」或直接关闭退出），运行期若服务端删除或停用机构也会实时拦截并退回认证门禁。
  - **机构授权不可篡改**：由根目录 `build_config.ini` 在编译阶段通过 MSBuild 生成 `BuildInjectedOrgConfig.g.cs` 硬编码进入程序，运行期只读展示；甲方提供正式机构校验/授权接口后仅需替换单文件 `ZhimeiLicenseClient.cs`。
  - **一台机器双端并发**：机构认证通过后自动展开至完整工作台，首次未配置个人 License 时进入「服务 → 接口服务」，并列提供**个人微信**与**企业微信**两个账号详情与授权槽位（先检测本机桌面登录状态，未登录禁止激活；全新个人 License 首次激活弹窗二次确认后永久绑定单一账号/企业，已有 License 自动校验归属平台与账号，更换账号自动暂停、切回自动恢复）。
- **独立 Go 模拟 IM 服务端与侧边栏 Web 控制台 (`Server/`)**：与 `Client/` 并列独立运行（零第三方依赖），内置完整左侧边栏 Web 控制台，支持机构 License 签发与一键导出 `build_config.ini`、个人 License 发放/绑定台账/禁用/重置、双通道实时在线监控、文本/图片/语音（含一键测试图音与浏览器麦克风直录 WAV）/文件/@群下行与同步指令联调，以及完整接口协议文档页。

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

### 3. 启动独立 Go 模拟 IM 服务端（本地全链路联调）
双击 `Server\启动模拟服务端.bat`（或在 `Server\` 目录执行 `go run .`），默认监听 `http://127.0.0.1:18080` 并自动打开带侧边栏的 Web 控制台：
1. 在控制台 **机构 License 管理** 复制默认测试机构（或新建机构）的 `build_config.ini` 片段并写入根目录 `build_config.ini`。
2. 运行 `启动客户端.bat`（自动检测 `build_config.ini` 变更并重编）或 `打包发布.bat` 将机构授权编译注入客户端。
3. 在控制台 **个人 License 发放** 获取或新签个人 License，填入客户端「接口服务」的个人微信 / 企业微信槽位即可并发联调上下行消息与媒体。

---

## 四、项目目录结构

```text
weixinORC/
├── build_config.ini                 # 编译期机构授权与服务端地址配置（编译时硬编码进客户端）
├── Client/                          # WinUI 3 (.NET 10 x64) 独立桌面客户端
│   ├── Assets/Drivers/              # 内置微软签名 VB-CABLE 虚拟声卡驱动包
│   ├── Assets/OcrModels/            # RapidOCR PP-OCRv5 离线中文识别模型与字典
│   ├── Controls/                    # 自定义控件（分隔条、富文本消息气泡视图等）
│   ├── Dialogs/                     # 设置（通用/大模型/本地存储/统一运行日志）、历史搜索、导入与图片预览弹窗
│   ├── Models/                      # 本地工作台、双端同步与自动回复数据模型
│   ├── Pages/                       # 工作台壳、微信/企微四视图、自动回复、双端账号与接口服务页
│   └── Services/
│       ├── WeChat4Db/               # 微信 4.x SQLCipher4 只读解密、WAL 合并与媒体/SILK 解码
│       ├── WeComDb/                 # 企业微信 4.x/5.x 多企业只读解密与会话解析
│       ├── ZhimeiConnector/         # 智美 IM 双通道连接器、协议封装与单文件 License 适配层
│       ├── ImOutboundService.cs     # 全局唯一 OCR/RPA 下行与外发调度中心（单互斥锁）
│       ├── AutoReplyAgentService.cs # 本地多模态自动回复 Agent（独立生图/TTS/离线语音）
│       ├── VirtualAudioVoiceService.cs # 内置声卡加载、默认麦自动切回、灌流与麦克风录音
│       ├── LocalWorkbenchStore.cs   # 本地 SQLite 工作台存储（workbench.db + media）
│       ├── LocalDirectAiService.cs  # OpenAI 兼容主大模型直连与语音转写服务
│       ├── WeChatAutoReplyExecutor.cs / WeComAutoReplyExecutor.cs  # 双端 OCR + RPA 执行器
│       └── RapidOcrEngine.cs / WindowsSessionGuard.cs / SystemTrayService.cs
├── Server/                          # 独立 Go 模拟 IM 服务端（零依赖 + 内嵌侧边栏 Web 控制台）
│   ├── main.go / ws.go / store.go   # RFC 6455 WebSocket、持久化授权台账与会话管理
│   ├── handlers_*.go                # License 签发校验、WS 上下行事件与文件上传下载
│   ├── web/index.html               # 内嵌侧边栏测试控制台与完整协议文档页
│   └── 启动模拟服务端.bat             # 一键编译运行模拟服务端并打开 Web 控制台
├── doc/                             # 技术文档
│   ├── 系统架构与使用说明.md          # 整体架构、本地存储、OCR/RPA 与连接器部署说明
│   └── 微信数据库表结构说明.md        # Windows 微信 4.x SQLCipher 数据库表结构详解
├── scripts/
│   ├── Launcher.cs                  # 根目录轻量无黑框启动器源码（编译为 智美工作台.exe）
│   └── generate_build_config.ps1    # MSBuild 编译期生成 BuildInjectedOrgConfig.g.cs 脚本
├── 启动客户端.bat                    # 读取 build_config.ini 并自动按需重编启动 Debug 客户端
└── 打包发布.bat                      # 校验 build_config.ini、编译 Release 自包含客户端并生成单机版 ZIP
```

---

## 五、本地数据与配置路径

| 路径 | 说明 |
| :--- | :--- |
| `build_config.ini` | 编译期配置文件（`OrgName` / `OrgLicense` / `ImWsUrl` / `ImHttpBaseUrl`），编译时固化到程序内 |
| `%LOCALAPPDATA%\weixinORC\workbench.db` | 本地 SQLite 数据库（客户、群聊、消息、去重索引、自动回复配置） |
| `%LOCALAPPDATA%\weixinORC\media\` | 本地缓存头像、压缩图片、音频 WAV |
| `%LOCALAPPDATA%\weixinORC\settings.json` | 主题配色、自动通过策略、虚拟声卡启动加载开关 |
| `%LOCALAPPDATA%\weixinORC\ai_settings.json` | 主对话大模型配置（API Key 经 Windows DPAPI 加密） |
| `%LOCALAPPDATA%\weixinORC\agent_providers.json` | 自动回复 Agent 多模态配置（独立生图/TTS 密钥 DPAPI 加密、虚拟声卡偏好） |
| `%LOCALAPPDATA%\weixinORC\config.json` | 本机双槽位个人 License 与已绑定账号快照（个微 + 企微独立保存） |
| `%LOCALAPPDATA%\weixinORC\logs\` | 按日滚动的运行日志（敏感凭据自动脱敏） |
| `Server\data\` | 独立模拟服务端持久化数据（`state.json` 与 `uploads\` 测试媒体，已忽略不入库） |

---

## 六、延伸文档

- [系统架构与使用说明](doc/系统架构与使用说明.md) — 完整模块职责、企微多企业 OCR 切换原理、智美 IM 连接器与部署指南
- [微信数据库表结构说明](doc/微信数据库表结构说明.md) — Windows 微信 4.x SQLCipher4 加密机制、WAL 合并与 `.dat` 图片解密详解
