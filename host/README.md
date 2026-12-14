# STM32 OTA 上位机

使用 Windows 和 .NET 10。Visual Studio 安装“.NET 桌面开发”工作负载后，打开 `Stm32Ota.sln`，将 `Stm32Ota.Gui` 设为启动项目。

- `core` 共用拓扑、升级顺序和执行逻辑。设备协议接入点为 `IUpgradeSession`。
- `cli` 查看拓扑、打印顺序、运行模拟和注入失败。
- `gui` WPF 上位机，支持 F103 串口实板升级和多模块拓扑的离线模拟。

命令从 `host` 目录运行。

```powershell
dotnet build Stm32Ota.sln
dotnet run --project gui --no-build
dotnet run --project cli --no-build -- ports
dotnet run --project cli --no-build -- probe-f103 COM3
dotnet run --project cli --no-build -- info-f103 COM3
dotnet run --project cli --no-build -- identify-f103 COM3
dotnet run --project cli --no-build -- check-f103 COM3 16 .\firmware.bin
dotnet run --project cli --no-build -- profiles
dotnet run --project cli --no-build -- plan f429-network
dotnet run --project cli --no-build -- simulate dual-f107
dotnet run --project cli --no-build -- simulate f429-network --fail 407-01/103-01
```

## F103 实板升级

1. 关闭占用 COM 口的串口助手。在上位机选择「F103 串口单板」和实际 COM 口。在升级顺序中选中模块，或选择 APP 的 `.bin`，上位机即开始自动握手。目标为底板 16（IC1000-高压泵模块）、模块 103，串口为 115200 8N1。
2. 如果设备仍在运行旧版 APP，按下设备复位键，上位机会自动捕获 Bootloader。支持 APP 进入升级协议的固件可通过串口请求复位。界面显示「Bootloader 已锁定」后，点击「升级并启动」。也可以提前点击，升级操作会接管握手并等待最多 30 秒。
3. 上位机识别底板并预检镜像，分块写入并等待 Flash 回读校验，然后发送 RUN_APP。收到启动应答后，观察 APP 心跳灯或业务功能确认运行。

升级操作结束后，重新选择模块或镜像可开始下一次自动握手。APP 接入字段见 [协议 v1](../protocol/v1.md)。

也可单独使用「等待设备」「检测串口」「识别模块」「读取设备」「预检镜像」「写入镜像」「启动 APP」逐步联调。「写入镜像」在 Flash 回读校验后停在 Bootloader。「启动 APP」需要 Bootloader 0.7.0 或更新版本。

示例拓扑按每个 F407 下挂两个 F103 配置。子节点优先执行，失败时其上级暂缓，其他支路继续。模拟运行使用预设节点，不打开 COM 口或 TCP 连接，不接收或发送真实镜像。

## F103 CLI 写入

确认 .bin 是链接到 0x08010800、容量上限 0x2F800 的 F103 APP 镜像，并使用 0.6.0 或更新版本的 Bootloader，并关闭占用 COM 口的串口助手。write-f103 会擦除目标镜像涉及的 Flash 页。预检专用的 9 字节文件无法通过写入向量表检查。

~~~powershell
dotnet run --project cli -c Release -- write-f103 COM3 16 .\F103_App.bin
~~~

CLI 先握手和预检，再分块写入并等待整镜像回读校验。通过后设备留在 Bootloader。失联后可复位设备并重新执行写入。
