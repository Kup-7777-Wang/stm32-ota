# IC1000 主控板 Bootloader

目标芯片为 CubeMX 工程中的 STM32F107VCT6。USART1（PA9 TX、PA10 RX）通过 RS232 以 57600 8N1 接收 PC 的 OTA v1 命令。Bootloader 报告芯片 `0x0107`、仪器 `0x0003`、角色 `0x0004`、节点 `107`、底板 `9`。

Keil 工程从 `../common` 引入与泵板共用的协议、串口接收、镜像写入与确认代码。`Core/Inc/boot_target.h` 配置本板的存储区，`boot_board_identity.h` 配置产品身份。

| 区域 | 起址 | 容量 |
|---|---|---|
| Bootloader | `0x08000000` | `0x10000` |
| 状态页 | `0x08010000` | `0x800` |
| F107 APP | `0x08010800` | `0x2F800` |

重建 Boot 后，Keil MAP 中 `LR_IROM1` 的起址应为 `0x08000000`、Max 为 `0x10000`。配套 APP 按 `0x08010800` 链接并设置向量表。先确保有按此地址链接的 F107 `.bin`。APP 可接入 `firmware/app/common/ota_app.c` 以支持 APP 身份与版本查询。

## USART1 联调

在上位机选择「IC1000-主控板」、对应 COM 口和 57600。开启自动识别后复位主控板，由上位机在 Bootloader 窗口内确认底板 9、节点 107。识别成功后，可选中主控板的 `IC1000-HOST.bin` 并点击「一键升级」。

当前示例主控板 APP 的 USART1 为 115200。若 APP 与 Bootloader 使用不同速率，先在 57600 下复位并识别 Bootloader。收到 `RUN_APP` 应答后切到 APP 的速率，可查询 APP 版本。需要上位机自动完成 APP 到 Bootloader 再回到 APP 的过程时，两段固件的 PC 串口须使用同一波特率。

## USART3 下游

Bootloader 0.9.3 可以经 USART3 转发泵板（底板 16、节点 103）和 EG（底板 11、节点 108）的升级请求。USART3 为 9600 8N1，PD8 发送、PD9 接收。光耦反相，PD10 待机和接收时为高，发送期间为低，收发器侧 DE2 的电平与 PD10 相反。主控板自身 APP 的升级命令由 USART1 处理。

识别主控板后，选择泵板或 EG 对应行，经「高级」执行识别。USART3 上可抓到以 `A5 5A 01 18` 开头的 31 字节请求。目标板断开时，主控板会向上位机返回 `0x98` 状态 `01`。识别成功后绑定对应 BIN，再点击「一键升级」。仅升级下游板时，结束后可用「启动主控板 APP」返回主控板的 APP。
