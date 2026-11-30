# 智美 IM & Agent 模拟服务端（独立 Go 版）

零第三方依赖的独立 Go 联调后端，集成了 **两级 License 机构授权验证**、**双通道 IM WebSocket 协议**、**文件上传下载** 以及 **完整后端多模态 Agent 引擎（主对话 LLM / 独立图片生成 / Windows 离线与 OpenAI 语音合成 / 问答示例库）**。

## 目录结构（标准 `cmd/` + `internal/`）

```text
Server/
├── go.mod
├── cmd/
│   └── server/
│       └── main.go                  # 服务启动入口
├── internal/
│   ├── model/types.go               # 领域模型（机构、License、会话、消息、Agent 配置与记录）
│   ├── store/store.go               # 并发安全存储 + state.json 持久化 + 默认测试凭证预置
│   ├── ws/conn.go                   # 零依赖 RFC 6455 WebSocket 封装
│   ├── media/sample.go              # 媒体识别 + 一键测试 PNG / WAV 生成
│   ├── agent/
│   │   ├── service.go               # 多模态 Agent 编排、上下文管理与 IM 上下行自动回复闭环
│   │   ├── llm.go                   # OpenAI 兼容 /chat/completions + 多轮 Tool-Calling + 视觉自动降级
│   │   ├── web_search.go            # 免费中文联网搜索（Bing RSS/HTML + 百度百科）与实时时间工具
│   │   ├── vision.go                # 图像理解（多模态主模型直读 / 独立视觉模型 VLM）
│   │   ├── stt.go                   # 语音转文字（Whisper/SenseVoice API + Windows 中文离线兜底）
│   │   ├── image.go                 # 独立图片生成 API (/images/generations)
│   │   └── tts.go                   # 独立语音合成（Windows 离线 SAPI / OpenAI /audio/speech）
│   ├── server/
│   │   ├── app.go                   # 路由注册、CORS、媒体落盘与下行分发
│   │   ├── handlers_license.go      # 机构认证 / License 状态查询与绑定 / 管理端 API
│   │   ├── handlers_ws.go           # /platform/ws 握手与上下行处理
│   │   ├── handlers_files.go        # /files/upload 与 /files/{id}
│   │   └── handlers_agent.go        # 后端 Agent 配置、测试连通/生图/语音与模拟对话 API
│   └── web/
│       ├── embed.go                 # 内嵌控制台静态页
│       └── index.html               # 侧边栏 Web 控制台
├── bin/zhimei-mock-im.exe           # 唯一编译输出文件（由根目录脚本自动生成）
└── data/                            # 持久化状态与上传媒体（自动生成）
```

## 快速启动（一键开箱测试）

直接双击项目根目录的 **`启动模拟服务端.bat`**，脚本会自动编译唯一可执行文件 `Server\bin\zhimei-mock-im.exe` 并打开浏览器控制台 `http://127.0.0.1:18080/`。

首次启动自动预置以下默认测试数据（与根目录 `build_config.ini` 完全对齐）：
- **默认机构**：`智美测试机构` / `ORG_ZHIMEI_TEST_2026`
- **默认个人微信测试证**：`LIC_WX_DEMO_0001`
- **默认企业微信测试证**：`LIC_WC_DEMO_0002`
- **默认后端 Agent**：已开启内置仿真与 Windows 离线语音；在 Web 控制台左侧「🤖 Agent 与 API 配置」填入真实 API Key 后立即切换真实大模型/生图/TTS。
