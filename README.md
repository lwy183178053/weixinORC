# 智美工作台 / 智美 AI 微信连接器 (`weixinORC`)

一款纯单机、免后端的 Windows 桌面客户端（**WinUI 3 / .NET 10 x64 单 EXE**），面向个人微信（4.x）与企业微信（4.x/5.x）提供**非 Hook 只读监听、多企业 OCR/RPA 自动操作、全本地 SQLite 存储、群 `@` AI 自动回复**以及**智美 IM 平台直连（WebSocket）**能力。

> **免后端单程序架构**：已移除历史 Go 后端，双击 `Client.exe` 即可运行。所有客户/群聊档案、消息与媒体默认保存在 `%LOCALAPPDATA%\weixinORC\`，大模型密钥经 Windows DPAPI 加密后直连 OpenAI 兼容接口。

---

## 一、核心功能

### 1. 微信 / 企微统一四视图工作台
左侧导航提供四个视觉与交互比例完全统一的 IM 视图（左列表 `268px` · 中会话 · 右资料 `356px`）：
- **微信个人 / 微信群聊**：按微信标签或群聊分类导入并实时监听个人微信 4.x；支持收发文字、图片上传与 `Ctrl+V` 粘贴、图片全屏预览、语音播放与转文字、全文记录搜索、群成员列表与点选真 `@`、快捷跳转至微信会话。
- **企微个人 / 企微群聊**：按所属企业分组导入并实时监听企业微信 4.x/5.x；支持与个人微信对等的收发文字/图片/搜索/气泡复制/真 `@`，并内置**多企业 OCR 自动切换**（发送或定位前自动点击企微左下角「我的企业」切换至目标企业，也可右键企业分组手动切换）。

### 2. 双端实时监听与新好友自动通过
- **双端监听 (`WeChatSyncPage`)**：并列监控本地 `Weixin.exe` 与 `WXWork.exe` 运行状态、账号信息与增量同步；非注入/非 Hook，仅只读解密本地数据库与 WAL 增量帧。
- **OCR 自动通过好友**：支持按备注前缀、标签、关键词过滤与闲时触发，借助内置 **RapidOCR PP-OCRv5 离线模型**定位并自动处理个人微信好友申请。

### 3. 群 `@` AI 自动回复（直连大模型）
- 在 **设置 → 大模型** 中配置任意 OpenAI 兼容接口（Base URL、DPAPI 加密 API Key、模型名称、系统提示词）并一键测试连通。
- 在 **自动回复 (`AutoReplyPage`)** 中按群开启 AI 自动回复，支持群聊上下文、图片理解、话术示例与自定义约束；触发后自动通过 RPA 定位微信/企微对应群并回复。

### 4. 智美 IM 连接器与双端口接口服务
- **智美 IM 直连 (`ConnectorBridgePage`)**：支持机构级 `org_preset.json` + 员工账号级 `config.json`（`connector_key`）二级授权、账号绑定校验、WebSocket 心跳保活与断线重连、文件上传/下行收发、后台托盘静默运行与 Windows 锁屏/RDP 断连保护。
- **本地兼容桥接**：可选开启本地 HTTP 回调桥接（默认 `8990` 个人微信 / `8989` 企业微信）与内置协议验证台。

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

输出产物位于 `output\`（已加入 `.gitignore`）：
- `output\client\Client.exe` — 独立自包含运行目录（含 WinUI 3 运行时、VC++ 运行库、RapidOCR PP-OCRv5 模型）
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
│   ├── Assets/OcrModels/            # RapidOCR PP-OCRv5 离线中文识别模型与字典
│   ├── Controls/                    # 自定义控件（分隔条、富文本消息气泡视图等）
│   ├── Dialogs/                     # 设置、历史记录搜索、好友/群聊导入、图片预览弹窗
│   ├── Models/                      # 本地工作台与双端监听数据模型
│   ├── Pages/                       # 工作台壳、微信/企微四视图、双端监听、自动回复、接口服务
│   └── Services/
│       ├── WeChat4Db/               # 微信 4.x SQLCipher4 只读解密、WAL 合并与媒体解码
│       ├── WeComDb/                 # 企业微信 4.x/5.x 多企业只读解密与会话解析
│       ├── ZhimeiConnector/         # 智美 IM WS 协议、二级配置与联调验证服务
│       ├── LocalWorkbenchStore.cs   # 本地 SQLite 工作台存储（workbench.db + media）
│       ├── LocalDirectAiService.cs  # OpenAI 兼容大模型直连与语音转写服务
│       ├── WeChatAutoReplyExecutor.cs / WeComAutoReplyExecutor.cs  # OCR + RPA 自动操作引擎
│       └── RapidOcrEngine.cs / WindowsSessionGuard.cs / SystemTrayService.cs
├── doc/                             # 技术文档
│   ├── 系统架构与使用说明.md          # 整体架构、本地存储、OCR/RPA 与连接器部署说明
│   └── 微信数据库表结构说明.md        # Windows 微信 4.x SQLCipher 数据库表结构详解
├── scripts/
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
| `%LOCALAPPDATA%\weixinORC\settings.json` | 主题配色、监听开关、自动通过策略、大模型配置（API Key 经 DPAPI 加密） |
| `%LOCALAPPDATA%\weixinORC\config.json` | 连接器本机账号配置（若同目录存在便携 `./config.json` 则优先读取） |
| `<Client.exe 同目录>\org_preset.json` | 机构专属版预置配置（打包脚本生成） |
| `%LOCALAPPDATA%\weixinORC\logs\` | 按日滚动的运行日志（敏感凭据自动脱敏） |

---

## 六、延伸文档

- [系统架构与使用说明](doc/系统架构与使用说明.md) — 完整模块职责、企微多企业 OCR 切换原理、智美 IM 连接器与部署指南
- [微信数据库表结构说明](doc/微信数据库表结构说明.md) — Windows 微信 4.x SQLCipher4 加密机制、WAL 合并与 `.dat` 图片解密详解
