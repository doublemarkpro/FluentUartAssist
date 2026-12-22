# FluentBench

面向 Windows x64 的嵌入式调试工作台。用串口、蓝牙或网络收发数据，用 Modbus 和自定义协议解析报文，再把通信日志、逻辑波形和电源记录放到同一条时间轴上排查问题。

[下载最新正式版](https://github.com/doublemarkpro/FluentUartAssist/releases/latest) · [2.11.6 更新说明](docs/发布说明-2.11.6.md) · [使用指南](docs/使用指南.md) · [编译与测试](#编译与测试)

![FluentBench 双通道 UART 解码界面，CH0 发送 AT+READ?，CH1 返回 TEMP=24.6](docs/screenshots/logic.png)

图中是随仓库提供的 [UART 示例波形](docs/examples/uart-read.dsl)。CH0 发出查询，CH1 返回温度。下方选中应答后，可以同时看到字符、原始字节和首应答间隔。

[串口、波形与协议示例](#不接硬件也能试的五个例子) · [蓝牙调试](#蓝牙调试) · [电源分析仪](#电源分析仪) · [固件烧录](#固件烧录) · [更多工作流](#更多工作流)

## 安装

在 [GitHub Releases](https://github.com/doublemarkpro/FluentUartAssist/releases/latest) 选择一个 Windows x64 包。程序原名为 FluentUartAssist，安装包和可执行文件沿用了这个名称。

| 下载文件 | 适用情况 | 使用方式 |
| --- | --- | --- |
| `*-win-x64-setup.exe` | 日常安装或升级 | 运行安装向导。缺少 .NET 10 或 Windows App Runtime 2.7 时，向导会先询问是否下载。 |
| `*-win-x64.zip` | 离线环境或没有管理员权限 | 解压整个目录，运行 `FluentUartAssist.exe`。便携版已包含运行库。 |

已有版本可在左下角「关于和更新」检查新版。更新前请先结束采集和烧录，保存临时日志与草稿。项目已签署校验清单，EXE 尚未做 Authenticode 签名。详见[打包与更新](docs/打包与更新.md)。

## 不接硬件也能试的五个例子

以下截图来自 FluentBench 2.11.5 和 2.11.6 的 Windows 实际运行界面。前五个例子使用本地回环、内置模拟数据和合成波形。下载单个示例文件时，在 GitHub 文件页选择 **Download raw file**。

### 1. 在波形上找到请求和应答

1. 下载 [uart-read.dsl](docs/examples/uart-read.dsl)，拖到「逻辑分析仪」。文件包含 32.768 ms 的双通道数字信号，采样率为 1 MHz。
2. 点「解码 → 解码设置」，为 CH0 和 CH1 各配置一个 UART 解码器，均使用 `115200`、8 位数据、无校验、1 位停止位。选择 CH0 为请求通道、CH1 为应答通道，点「应用并解析」。
3. 在报文列表中找到 4 组请求和应答，共 8 帧。选中第一条 `TEMP=24.6`，点「适配高度」并用滚轮调整波形范围，即可查看页首所示的两条信号。

两个时间读数可以互相核对。双击标记第一个请求和应答的起始沿（1.200 ms 和 3.700 ms），起点相距 **2.500 ms**。报文详情的 **1.632 ms** 从请求发送结束开始计算，扣除了 10 字节请求本身的发送时间。

### 2. 用本地回环验证串口收发

打开「串口终端」，点「使用本地回环测试」。选择文本和 CRLF，输入 `AT+READ?`，按 `Ctrl+Enter`。预览为 10 B，日志里应出现内容相同的 TX 和 RX。

再下载 [回环示例.csv](docs/回环示例.csv)，从「快捷指令 → … → 从 CSV 导入」载入。依次发送「采样一」「采样二」「采样三」。从空会话开始完成以上操作后，收发计数应各为 **70 B**。

![串口终端通过本地回环收发四条消息，右侧显示导入的三条温湿度指令](docs/screenshots/terminal.png)

### 3. 查看温湿度曲线

在「串口终端 → 数据曲线」选择「示例回放」，即可看到 TEMP 和 HUM 的双轴曲线。点击任意点查看对应原文。下图显示内置回放的最近 200 个点，完整数据有 240 个点。

切换到「串口数据」后，可以使用上一步的回环指令。默认从 RX 中提取以下两项数值。

```text
TEMP=24.6,HUM=52.3
```

![深色主题下的双轴曲线，左轴为温度，右轴为相对湿度，下方显示采样原文](docs/screenshots/plot.png)

### 4. 解析一条二进制温度帧

首次打开「协议解析」时已有示例帧。使用默认温度帧规则，将下列字节粘贴到输入框并点击「解析 HEX」。如果已配置自己的规则，请先导出备份，再从「… → 载入示例」恢复示例规则。

```text
AA 55 01 03 04 41 CC 00 00 7C 64
```

帧头是 `AA 55`，设备地址为 1，功能码为 3，数据区长 4 字节。`41 CC 00 00` 按 Float32、ABCD 字节序解析为 **25.5 °C**。末尾 `7C 64` 是 CRC-16/MODBUS 校验值。

<details>
<summary>查看协议解析截图（连续输入 15 帧不同温度的示例数据）</summary>

![协议解析界面显示帧列表、字节偏移、温度字段和趋势](docs/screenshots/protocol.png)

</details>

### 5. 在 Modbus 模拟设备上对比字节序

打开「Modbus → 主站轮询」，选择「模拟设备」和「传感器示例」，点「读取一次」。在「解析字段」里，温度的原始字节为 `00 00 41 CC`。按 CDAB 字节序解读后，同样得到 **25.5 °C**。双击温度行可以预览不同字节序的结果。

<details>
<summary>查看 Modbus 模拟设备截图</summary>

![Modbus 读取一次后显示温度、湿度、转速、电压和状态](docs/screenshots/modbus.png)

</details>

## 蓝牙调试

用 BLE UART 读一次温湿度。下图来自 Windows 上运行的 FluentBench，`Demo-Sensor` 是截图时使用的模拟外设。复现收发需要连接支持相应指令的 BLE 设备。

1. 点「扫描设备」，输入设备名筛选，选中外设并连接。设备没有广播名称时，取消勾选隐藏未命名设备的选项。
2. 在「服务与特征」展开 UART 服务。本例将 `6E400002` 设为写入通道，并打开 `6E400003` 的 **Notify**。这些是界面显示的 UUID 前缀，实际通道和指令以设备协议为准。
3. 发送区选择「文本」、UTF-8 和 CRLF，输入 `AT+READ?`，按 `Ctrl+Enter`。日志中能看到 **10 B** 的 TX 和 **20 B** 的 RX，返回内容为 `TEMP=24.6,HUM=52.3` 加行尾。

![蓝牙调试界面，右侧选择写入特征并订阅 Notify，左侧显示设备名称、电量和温湿度的请求与响应](docs/screenshots/bluetooth.png)

切换收发日志到「HEX」，最后一条 TX 应为 `41 54 2B 52 45 41 44 3F 0D 0A`。末尾的 `0D 0A` 就是 CRLF。调试中文设备时，可分别在收发日志和发送区选择 UTF-8、GBK 或 GB2312。

## 电源分析仪

用一段模拟传感器周期唤醒的记录，测量一次唤醒消耗的能量。下载 [sensor-cycle.dlog](docs/examples/sensor-cycle.dlog) 并拖入「电源分析仪」。这份合成记录长 6 秒，每 1 ms 采样一次，共 6,000 个采样点。

1. 在右侧「曲线」保留电压和功率，取消勾选电流。「测量对象」选「槽 1 功率 (W)」。
2. 输入 M1 为 `2.12`、M2 为 `2.46`，点「应用光标」。也可以双击波形放置两个标记，再拖动标记微调。
3. 用滚轮放大选区附近的波形。蓝线表示电压，橙线表示功率。第二个功率尖峰出现时，电压也出现了短暂下跌。

![电源分析仪以 M1 和 M2 框出一次唤醒，右侧显示平均功率与能量，底部总览显示六个周期](docs/screenshots/power.png)

本例选区长 **340 ms**，平均功率为 **105.802 mW**，能量为 **36.0784 mJ**。软件统计时包含首尾两个采样点，因此右侧显示 341 个有效点。

## 固件烧录

先用 MSP430 的离线预检验证 Intel HEX 文件的地址和长度。**示例只有 16 字节文本，仅供检查文件。请勿点击「开始」或将它写入芯片。**

将以下两行按纯文本保存为 `demo-check.hex`，使用 ASCII 或无 BOM 的 UTF-8 编码。

```text
:10C00000466C75656E7442656E63682044656D6F3D
:00000001FF
```

1. 在「固件烧录」选择「MSP430 · TI FET」和「仅 APP」，把文件拖到「APP 应用程序」。
2. 点击右上角「操作 → 检查固件文件」，查看检查结果后关闭弹窗。
3. 核对文件地址范围为 `0xC000–0xC00F`，长度为 **16 B**。执行记录显示「文件预检通过，未访问硬件」，擦除、写入等步骤均保持「未执行」。

![固件烧录页显示 MSP430 的 APP 地址、长度以及离线预检通过的执行记录](docs/screenshots/flash.png)

离线检查只能核对文件及地址。连接真实设备前，请按[固件烧录指南](docs/使用指南.md#固件烧录)核对目标芯片、供电方式和实际固件的地址范围。

## 更多工作流

| 任务 | 入口与说明 |
| --- | --- |
| 调试 BLE 外设 | [发现服务、订阅通知、发送文本或 HEX](docs/发布说明-2.10.0.md) |
| 联调网络和 Modbus | [TCP、UDP、MQTT](docs/使用指南.md#网络与蓝牙) · [主从站联调](docs/发布说明-1.3.0.md) · [设备点表示例](docs/设备点表示例.csv) |
| 长时间采集 | [Buffer 与 Stream](docs/使用指南.md#逻辑分析仪) · [分段记录与存储管理](docs/发布说明-2.11.0.md) |
| 对齐电源与通信事件 | [打开 Keysight N6705 DLOG](docs/发布说明-1.7.0.md) · [联合调试与回放](docs/发布说明-2.8.0.md) |
| 接入自有格式 | [自定义协议](docs/自定义协议.md) · [数据文件模板与扩展](docs/数据文件扩展.md) |
| 烧录固件 | [MSP430、STM32 和 C2000](docs/使用指南.md#固件烧录) |

[操作细节与使用边界](docs/使用指南.md#使用边界与数据保存) · [串口验收清单](docs/验收-1.0.4.md) · [版本计划](docs/版本计划.md) · [早期设计稿](docs/设计路线.md)

## 编译与测试

在 Windows x64 上安装 .NET 10 SDK，确保可还原 NuGet 依赖。已在 Windows 11 x64 上构建。使用项目根目录运行以下命令。

```powershell
dotnet build FluentUartAssist.slnx -c Release
dotnet test tests/FluentUartAssist.Tests -c Release
dotnet publish src/FluentUartAssist/FluentUartAssist.csproj -c Release -r win-x64 --self-contained true --artifacts-path artifacts/build -o artifacts/FluentUartAssist-2.11.6-win-x64 -p:DebugType=None -p:DebugSymbols=false
```

Windows App SDK 和 .NET 运行时随目录一起分发。请将整个输出目录压缩，单独复制 EXE 无法运行。部署方式参考 [Windows App SDK 自包含部署说明](https://learn.microsoft.com/zh-cn/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。

项目中的 `FluentUartAssist.Core` 实现串口会话、编解码、校验、自动收发、日志缓冲、字段解析与导出。`FluentUartAssist` 负责 Windows 界面和交互。`FluentUartAssist.Tests` 通过软件回环和模拟设备测试，无需连接真实硬件。

本项目参考 UartAssist 的调试流程，独立实现，未包含参考程序或其资源。
