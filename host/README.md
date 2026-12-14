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

1. 关闭占用 COM 口的串口助手。在上位机选择「F103 串口单板」和实际 COM 口。IC1000-PUMP 的 USART1 RS485 选 9600，USART3 调试口选 115200，均为 8N1。界面会按所选波特率自动读取底板和模块身份。旧版 APP 运行时可按复位键。支持 APP 进入升级协议的固件可通过串口请求复位。
2. 识别到底板 16、模块 103 后显示 IC1000-PUMP 的单板清单。可逐行「选择 BIN」，也可「选择固件目录」。目录方式按照模块规定的文件名匹配，当前为 `IC1000-PUMP.bin`。
3. 点击「一键升级」。上位机再次核对底板、模块号和界面所识别的芯片 UID，预检镜像、分块写入并等待 Flash 回读校验，最后发送 RUN_APP。收到应答后最多等待约 5 秒，使用 APP_IDENTIFY 读取同一芯片的运行版本。
4. 同一 APP 应答后显示实际版本。目标版本与运行版本一致时显示「成功」，无固件清单时显示「已运行」。APP 超时时保留 Flash 校验结果并显示「待确认」。收到其他设备应答或版本不符时显示失败。

固件版本可通过与 BIN 放在同一目录的可选清单提供。例子如下，文件名为 `F103_App.bin.json`，四项须对应同一份 BIN。上位机在擦除前核对底板、长度和 CRC32。

```json
{ "board": 16, "size": 1632, "crc32": "44E4F865", "version": "1.0.0" }
```

仪器配置由入口底板、固定拓扑、模块地址和 BIN 文件名组成。当前实板写入支持 IC1000-PUMP 单板。其他底板可显示已识别身份，加入实际模块清单和对应传输后再启用实板升级。升级操作结束后，重新选择模块或镜像可开始下一次自动握手。APP 接入字段见 [协议 v1](../protocol/v1.md)。

也可单独使用「等待设备」「检测串口」「识别模块」「读取设备」「预检镜像」「写入镜像」「启动 APP」逐步联调。「写入镜像」在 Flash 回读校验后停在 Bootloader。「启动 APP」需要 Bootloader 0.7.0 或更新版本。

示例拓扑按每个 F407 下挂两个 F103 配置。子节点优先执行，失败时其上级暂缓，其他支路继续。模拟运行使用预设节点，不打开 COM 口或 TCP 连接，不接收或发送真实镜像。

## F103 CLI 写入

确认 .bin 是链接到 0x08010800、容量上限 0x2F800 的 F103 APP 镜像，并使用 0.6.0 或更新版本的 Bootloader，并关闭占用 COM 口的串口助手。write-f103 会擦除目标镜像涉及的 Flash 页。预检专用的 9 字节文件无法通过写入向量表检查。

~~~powershell
dotnet run --project cli -c Release -- write-f103 COM3 16 .\F103_App.bin
~~~

CLI 先握手和预检，再分块写入并等待整镜像回读校验。通过后设备留在 Bootloader。失联后可复位设备并重新执行写入。
