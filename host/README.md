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
dotnet run --project cli --no-build -- probe-f103 COM3
dotnet run --project cli --no-build -- info-f103 COM3
dotnet run --project cli --no-build -- profiles
dotnet run --project cli --no-build -- plan f429-network
dotnet run --project cli --no-build -- simulate dual-f107
dotnet run --project cli --no-build -- simulate f429-network --fail 407-01/103-01
```

选择串口拓扑后，界面会列出 Windows 检测到的本机 COM 口。插拔 USB 串口适配器后，点击「刷新」重新读取端口列表。识别到 COM 口表示 Windows 已枚举该接口。

F103 拓扑下，选中开发板对应的 COM 口并点击「连接测试」。上位机以 115200 8N1 发送文本问号，收到 F103 测试固件的 F103_BOOT OK 即显示通信成功。测试结束后关闭串口。运行 CLI 时把 COM3 换成实际端口。

下载包含 INFO 的 F103 Bootloader 后，点击「读取设备」查看目标类型、Bootloader 版本和片内 Flash 容量。帧格式见 [协议 v1](../protocol/v1.md)。

示例拓扑按每个 F407 下挂两个 F103 配置。子节点优先执行，失败时其上级暂缓，其他支路继续。模拟运行使用预设节点，不打开 COM 口或 TCP 连接，不接收或发送真实镜像。
