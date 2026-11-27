# Agent Guard · 自助喝水&关机管家

一款面向 Windows 的 **AI 编码助手任务监控、会话完成提醒、定时喝水休息提醒与智能自动关机** 桌面工具。

只需指定各 AI 客户端的数据目录（支持 `config.json` 或界面一键配置），软件即可自动定位本地会话记录与 SQLite 状态库，实时监测任务是否完成，在所有 AI 会话空闲后再执行安全关机。

## 界面预览

![主界面预览](docs/images/main.png?v=2)

<table>
  <tr>
    <td align="center">
      <img src="docs/images/completion-t3.png" alt="T3 Code 会话完成提醒" /><br />
      <sub>T3 Code 会话完成卡片</sub>
    </td>
    <td align="center">
      <img src="docs/images/completion-antigravity.png" alt="Antigravity 会话完成提醒" /><br />
      <sub>Antigravity 会话完成卡片</sub>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="docs/images/break-reminder.png" alt="喝水休息提醒" /><br />
      <sub>喝水休息提醒（像素蛇进度动画）</sub>
    </td>
    <td align="center">
      <img src="docs/images/shutdown-countdown.png" alt="关机倒计时警告" /><br />
      <sub>强制关机倒计时弹窗</sub>
    </td>
  </tr>
</table>

---

## 核心功能

- **多 AI 客户端只读会话监控**：实时展示所有活跃与历史会话，支持按来源筛选与分页，只读检测、不读取聊天正文。
- **智能关机监测**：
  - 支持跨午夜关机时段（如 `00:30` – `07:00`）、最短空闲时间、手动阻止复检延时与关机倒计时。
  - 只要有任意 AI 会话、后台子代理、自动化工作流或代理网关请求正在运行，自动暂停关机倒计时。
  - 倒计时归零前会再次复查，避免误关机；提供「预览关机」安全演练模式。
- **会话完成弹窗 & 专属主题**：
  - 检测到会话完成时，右下角弹出对应客户端图标与品牌主题色的提醒卡片，支持轻晃震动与对应语音播报。
- **喝水休息提醒 & 任务栏浮窗**：
  - 定时提醒离开座位喝水休息，带像素蛇进度动画；息屏后亮屏自动补提醒。
  - 可选任务栏左下角常驻胶囊浮窗，实时显示「距喝水」与「距关机」倒计时，支持拖动与一键关闭。
- **JSON 化配置 & 目录自动发现**：
  - 所有监测目录通过 `config.json` 统一管理（界面点击「目录配置」即可图形化修改并保存），只需填软件根目录即可自动定位内部会话文件与数据库。

---

## 支持的 AI 客户端

| 客户端 | 来源标识 | 默认数据目录 | 自动定位内容 |
| --- | --- | --- | --- |
| **T3 Code** | `t3` | `~/.t3` | `userdata/statev2.sqlite`（会话、运行轮次、子代理、工作流） |
| **Antigravity（反重力）** | `antigravity` | `~/.gemini/antigravity` | `conversation_summaries.db`（会话状态、`not_fully_idle`、子会话） |
| **Codex** | `codex` | `~/.codex` | `sessions/*.jsonl`、`state_5.sqlite`、`thread_history_1.sqlite`、`logs_2.sqlite` |
| **Claude Code** | `claude` | `~/.claude` | `projects/*.jsonl`（活动时间与自定义会话标题） |
| **Claude Desktop** | `desktop` | `%LOCALAPPDATA%` | `Claude` / `Claude-3p` 下的本地会话元数据 |
| **DeepSeek Harness** | `dsh` | `~/.dsh` | `storages/session_projcache/sessions` 与 `sessions/*.jsonl.zstd` |
| **WorkBuddy** | `workbuddy` | `~/.workbuddy`, `~/.workbuddy-ai` | `workbuddy.db`（会话与自动化任务） |

---

## 目录配置（`config.json`）

程序运行时会读取同目录下的 `config.json`（也可在会话计数右侧点击 **「📁」** 图标图形化修改并保存）。首次使用可复制 [config.example.json](config.example.json) 为 `config.json`：

```json
{
  "nodePath": "",
  "zstdPath": "",
  "eventsLogPath": "",
  "idleMinutes": 15,
  "staleBusyHours": 6,
  "codexBusyLookbackHours": 2,
  "useTranscriptFallback": true,
  "magpie": {
    "enabled": true,
    "host": "127.0.0.1",
    "port": 3425
  },
  "directories": {
    "codex": "~/.codex",
    "claudeCode": "~/.claude",
    "claudeDesktop": "%LOCALAPPDATA%",
    "deepseekHarness": "~/.dsh",
    "workBuddy": [
      "~/.workbuddy",
      "~/.workbuddy-ai"
    ],
    "t3": "~/.t3",
    "antigravity": "~/.gemini/antigravity"
  }
}
```

### 配置说明

- **路径变量**：所有路径均支持 `~`、`%USERPROFILE%`、`%LOCALAPPDATA%`、`%APPDATA%` 以及绝对路径或相对路径。
- **自动发现**：只需填写软件根目录（例如 `~/.t3` 或 `D:/Data/t3`），检测脚本会自动查找内部的 `userdata/statev2.sqlite`；如果直接指向子目录或数据库文件也能自动识别。
- **可选字段**：
  - `nodePath`：留空时自动使用系统 `PATH` 中的 `node.exe`（需 **Node.js 22.5+** 以支持内置 `node:sqlite`）。
  - `zstdPath`：仅在监控 DeepSeek Harness 后台任务时需要，留空则使用 `PATH` 中的 `zstd`。
  - `eventsLogPath`：可选的外部 Hook 事件日志路径，留空或文件不存在时自动忽略。
  - `magpie`：可选的本地代理网关活动监测，不使用时可将 `enabled` 设为 `false`。

---

## 环境要求与构建

### 环境要求

- **Windows 10 / 11**（内置 .NET Framework 4.x `csc.exe`，无需额外安装 Visual Studio）
- **Node.js >= 22.5**（用于运行 `detect.js` 及内置 `node:sqlite`）

### 一键构建

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

构建完成后会在 `dist/` 目录生成：
- `自助喝水&关机管家.exe`
- `detect.js`
- `config.json`（由 `config.example.json` 初始化）

双击 `dist\自助喝水&关机管家.exe` 即可运行。

### 运行测试

```powershell
# 运行 detect.js 单元测试
node .\tests\detect.test.js

# 运行桌面端内置自检（含规则、音频资源、关机门控检查）
.\dist\自助喝水&关机管家.exe --verify
```

---

## 项目结构

```text
├── src/
│   ├── AgentGuard.cs          # Windows 桌面主程序（WinForms）
│   └── detect.js              # 多 AI 客户端会话状态检测脚本
├── assets/
│   ├── AgentGuard.ico         # 应用图标
│   └── resources/             # 各 AI 客户端图标与提醒语音资源
├── scripts/
│   ├── build.ps1              # 一键编译与打包脚本
│   └── MakeIcon.ps1           # 应用图标生成脚本
├── tests/
│   └── detect.test.js         # 配置解析与各客户端检测单元测试
├── config.example.json        # JSON 目录配置模板
└── README.md
```

---

## 隐私与安全

- 所有检测均以 **只读模式** 访问本地数据库与文件，不修改任何 AI 客户端数据，不上传任何聊天内容。
- 个人目录配置 `config.json` 与运行设置 `settings.json` 已加入 `.gitignore`，不会随代码提交。
