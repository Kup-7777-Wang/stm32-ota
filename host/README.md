# STM32 OTA 上位机

使用 Windows 和 .NET 10。Visual Studio 安装“.NET 桌面开发”工作负载后，打开 `Stm32Ota.sln`，将 `Stm32Ota.Gui` 设为启动项目。

- `core` 共用拓扑、升级顺序和执行逻辑。设备协议接入点为 `IUpgradeSession`。
- `cli` 查看拓扑、打印顺序、运行模拟和注入失败。
- `gui` WPF 离线模拟，显示每个模块的状态和进度，支持取消。

命令从 `host` 目录运行。

```powershell
dotnet build Stm32Ota.sln
dotnet run --project gui --no-build
dotnet run --project cli --no-build -- ports
dotnet run --project cli --no-build -- profiles
dotnet run --project cli --no-build -- plan f429-network
dotnet run --project cli --no-build -- simulate dual-f107
dotnet run --project cli --no-build -- simulate f429-network --fail 407-01/103-01
```

选择串口拓扑后，界面会列出 Windows 检测到的本机 COM 口。插拔 USB 串口适配器后，点击「刷新」重新读取端口列表。识别到 COM 口表示 Windows 已枚举该接口。

示例拓扑按每个 F407 下挂两个 F103 配置。子节点优先执行，失败时其上级暂缓，其他支路继续。模拟运行使用预设节点，不打开 COM 口或 TCP 连接，不接收或发送真实镜像。
