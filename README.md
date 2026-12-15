# FluentUartAssist

面向 Windows 的原生串口调试助手，使用 C#、WinUI 3 和 .NET 10。当前版本为 **1.2.2**，支持多窗口并行调试多个串口、快捷指令、自动收发、文件记录和双轴数据曲线。提供独立 Modbus 主站、按字段解析、趋势和报警。可用本地回环或模拟设备完成无硬件验证。

[1.2.2 发布说明](docs/发布说明-1.2.2.md) · [打包与更新](docs/打包与更新.md) · [版本计划](docs/版本计划.md) · [串口验收清单](docs/验收-1.0.4.md) · [完整界面设计稿](docs/设计路线.md)

## 快速上手

1. 使用 Windows x64。可运行当前用户安装程序，也可将便携包解压到新文件夹，保留所有依赖文件，双击 `FluentUartAssist.exe`。公开版本见 [GitHub Releases](https://github.com/doublemarkpro/FluentUartAssist/releases)。
2. 点「使用本地回环测试」，输入 `AT+READ?`，选择 CRLF，核对预览的 10 B，按 Ctrl + Enter。日志会显示相同内容的 TX 与 RX。回环只在本机内存里工作。
3. 使用真实设备前先断开回环。选中 COM 口、波特率和通信参数，点「连接」。程序会周期性更新端口列表，启动或设备重新插入时都不会自动打开串口。
4. 顶部「文本 / HEX」控制日志显示，底部下拉列表控制发送格式。两种发送格式分别保留草稿和行尾设置。编辑区默认不附加行尾。
5. 「暂停」只冻结画面。清空日志保留字节计数，底部的复位按钮单独清零。日志支持跨行拖选、Ctrl+A 全选与 Ctrl+C 复制。选中时仍继续追加，按 Esc 解除选区。上翻可回看，点「↓ 最新」或在日志中按 Ctrl+End 恢复自动跟随。开启自动滚动时，手动发送会退出回看并跟到最新回复。
6. 右栏默认收起。点左侧星形按钮打开指令库和历史。点指令名称填入发送框，点旁边的发送图标直接发出。点「管理」可勾选多条或全选当前分组，移动到已有或新建分组，也可以批量删除。
7. 打开左侧「数据曲线」，选「示例回放」可直接体验。切回「串口数据」后，默认从 RX 读取 `TEMP=24.6,HUM=52.3`。点击曲线冻结画面并查看对应原文。
8. 点左下角「关于和更新」检查 GitHub 正式版。API 限流或连接失败时会改查本项目的发布页。启动检查默认关闭，下载需手动确认，验证通过后自行安装。
9. 按 Ctrl+F 查找，F3 和 Shift+F3 切换匹配。日志底部可筛选 RX / TX，也可在分组和紧凑两种排版间切换。在「设置 → 外观」选择应用强调色、浅色和深色主题的 RX / TX 颜色，以及完整日期或短时间格式。点「Aa」设置中英文字体、字号、收发标记和控制符。发送区的箭头用于展开多行输入，「发送选项」包含定时、校验、批量、应答及发送文件。
10. 点标题栏「＋」或按 Ctrl+N 新建会话。点会话名查看各路收发计数、重命名或并排显示两个窗口。Ctrl+Tab 切换到下一路，Ctrl+Shift+Tab 返回上一路。使用两个本地回环即可按[多会话验收步骤](docs/发布说明-1.1.2.md#快速验收)验证。
11. 左侧分隔线下方依次是指令库、批量发送、自动应答、校验计算和 ASCII 码表。再次点击收起，在设置中调整顺序和可见性。
12. 左侧第三个图标打开 Modbus。先选「模拟设备」点「读取一次」，双击温度检查 CDAB 解析结果 25.5 °C。点「开始轮询」后，切到「趋势」看湿度曲线。右上角「…」管理多个读取组、模板、写入和报文生成。详见[Modbus 使用与验收](docs/发布说明-1.2.0.md)。

## 1.2.2 的使用边界

- 收发编码可分别选择 UTF-8 或 GBK。支持 HEX、自定义波特率、数据位、奇偶校验、停止位和流控制。单次发送上限为 64 KiB，包含追加的行尾和校验。写入超时后请核对设备端实际接收量，程序不会自动重发。
- 文本按 CR、LF、CRLF 换行，连续的接收片段可在同一行显示。单条 RX 记录不代表一帧协议报文。TX 表示系统写入调用成功，设备响应需看 RX。二进制建议使用 HEX 视图。
- 实时跟随优先排版最新内容，向上滚到顶部、暂停或查找可展开历史。视图最多保留 1,500 个读写块或 524,288 个 UTF-16 单元，内存保留最近 200,000 条或 32 MiB 原始数据，达到任一限制后覆盖最早记录并提示。复制优先使用选中的文字。可保存保留换行的当前显示文本，或保存整个缓冲区的带方向记录或原始接收数据。清屏、退出前请先保存。
- 可导出带时间戳和方向的 UTF-8 文本，或仅包含原始接收字节的 BIN 文件。保存按钮导出一次快照。连接后点工具栏的圆点可连续记录新的 RX 原始字节或双向 HEX 文本。切换连接时保留现有日志，建议不同设备分开保存。
- 数据曲线以采样序号为横轴，仅解析 RX。可按名称或列号映射两个数值字段，保留最近 20,000 行用于 CSV 导出。切换数据源或字段会从现有缓冲区重建曲线。
- 每个窗口独立连接一个端口，各自维护收发队列、计数、记录、曲线和发送历史。新建时使用最小空闲编号，恢复该编号上次保存的参数，连接需手动开启。选择同一进程内已使用的端口时可切换至对应窗口。本地回环可同时打开多路。
- 设置保存在 `%LOCALAPPDATA%\FluentUartAssist`，1 号会话沿用 `settings.json`，其他编号使用 `sessions\2.json` 等。通过「＋」新建的会话共用并同步 `commands.json` 和 `appearance.json`。另行运行 EXE 的进程相互独立，建议避免跨进程编辑同一份配置。历史仅在当前窗口保留。
- Modbus 工作区支持串口 RTU、ASCII 和独立 TCP 连接。报文生成器仍通过终端串口发送。批量发送和自动应答收起后继续运行，可从发送区停止。
- 1.2.2 的更新清单有项目签名，Windows EXE 尚未进行 Authenticode 签名。安装前可按[打包与更新](docs/打包与更新.md)核对附件。

## 编译与测试

在 Windows x64 上安装 .NET 10 SDK，确保可还原 NuGet 依赖。已在 Windows 11 x64 上构建。使用项目根目录运行以下命令。

```powershell
dotnet build FluentUartAssist.slnx -c Release
dotnet test tests/FluentUartAssist.Tests -c Release
dotnet publish src/FluentUartAssist/FluentUartAssist.csproj -c Release -r win-x64 --self-contained true --artifacts-path artifacts/build -o artifacts/FluentUartAssist-1.2.2-win-x64 -p:DebugType=None -p:DebugSymbols=false
```

Windows App SDK 和 .NET 运行时随目录一起分发。请将整个输出目录压缩，单独复制 EXE 无法运行。部署方式参考 [Windows App SDK 自包含部署说明](https://learn.microsoft.com/zh-cn/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。

项目中的 `FluentUartAssist.Core` 实现串口会话、编解码、校验、自动收发、日志缓冲、字段解析与导出。`FluentUartAssist` 负责 Windows 界面和交互。`FluentUartAssist.Tests` 通过软件回环和模拟设备测试，无需连接真实硬件。

本项目参考 UartAssist 的调试流程，独立实现，未包含参考程序或其资源。
