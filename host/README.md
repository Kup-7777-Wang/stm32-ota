# STM32 OTA 上位机

## 安装自带固件与离线更新

安装完成后首次打开上位机，预装固件自动进入当前用户的本地固件库。以后双击 `.otapkg`，或在主界面右上角点击「导入固件包」。不需要解压，不需要重新安装软件。打开固件包本身不会发起刷写。

识别设备后，上位机按底板和节点匹配固件。已识别的 APP 仅在目标 APP 版本更高时自动选中。经主控板和进样器查询下游版本仍需网关 APP 支持转发。已进入 Boot 或无法获取版本时，核对模块后在「固件库」点击「选用」。检查本次升级队列并确认设备空闲，再点「一键升级」。手动选择 BIN 和目录的入口仍保留。

安装包和离线包制作方法见 [固件发布说明](installer/FIRMWARE.md)。

使用 Windows 和 .NET 10。Visual Studio 安装“.NET 桌面开发”工作负载后，打开 `Stm32Ota.sln`，将 `Stm32Ota.Gui` 设为启动项目。

- `core` 共用拓扑、升级顺序和执行逻辑。设备协议接入点为 `IUpgradeSession`。
- `cli` 查看拓扑、打印顺序、运行模拟和注入失败。
- `gui` WPF 上位机，支持 IC1000 串口、IC2000 网口和经网关转发的实板升级。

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
dotnet run --project cli --no-build -- simulate f429-network --fail ic2000-pillar
```

## IC2000 中位机与柱箱

当前接入两块板，PC 只接中位机网口。上位机无需 USB-CAN 或串口。

| 升级顺序 | 模块 | 连接 | 底板 / 节点 | APP 文件 |
| --- | --- | --- | --- | --- |
| 1 | 柱箱 STM32F407 | 中位机经 CAN1 转发，500 Kbps | 5 / 205 | `IC2000-PILLARBOX.bin` |
| 2 | 中位机 STM32F429 | PC 经 TCP 直连 | 1 / 429 | `IC2000-MIDDLE.bin` |

1. 将电脑有线网卡设为 `192.168.110.80`，子网掩码为 `255.255.255.0`。现有中位机 Boot 和 APP 都检查来源地址。关闭其他占用中位机连接的测试工具。
2. 选择「IC2000-中位机」，默认目标为 `192.168.110.200:5000`。点击「识别中位机」，核对底板、节点和 UID。识别本机不会要求 APP 重启。Boot 设备会额外查询 APP_STATUS，20 表示空板，0 表示存在有效记录。记录版本和实际运行版本分开显示。更改 IP 或端口会清空已识别身份和本次固件选择。
3. 「识别柱箱与版本」是可选步骤。转发需要中位机 Boot **0.9.7 或更高**，0.9.6 可升级中位机自身。若中位机正运行 APP，查询前会请求确认，临时进入 Boot，结束后尝试恢复中位机 APP。柱箱版本查询不会主动让柱箱进入 Boot。
4. 在对应行选择 BIN，或用「选择固件目录」匹配上表中的文件名。也可以从已导入的固件库选用。可以用行内 × 移除不需要升级的模块。两板 APP 地址均为 `0x08040000`，最大 768 KiB。裸 BIN 依靠文件名和向量作初筛，无法仅凭向量区分两板，务必使用对应工程的原始输出，切勿交换文件名。可选旁车清单与下文格式一致，例如 `IC2000-PILLARBOX.bin.json` 中的 board 应为 5。
5. 确认仪器空闲，点击「一键升级」。仅写入已选模块。先对所有文件做本地预检，再重新识别同一台中位机，进入 Boot 实施传输。每个目标按 512 字节分块，最后一块按实际长度发送。每板都要通过 Flash 回读、提交记录、RUN_APP 和同 UID 的 APP 应答检查。有版本清单时还会核对目标版本。任一模块未通过即停止，不再写后续模块。
6. 只升级柱箱时，若中位机原先运行 APP，成功后会尝试恢复其 APP。原先已在 Boot 时，可以使用「启动中位机 APP」启动已有的有效镜像。升级已开始后取消无法恢复旧镜像，需要重新识别并完整写入。若意外断网后柱箱提示会话忙，请先确认没有其他升级任务，再复位柱箱并重新识别。

联调建议先单独验证中位机，再单独验证柱箱，最后同时选择两份固件。复核日志中的 UID、实际 APP 版本与升级顺序。若更改柱箱节点，请同步修改 `firmware/common/ic2000_pillar_can.h` 和 `host/core/Ic2000Image.cs` 中的节点常量。

在仓库根目录执行 `dotnet run --project .\host\tests -c Release` 可运行离线固件测试和本机 TCP 回环测试。回环测试仅连接本机模拟设备。

## F103 实板升级

1. 关闭占用 COM 口的串口助手。在上位机选择「F103 串口单板」和实际 COM 口。IC1000-PUMP 的 USART1 RS485 选 9600，USART3 调试口选 115200，均为 8N1。界面会按所选波特率自动读取底板和模块身份。旧版 APP 运行时可按复位键。支持 APP 进入升级协议的固件可通过串口请求复位。
2. 识别到底板 16、模块 103 后显示 IC1000-PUMP 的单板清单。可逐行「选择 BIN」，也可「选择固件目录」。目录方式按照模块规定的文件名匹配，当前为 `IC1000-PUMP.bin`。
3. 点击「一键升级」。上位机再次核对底板、模块号和界面所识别的芯片 UID，预检镜像、分块写入并等待 Flash 回读校验，最后发送 RUN_APP。收到应答后最多等待约 5 秒，使用 APP_IDENTIFY 读取同一芯片的运行版本。
4. 同一 APP 应答后显示实际版本。目标版本与运行版本一致时显示「成功」，无固件清单时显示「已运行」。APP 超时时保留 Flash 校验结果并显示「待确认」。收到其他设备应答或版本不符时显示失败。

固件版本可通过与 BIN 放在同一目录的可选清单提供。例子如下，文件名为 `F103_App.bin.json`，四项须对应同一份 BIN。上位机在擦除前核对底板、长度和 CRC32。

```json
{ "board": 16, "size": 1632, "crc32": "44E4F865", "version": "1.0.0" }
```

仪器配置由入口底板、固定拓扑、模块地址和 BIN 文件名组成。支持高压泵、主控板和 EG 直连，也支持经主控板升级高压泵和 EG。APP 接入字段见 [协议 v1](../protocol/v1.md)。

也可单独使用「等待设备」「检测串口」「识别模块」「读取设备」「预检镜像」「写入镜像」「启动 APP」逐步联调。「写入镜像」在 Flash 回读校验后停在 Bootloader。「启动 APP」需要 Bootloader 0.7.0 或更新版本。

CLI 的 `simulate` 命令按预设拓扑模拟子节点优先升级，失败时其上级暂缓。模拟运行不打开 COM 口或 TCP 连接，不接收或发送真实镜像。

WPF 的串口入口均可选择波特率，默认 115200。识别、握手、写入、启动 APP 和版本确认使用所选串口速率。经主控板升级时，此选项设置上位机到主控板的 PC 串口。主控板与下游板的 RS485 速率由对应的固件配置，当前为 9600。

## AS160 与 Tigger 升级

在「IC1000-AS160进样器」拓扑选好 BIN 后点击「一键升级」。上位机按识别到的 Bootloader 版本自动选择每个 DATA 请求的固件大小。

| 升级路径 | 使用 512 字节块的条件 |
| --- | --- |
| 串口直连 AS160 | AS160 Bootloader 0.9.4 或更新版本 |
| 通过 AS160 的 CAN 转发升级 Tigger | AS160 Bootloader 0.9.4 或更新版本，且 Tigger Bootloader 0.9.2 或更新版本 |

任一版本低于要求或无法确认时，使用 128 字节块。升级日志会显示实际采用的 DATA 块上限。

## F103 CLI 写入

确认 .bin 是链接到 0x08010800、容量上限 0x2F800 的 F103 APP 镜像，并使用 0.6.0 或更新版本的 Bootloader，并关闭占用 COM 口的串口助手。write-f103 会擦除目标镜像涉及的 Flash 页。预检专用的 9 字节文件无法通过写入向量表检查。

~~~powershell
dotnet run --project cli -c Release -- write-f103 COM3 16 .\F103_App.bin
~~~

CLI 先握手和预检，再分块写入并等待整镜像回读校验。通过后设备留在 Bootloader。失联后可复位设备并重新执行写入。

## EG 串口直连升级

在 WPF 选择「IC1000-EG（串口直连）」、适配器对应的 COM 口和设备的波特率。当前 EG 固件的 USART1（RS232）为 115200 / 8N1，USART3（RS485）为 9600 / 8N1。上位机在该速率探测原始帧和寻址帧，识别后沿用成功的帧格式。识别到底板 11、节点 108 后，选择 `IC1000-EG.bin` 并点击「升级EG」。

也可以在 `host` 目录运行下面的 CLI 命令。将 `COM5` 换成 USB 转 RS485 的实际端口。

```powershell
dotnet run --project cli -c Release -- upgrade-eg-rs485 COM5 '..\firmware\app\F103_IC1000_EG_App\MDK-ARM\F103_IC1000_EG_App\IC1000-EG.bin'
```

该命令以 9600 8N1 访问 STM32F107 的底板 11、节点 108。验证身份后完成镜像写入、Flash 回读校验和 APP 启动，再确认同一 UID 的 APP 版本。

## 通过 IC1000 主控板升级下游模块

| 升级路径 | 使用 512 字节块的条件 |
| --- | --- |
| 串口直连 IC1000 主控板 | 主控板 Bootloader 0.9.4 或更新版本 |
| 串口直连高压泵 | 泵板 Bootloader 0.9.2 或更新版本 |
| 串口直连 EG（RS232 或 RS485） | EG Bootloader 0.9.1 或更新版本 |
| 主控板 RS485 转发升级泵板或 EG | 主控板 Bootloader 0.9.4 或更新版本，且目标板达到以上版本 |

上位机在写入前按实际识别到的版本选择块大小。任一所需版本过旧或无法确认时使用 128 字节。主控板和下游之间仍使用 9600 8N1。

1. 实板验收使用主控板 Bootloader 0.9.2、泵板 Bootloader 0.9.1 和泵板 APP 1.0.3。
2. 上位机连接主控板 USART1（115200 8N1）。主控板 USART3 通过 RS485 连接泵板 USART1（9600 8N1）。
3. 在 WPF 中选择「IC1000-主控板」和主控板的 COM 口。识别后，为要升级的模块逐行选择 BIN，也可以用「选择固件目录」匹配 `IC1000-EG.bin`、`IC1000-PUMP.bin` 和 `IC1000-HOST.bin`。点击固件旁的「×」可把该模块移出本次升级。
4. 点击「一键升级」。上位机按 EG → 高压泵 → 主控板的顺序处理已选固件，只选一份 BIN 时只升级对应模块。EG 透传要求主控板 Bootloader 0.9.3 或更新版本，主控板 USART3 以 9600 8N1 转发到底板 11、节点 108。
5. 每个模块通过 Flash 回读校验并确认 APP 运行后，才开始下一个。失败、取消或 APP 启动待确认时，后续模块保留为未执行。

完成下游模块升级后，点击串口栏的「启动主控板 APP」，即可让主控板启动已写入的 APP。界面会查询并显示主控板的启动结果。

主控板 APP 运行时，按 APP 自己的 PC 串口波特率连接，点击模块表上方的「读取下游 APP 版本」。上位机经主控板分别向 EG 和高压泵发送寻址 `APP_IDENTIFY`，在表里显示实际运行版本。主控板 APP 需要支持 `0x18` 转发，目标板 APP 需要支持寻址身份查询。旧主控板业务 APP 若只接入本板 OTA 解析，需另外接入 `firmware/app/F107_IC1000_Main_App/Core/Src/ic1000_main_ota.c` 所示的网关转发逻辑。

也可在 `host` 目录用 CLI 联调。将 `COM3` 换成主控板的实际端口，并使用泵板 Keil 工程生成的 BIN。

```powershell
dotnet run --project cli -c Release -- hold-f107-boot COM3
dotnet run --project cli -c Release -- probe-pump-via-host COM3
dotnet run --project cli -c Release -- upgrade-pump-via-host COM3 '..\firmware\app\F103_IC1000_Pump_App\MDK-ARM\F103_IC1000_Pump_App\IC1000-PUMP.bin'
```

识别应返回底板 16、节点 103 和泵板 UID。升级命令让泵板进入 Bootloader，完成预检、写入、Flash 回读校验及启动，再读取同一 UID 的 APP 版本。主控板在此流程中保持 Bootloader 运行。使用 BIN 版本清单时还会核对目标版本。

转发帧沿用 OTA v1 帧头和 CRC16。`0x18` 请求的负载为底板号 `u16`、节点号 `u16` 及原始 OTA 帧的 ASCII 大写十六进制。`0x98` 应答在节点号后增加一个状态字节，`0` 后跟原应答帧的十六进制，`1` 表示目标板无应答，`2` 表示请求无效，`3` 表示主控板 RS485 发送失败。两层帧使用同一序号，多字节字段为小端。当前支持泵板（底板 16、节点 103）和 EG（底板 11、节点 108）。
