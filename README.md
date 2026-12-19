# 本地 AI 工作台（LocalAIAgent）

一个跑在本机的原生 Windows AI 智能体客户端：**C# + WPF + .NET 8**，不需要 Python、不需要浏览器，双击 exe 即用。
定位是 Minecraft 网易基岩版（ModSDK）模组开发的主力工作台，同时具备通用代码修改、联网搜索与本地历史检索能力。

客户端把**多个 MCP 服务**与**本地文件 / 联网 / 历史检索工具**合并给大模型，可以直接操作模组调试桥、读写工作区代码，并把全部对话存进本地 SQLite。

## 功能

- **多模型**：任意 OpenAI 兼容接口，可配置多个模型并在顶栏随时切换；API Key 保存在本地，界面只显示「Key 已配置」。
- **流式对话**：边生成边渲染，Markdown 渲染 + 代码块高亮；工具调用以卡片显示执行中 / 完成 / 出错、参数与结果。
- **每对话独立工作区**：一个对话可以挂载多个目录，每个目录可写备注（会拼进 System Prompt，让 AI 按备注判断该用哪个目录）；工作区内可读可写，工作区外只能浏览 / 读取，写入会被拒绝。
- **MCP 支持**：读取 exe 同目录的 `mcp_config.json`，以 stdio 拉起任意多个 MCP 服务，工具自动合并给模型，重名工具自动加服务前缀；界面里可新建 / 编辑 / 启用 / 禁用 / 删除，无需手改 JSON。
- **本地工具**：`read_file`、`write_file`、`copy_into_workspace`、`list_directory`、`rename_conversation`、`search_chat_history`。
- **联网工具**：`web_search`（Bing 网页 / DuckDuckGo 免费直连 / Tavily / SearXNG / Bing Search API 五种后端）与 `fetch_url`（网页转纯文本）。
- **本地历史**：SQLite 全量保存会话与消息，发给模型的请求只带最近 15 轮；工具消息成对保证（自动补占位、丢孤儿），不会再出现 `tool_calls` 未配对导致的 400。
- **网络自动重试**：网络中断、超时、429、5xx 按退避重试（最多 5 次），400/401 等业务错误不重试。
- **多模态输入**：拖拽、粘贴、附件按钮均可；图片按 OpenAI Vision 的 `image_url`（Base64）发送，文本/代码文件作为文本随对话发送。
- **内置自测**：`LocalAIAgent.exe --selftest` 会拉起模拟模型服务与真实 MCP 子进程，跑完 23 项端到端检查。

## 环境与构建

需要 **.NET 8 SDK**（8.0.x）。

```bat
:: 调试构建
dotnet build LocalAIAgent.csproj -c Release

:: 生成绿色版（自包含 .NET 运行时，目标机无需安装 .NET）
dotnet publish LocalAIAgent.csproj -c Release -r win-x64 --self-contained true -o publish
```

产物为 `publish\LocalAIAgent.exe`（整个 `publish` 目录需要一起保留）。
官方发行的绿色版压缩包在仓库的 Releases 页面下载，解压即用。

## 使用

解压后双击 `LocalAIAgent.exe`。首次启动界面为空状态（没有工作区、没有 MCP 服务）：

1. **挂工作区**：点输入框下方「工作区」→「浏览并添加目录…」，为当前对话挂载至少一个目录（可填备注，≤200 字，会告诉 AI 该目录用途）。没有挂载工作区时发送会被拦截。
2. **填 API Key**：点右上角「设置」，为当前模型填写 Base URL、模型名与 API Key（保存后只显示「Key 已配置」）；可添加多个模型，在顶栏切换，并「测试当前模型连通」。
3. **按需新建 MCP**：设置 → MCP 服务 →「新建 MCP」，把弹窗里的 JSON 改成要启动的服务（`command` + `args`），保存后自动拉起子进程并把工具合并给模型。不需要 MCP 可以完全跳过。
4. **开始对话**：Enter 发送，Shift+Enter 换行；可拖入或粘贴图片、代码/文本文件。

其他：

- `mcp_config.json` 位于 exe 同目录，界面里改和手改等价。
- 需要修改工作区外的文件时，AI 会先用 `copy_into_workspace` 复制进工作区再改。
- 关闭窗口时会安全结束所有 MCP 子进程。

## 数据目录

固定为 `%APPDATA%\LocalAIAgent`（不存在会自动创建，不支持在界面里更改）：

```
%APPDATA%\LocalAIAgent\
├── config.json     模型列表（含 API Key）/ 联网设置
├── history.db      SQLite：会话、工作区与备注、全量消息
└── logs\
    ├── native.log  运行日志（5 MB 轮转）
    └── selftest.log 最近一次自测报告
```

- 卸载 / 删除程序目录不会影响这里的对话与 Key；需要彻底清理时手动删除该目录。
- 测试时可用环境变量 `AGENT_DATA_DIR` 覆盖数据目录（正常使用不需要设置）。

## mcp_config.json 示例

文件位于 exe 同目录，默认内容为空的 `{"mcpServers": {}}`。挂接自己的 MCP 服务时按下面结构填写（路径请换成自己的），也可以直接在界面里新建：

```json
{
  "mcpServers": {
    "your-mcp-server": {
      "command": "C:\\path\\to\\python.exe",
      "args": ["C:\\path\\to\\your-mcp-server\\server.py"],
      "env": { "PYTHONIOENCODING": "utf-8" },
      "enabled": true
    }
  }
}
```

- 可配置任意多个服务；`"enabled": false` 可临时禁用。
- 不同服务出现同名工具时自动加前缀 `mcp_<服务名>_<工具名>`，避免调用冲突。
- 服务端 stderr 写入数据目录 `logs\mcp-<服务名>.log`。

## 自测

```bat
publish\LocalAIAgent.exe --selftest
```

退出码 `0` 表示全部通过；报告同时写到 `%TEMP%\LocalAIAgent-selftest.log` 与数据目录 `logs\selftest.log`。
自测中的 MCP 相关检查需要本机有 Python 与 `mod-debug-bridge` 服务目录（该服务不属于本仓库），缺少时对应项会标记为失败，其余检查不受影响。

## 源码结构

| 路径 | 说明 |
| --- | --- |
| `LocalAIAgent.csproj` | 项目文件（net8.0-windows / WPF / x64） |
| `App.xaml(.cs)` | 应用入口、全局服务初始化、`--selftest` 分支 |
| `MainWindow.xaml(.cs)` | 主界面：会话列表、对话渲染、输入与附件、顶栏状态 |
| `Core\AgentService.cs` | 对话编排：System Prompt、工具循环、流式事件、重试、标题 |
| `Core\OpenAiClient.cs` | OpenAI 兼容接口客户端（流式、视觉、工具调用） |
| `Core\ConfigStore.cs` | 模型 / 联网配置读写（Key 脱敏） |
| `Core\HistoryStore.cs` | SQLite 历史、工作区与备注、transcript |
| `Core\LocalTools.cs` | 本地文件与历史检索工具 |
| `Core\WebTools.cs` | 联网搜索与网页抓取 |
| `Core\Mcp\` | MCP 客户端与多服务管理（stdio 子进程） |
| `Core\ToolPairing.cs` | `tool_calls` 与 tool 消息配对规范化 |
| `UI\` | 设置、MCP 编辑、工作区、重命名窗口与 Markdown 渲染 |
| `Assets\app.ico` | 应用图标 |
| `SelfTest.cs` | 23 项端到端自测 |
| `启动说明.txt` | 随发行包一起分发的快速上手说明 |

## 应用图标

应用图标作者：**43086FG**（`Assets\app.ico`，16/32/48/64/128/256 多尺寸）。

## 许可

自定义条款：**仅限个人使用，禁止任何商业用途**。完整条款见 [LICENSE](LICENSE)。
