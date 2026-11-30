# 智美工作台 / 智美 AI 微信连接器 (`weixinORC`)

前后端彻底解耦的双端微信 IM 连接器与独立 Go 联调服务端：
- **桌面客户端 (`Client/`)**：纯连接器定位（**WinUI 3 / .NET 10 x64**），面向个人微信（4.x）与企业微信（4.x/5.x）提供**横向无滚动机构认证门禁、非 Hook 只读监听、多企业 OCR/RPA 收发、微信 4.x 内置虚拟声卡原生语音条发送、OCR 自动通过好友**以及**智美 IM 平台双通道直连（WebSocket）**；客户端已彻底移除本地 AI 回复与大模型 API 配置。
- **独立 Go 模拟服务端 (`Server/`)**：标准 `cmd/` + `internal/` 分层结构、零第三方依赖，集成了 **两级 License 机构授权台账**、**IM WebSocket 协议服务**、**媒体上传下载** 以及 **完整后端多模态 Agent 引擎（主对话 LLM / 独立生图 API / Windows 离线与 OpenAI TTS 语音合成 / 问答示例库 / 在线联调台）**，开箱预置默认测试机构与双端个人 License，便于零门槛全链路测试与后续无缝对接甲方正式后端。

---

## 一、开箱即测（3 步跑通全链路）

根目录已并排整理好 3 个一键脚本，且服务端默认已预置与根目录 `build_config.ini` 完全对齐的测试机构与双端 License：
- **默认机构**：`智美测试机构` / `ORG_ZHIMEI_TEST_2026`
- **默认个人微信测试证**：`LIC_WX_DEMO_0001`
- **默认企业微信测试证**：`LIC_WC_DEMO_0002`

1. **启动后端**：双击根目录 **`启动模拟服务端.bat`** → 自动编译唯一程序 `Server\bin\zhimei-mock-im.exe` 并打开浏览器控制台 `http://127.0.0.1:18080/`。
2. **启动客户端**：双击根目录 **`启动客户端.bat`**（或双击打包成品 `output\client\智美工作台.exe`）→ 弹出横向紧凑机构认证窗，自动完成机构授权校验进入工作台。
3. **绑定并测试 AI 回复**：
   - 在客户端左侧「服务 → 接口服务」粘贴上方默认个人微信 / 企业微信测试 License 完成绑定并上线。
   - 后端默认已开启「内置仿真 Agent + Windows 离线语音」，无需填写外部 Key 即可测试消息上行 → 服务端回复 → 下行自动发回微信/企微；也可在 Web 控制台左侧「🤖 Agent 与 API 配置」填入真实的 OpenAI / DeepSeek / 通义 / 硅基流动等对话、生图与语音合成 API。

---

## 二、核心能力

### 1. 横向无滚动启动机构认证门禁 (`OrgAuthPage`)
- 启动时固定弹出横向双栏认证窗（`700×360` DIPs，无滚动条、居中可拖动、关闭直接退出），自动请求 `POST /api/v1/license/org/verify` 校验编译期写入 `build_config.ini` 的机构授权。
- 无法连接服务端或服务端停用/删除该机构时，严格拦在认证窗口，不可进入工作台；网络异常支持断网恢复自动重连与倒计时重试，运行期被服务端撤销授权时也会立即踢回认证窗口。

### 2. 微信 / 企微四视图工作台与统一外发管线
- **微信个人 / 微信群聊 & 企微个人 / 企微群聊**：只读解密本地数据库与 WAL 增量实时同步聊天记录、图片、语音与头像（默认全开）；支持企微多企业切换与 192×192 群头像合成。
- **内置虚拟声卡与微信原生绿色语音条**：随包内置微软签名 `VB-CABLE` 驱动，自动临时切麦灌流并立即恢复原系统扬声器与麦克风；服务端下行 `audio` 音频到个人微信自动发成原生绿色语音条。
- **默认开启 OCR 自动同意好友 + 集中日志面板**：内置 RapidOCR PP-OCRv5 离线模型，自动通过个人微信新好友申请并增量补推 `contact_update`；全应用日志收敛至 **设置 → 运行日志**（5 大分类筛选、自检、导出与复制）。
- **全局唯一优先级外发互斥锁 (`ImOutboundService`)**：IM 下行最高优先级，杜绝并发抢占鼠标/键盘/剪贴板。

### 3. 后端多模态 Agent 系统（完整迁移至 `Server/`）
- **主对话大模型 + 免费联网搜索工具**：支持任意 OpenAI 兼容 `/chat/completions`，内置多轮 Function Calling（免费中文 `web_search` 联网搜索 + `get_current_time` 实时时间）、3 次瞬时重试、DeepSeek `reasoning_content` 保留与 `<think>` 清洗；未配 Key 时可启用零配置内置仿真模式。
- **图像理解 (Vision) 与语音转文字 (STT)**：支持接收客户图片（多模态主模型直读或独立视觉模型识图）与微信语音（优先 Whisper / 硅基流动 `SenseVoiceSmall` 等兼容 API，自动降级至本机 Windows 中文离线语音识别），后台预转写并注入最近 30 条对话上下文。
- **独立图片生成 API**：兼容 `/images/generations`（可复用主 API 或独立配置），生成图片自动落盘 `/files/{id}` 并以标准 IM `image` 下行发往微信/企微。
- **独立语音合成 TTS**：支持 **Windows 服务端免费离线语音（System.Speech）** 与 **OpenAI 兼容 `/audio/speech`**，自动落盘 `/files/{id}` 并以标准 IM `audio` 下行推送；群聊语音回复自动拆分为「先发语音条，再补发 `@` 文字提醒」。
- **触发策略、问答示例与联调台**：支持单聊/群聊、群 `@我`（含先发语音/图片再纯 `@` 承接上下文）、平台开关、关键词直出、同会话冷却、黑名单、在线预览/直发测试台与完整执行记录。

---

## 三、开发启动与发布打包

| 根目录脚本 | 说明 |
| :--- | :--- |
| `启动模拟服务端.bat` | 自动编译唯一服务端 `Server\bin\zhimei-mock-im.exe`、打开 Web 控制台并运行（支持 `--build-only`） |
| `启动客户端.bat` | 自动检测 `build_config.ini` 或源码更新并编译 Debug x64 客户端后启动（支持 `--rebuild` / `--build-only`） |
| `打包发布.bat` | 校验 `build_config.ini`，发布 Release 自包含单机客户端至 `output\client\智美工作台.exe` 及 `output\智美工作台-单机版.zip`（支持 `--no-pause`） |

---

## 四、项目目录结构

```text
weixinORC/
├── build_config.ini                  # 编译期机构授权与服务端地址配置（默认预置测试机构）
├── 启动模拟服务端.bat                 # 根目录一键编译并启动 Go 模拟服务端
├── 启动客户端.bat                     # 根目录一键按需编译并启动 Debug 客户端
├── 打包发布.bat                       # 根目录一键发布 Release 客户端与便携 ZIP
├── Client/                           # WinUI 3 (.NET 10 x64) 纯净双端 IM 连接器客户端
│   ├── Assets/Drivers/               # 内置微软签名 VB-CABLE 虚拟声卡驱动包
│   ├── Assets/OcrModels/             # RapidOCR PP-OCRv5 离线中文识别模型与字典
│   ├── Controls/                     # 自定义控件（分隔条、富文本消息气泡等）
│   ├── Dialogs/                      # 设置（通用/本地存储/运行日志）、历史搜索、导入与图片预览
│   ├── Models/                       # 本地工作台与双端同步数据模型
│   ├── Pages/                        # 横向机构认证页、工作台壳、微信/企微四视图、双端账号与接口服务页
│   └── Services/
│       ├── WeChat4Db/                # 微信 4.x SQLCipher4 只读解密、WAL 合并与媒体/SILK 解码
│       ├── WeComDb/                  # 企业微信 4.x/5.x 多企业只读解密与会话解析
│       ├── ZhimeiConnector/          # 智美 IM 双通道连接器、协议封装与单文件 License 适配层
│       ├── ImOutboundService.cs      # 全局唯一 OCR/RPA 下行与外发调度中心（优先级互斥锁）
│       ├── TrayWindowWaker.cs        # Windows 系统托盘 UIA 原生唤起（防 Qt6 微信窗口卡死）
│       ├── VirtualAudioVoiceService.cs # 内置声卡加载、默认麦自动切回、灌流与麦克风录音
│       ├── LocalWorkbenchStore.cs    # 本地 SQLite 聊天记录与媒体缓存
│       └── WeChatAutoReplyExecutor.cs / WeComAutoReplyExecutor.cs # 双端动态像素 OCR + RPA 执行器
├── Server/                           # 独立 Go 模拟 IM & Agent 服务端（标准 cmd/ + internal/）
│   ├── go.mod
│   ├── cmd/server/main.go            # 服务端入口
│   ├── internal/
│   │   ├── model/types.go            # 机构、License、会话、消息、Agent 配置与记录模型
│   │   ├── store/store.go            # 并发安全存储、默认测试数据预置与 state.json 持久化
│   │   ├── ws/conn.go                # 零依赖 RFC 6455 WebSocket
│   │   ├── media/sample.go           # 媒体类别检测与一键测试图/音生成
│   │   ├── agent/                    # 后端多模态 Agent（service / llm / web_search / vision / stt / image / tts）
│   │   ├── server/                   # HTTP/WS 路由与处理器（app / license / ws / files / agent）
│   │   └── web/                      # 内嵌侧边栏 Web 控制台（embed.go / index.html）
│   ├── bin/zhimei-mock-im.exe        # 唯一编译产物（gitignore）
│   └── data/                         # 运行期状态与媒体（gitignore）
├── scripts/
│   ├── FastPacker/                   # .NET 全核多线程后处理与并行 ZIP 打包工具
│   ├── Launcher.cs                   # 根目录无黑框启动器源码（编译为 智美工作台.exe）
│   ├── generate_build_config.ps1     # MSBuild 编译期生成机构配置常量
│   ├── print_build_config.ps1        # 脚本统一解析并展示 build_config.ini
│   └── check_client_rebuild.ps1      # 智能检测客户端代码与配置增量变更
└── doc/                              # 技术与数据库说明文档
```

---

## 五、本地数据路径

| 路径 | 说明 |
| :--- | :--- |
| `build_config.ini` | 编译期机构授权与服务端地址配置，编译时固化至客户端 |
| `%LOCALAPPDATA%\weixinORC\workbench.db` | 客户端本地 SQLite 存档数据库 |
| `%LOCALAPPDATA%\weixinORC\settings.json` | 主题配色、自动同意好友、虚拟声卡与 RPA 基础偏好 |
| `%LOCALAPPDATA%\weixinORC\config.json` | 本机双槽位个人 License 与绑定快照（个微 + 企微） |
| `%LOCALAPPDATA%\weixinORC\logs\` | 按日滚动的客户端运行日志 |
| `Server\data\state.json` | 模拟服务端持久化机构、个人 License、上传文件与后端 Agent/API 全部配置 |
| `Server\data\uploads\` | 模拟服务端保存的上传媒体与 Agent 生成的图片/语音文件 |
