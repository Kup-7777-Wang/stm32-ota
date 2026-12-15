# IC1000 主控板 Bootloader

目标芯片为 CubeMX 工程中的 STM32F107VCT6。USART1（PA9 TX、PA10 RX）以 115200 8N1 接收 PC 的 OTA v1 命令。Bootloader 报告芯片 `0x0107`、仪器 `0x0003`、角色 `0x0004`、节点 `107`、底板 `9`。

Keil 工程从 `../common` 引入与泵板共用的协议、串口接收、镜像写入与确认代码。`Core/Inc/boot_target.h` 配置本板的存储区，`boot_board_identity.h` 配置产品身份。

| 区域 | 起址 | 容量 |
|---|---|---|
| Bootloader | `0x08000000` | `0x10000` |
| 状态页 | `0x08010000` | `0x800` |
| F107 APP | `0x08010800` | `0x2F800` |

重建 Boot 后，Keil MAP 中 `LR_IROM1` 的起址应为 `0x08000000`、Max 为 `0x10000`。配套 APP 按 `0x08010800` 链接并设置向量表。先确保有按此地址链接的 F107 `.bin`。APP 可接入 `firmware/app/common/ota_app.c` 以支持 APP 身份与版本查询。

## USART1 联调

在仓库根目录用 CLI 操作。复位后 5 秒内识别设备，或先运行写入命令，再在其 30 秒等待窗口内复位。写入只接受底板 9、节点 107 的 F107 Bootloader。

```powershell
dotnet run --project .\host\cli -c Release -- identify-f107 COM5
dotnet run --project .\host\cli -c Release -- check-f107 COM5 .\IC1000-HOST.bin
dotnet run --project .\host\cli -c Release -- write-f107 COM5 .\IC1000-HOST.bin
dotnet run --project .\host\cli -c Release -- run-f107 COM5
```

写入成功代表设备已完成 Flash 回读校验。`run-f107` 显示 `RUN_APP` 应答，随后可通过 APP 心跳或业务应答检查启动。

## USART3 下游

USART3 使用 PD8/PD9，PD10 为 485 方向脚。此版 Bootloader 仅在 USART1 处理自升级，USART3 保持 CubeMX 的初始接收状态。泵板现用 9600，主控板生成的 USART3 配置为 115200。接入下游转发前，需确认淋洗液板的波特率和共享总线的目标选择方式。现有 OTA v1 的无地址握手应通过已选定的单一端点发送。
