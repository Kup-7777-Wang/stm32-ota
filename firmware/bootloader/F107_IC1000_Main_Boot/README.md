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

Bootloader 0.9.3 可以经 USART3 转发泵板（底板 16、节点 103）和 EG（底板 11、节点 108）的升级请求。USART3 为 9600 8N1，PD8 发送、PD9 接收。光耦反相，PD10 待机和接收时为高，发送期间为低，收发器侧 DE2 的电平与 PD10 相反。主控板自身 APP 的升级命令由 USART1 处理。

从仓库根目录先锁定主控板 Bootloader，确认输出底板 9、节点 107、版本 0.9.3，再识别泵板。锁定和识别命令均不写入 Flash。

```powershell
dotnet run --project .\host\cli -c Release -- hold-f107-boot COM3
dotnet run --project .\host\cli -c Release -- probe-pump-via-host COM3
```

识别时可在 USART3 上抓到以 `A5 5A 01 18` 开头的 31 字节请求。泵板断开时，主控板仍会发送请求，随后向上位机返回 `0x98` 状态 `01`。泵板接上并识别成功后，可用 `upgrade-pump-via-host` 写入泵板 APP。结束后执行 `run-f107 COM3` 可让主控板回到自己的 APP。

EG 从 WPF 的「IC1000-主控板」拓扑中选择对应行，绑定 `IC1000-EG.bin` 后升级。
