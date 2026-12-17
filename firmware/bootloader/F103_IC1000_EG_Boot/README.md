# IC1000 发生器（EG）Bootloader

CubeMX 和 Keil 工程的目标芯片为 STM32F107VCT6。Bootloader 报告底板 11、节点 108、芯片 `0x0107`。节点在 `Core/Inc/boot_board_identity.h` 中配置。

| 接口 | 串口参数 | 升级帧 |
|---|---|---|
| USART1 RS232，PA9 TX、PA10 RX | 115200 8N1 | 直接使用 OTA v1 帧 |
| USART3 RS485，PD8 TX、PD9 RX | 9600 8N1 | 只接受底板 11、节点 108 的寻址帧 |

PD10 在待机和接收时为高电平，发送期间为低电平。LED 在 Bootloader 内每 100 ms 翻转一次。启动后有 5 秒握手窗口。没有有效 APP 时，设备继续等待升级。

| 区域 | 起址 | 容量 |
|---|---|---|
| Bootloader | `0x08000000` | `0x10000` |
| 镜像状态页 | `0x08010000` | `0x800` |
| APP | `0x08010800` | `0x2F800` |

Keil 链接使用 `MDK-ARM/bootloader_flash.sct`。EG APP 应链接到 `0x08010800`，并按该地址设置向量表。

## 串口联调

USART1 用串口助手发送文本 `?`，预期返回 `IC1000_EG_BOOT OK`。也可以从仓库根目录运行 `dotnet run --project .\host\cli -c Release -- identify-f107 COM3`，将 COM3 换成 EG 的 RS232 端口。

USART3 用 USB 转 RS485，按十六进制发送下面这一帧。它封装了 OTA v1 的底板识别请求 `0x03`。

```text
A5 5A 01 18 01 16 00 0B 00 6C 00 41 35 35 41 30 31 30 33 30 31 30 30 30 30 42 31 31 37 B2 A1
```

预期应答以 `A5 5A 01 98 01 4F 00 0B 00 6C 00 00` 开头。应答负载中的 `0B 00` 为底板 11，`6C 00` 为节点 108，最后的 `00` 为成功状态。
