# AS160 CAN 升级接口

## AS160 通过 CAN 升级 Tigger

将 PC 连接到 AS160 的 UART4，串口设为 115200 / 8N1。上位机使用「IC1000-AS160进样器」拓扑，触发板镜像分配给 Tigger 行。

| 方向 | 协议 |
| --- | --- |
| PC → AS160 UART4 | OTA 寻址请求 0x18，底板 10、节点 110 |
| AS160 → Tigger | 500 kbps CAN，29 位 ID 0x18DA6E6D，ISO-TP |
| Tigger → AS160 | 500 kbps CAN，29 位 ID 0x18DA6D6E，ISO-TP |
| AS160 UART4 → PC | Tigger 的 OTA 寻址应答 0x98 |

AS160 Bootloader 0.9.2 支持该转发。它核对下游应答的目标、序号、命令及内外层 CRC 后将原始应答返回 PC。发给进样器自身的直连升级仍走 UART4。Tigger 的 RUN_APP 由 Tigger 执行，AS160 保持在 Bootloader。

AS160 Bootloader 0.9.3 和 Tigger Bootloader 0.9.1 使用 CAN 发送完成中断唤醒升级任务，并用 TIM6 按对端的 STmin 定时发送连续帧。CAN ID、500 kbps 波特率、ISO-TP 流控和 OTA 寻址帧格式沿用现有配置。

AS160 Bootloader 0.9.4 和 Tigger Bootloader 0.9.2 支持每个 `DATA (0x12)` 请求携带最多 512 字节固件数据，也接受原有的 128 字节块。一个满块是 529 字节 OTA 内帧，寻址封装后是 1071 字节 ISO-TP 数据。上位机按两端 Bootloader 版本选择块大小，见[上位机升级说明](../../../host/README.md#as160-与-tigger-升级)。

联调时先用上位机握手锁定 AS160 Bootloader，再在 Tigger 复位后的 5 秒内向 AS160 UART4 发送下列十六进制帧。预期 UART4 收到外层 0x98、底板 10、节点 110、状态 0，内层命令为 0x83。初测可只选择 Tigger 的 BIN。

    A5 5A 01 18 01 16 00 0A 00 6E 00 41 35 35 41 30 31 30 33 30 31 30 30 30 30 42 31 31 37 0C A7

若 Tigger APP 已启动且尚未实现 CAN OTA 握手，需要复位 Tigger 进入 Bootloader。升级后的 APP 回读也需要 Tigger APP 响应 0x16。

## 通过 CAN 升级 AS160 本体

PC 通过现有入口连接网关。网关将 AS160 的完整 OTA 寻址请求帧 `0x18` 作为 ISO-TP 数据发送，并把收到的 OTA 寻址应答 `0x98` 转回 PC。网关传送原始字节，保留 OTA 帧的地址、序号和校验。CAN 上的分帧、流控和重组由 ISO-TP 处理。

| 项目 | 配置 |
| --- | --- |
| CAN1 | 500 kbps，PA11 RX，PA12 TX |
| CAN 格式 | Classic CAN，29 位扩展数据帧，ISO-TP 普通物理寻址 |
| 网关发往 AS160 | `0x18DA6DF1` |
| AS160 发往网关 | `0x18DAF16D` |
| OTA 目标 | 底板 `10`，节点 `109` |
| AS160 接收流控 | `BS=0`，`STmin=2 ms` |

网关使用请求 ID 发送 OTA 数据和应答所需的 ISO-TP 流控帧，在应答 ID 上接收分片和流控。最后一片按有效长度发送，接收端也接受补齐至 8 字节的最后一片。

初次联调时，在 AS160 复位后的升级窗口内，通过网关发下面的只读 `IDENTIFY_BOARD` 请求。该报文整体作为 ISO-TP 数据发送。预期收到 OTA 外层 `0x98`、状态 `0`、内层 `0x83`，其中底板为 `10`、节点为 `109`。

`A5 5A 01 18 01 16 00 0A 00 6D 00 41 35 35 41 30 31 30 33 30 31 30 30 30 30 42 31 31 37 D9 F9`

后续用同一路径转发镜像预检、写入、校验和启动请求。`BEGIN` 擦除和 `END` 回读校验沿用串口升级的长应答超时。`RUN_APP` 在完整应答发出后触发复位。

ISO-TP 的分帧与流控格式可查阅 [Linux 内核 ISO-TP 文档](https://docs.kernel.org/networking/iso15765-2.html)。
