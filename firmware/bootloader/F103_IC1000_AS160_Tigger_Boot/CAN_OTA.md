# AS160 Tigger CAN 升级

Tigger 是 AS160 的下游设备，运行现有 OTA 协议。AS160 将目标为底板 10、节点 110 的完整 OTA 寻址请求（命令 0x18）放进 ISO-TP 数据，再把 Tigger 回送的完整 0x98 帧转回上游。请求和应答保留原有 OTA 序号及校验。

| 项目 | 配置 |
| --- | --- |
| CAN1 | 500 kbps，PA11 RX、PA12 TX |
| CAN 帧 | Classic CAN，29 位扩展 ID，ISO-TP 普通物理寻址 |
| AS160 → Tigger | 0x18DA6E6D |
| Tigger → AS160 | 0x18DA6D6E |
| OTA 目标 | 底板 10，节点 110 |
| Tigger 接收流控 | BS=0，STmin=2 ms |
| Flash 布局 | Bootloader 0x08000000，状态页 0x08010000，APP 0x08010800 |
| LED | PA15，Bootloader 运行时每 100 ms 翻转一次 |

AS160 使用请求 ID 发送数据和应答所需的 ISO-TP 流控帧，使用应答 ID 接收 Tigger 的数据和流控。AS160 对 0x11 写入开始和 0x13 校验结束需保留长应答超时。

Tigger Bootloader 0.9.1 使用 CAN 发送完成中断和 TIM6 定时发送连续帧。CAN 请求、应答及接收流控参数沿用上表。

Tigger Bootloader 0.9.2 支持每个 `DATA (0x12)` 请求携带最多 512 字节固件数据，兼容原有的 128 字节块。使用 512 字节块时，上游 AS160 Bootloader 需为 0.9.4 或以上。

复位后 5 秒内发送下面的只读 IDENTIFY_BOARD 测试请求，预期外层 0x98 状态 0、内层 0x83，并返回底板 10 和节点 110。整帧作为 ISO-TP 数据提交。

```text
A5 5A 01 18 01 16 00 0A 00 6E 00 41 35 35 41 30 31 30 33 30 31 30 30 30 30 42 31 31 37 0C A7
```

有效请求会将设备留在 Bootloader。超时且已提交的 APP 校验通过时自动启动 APP。升级完成后也可发 RUN_APP，Tigger 在完整应答发出后触发复位。
