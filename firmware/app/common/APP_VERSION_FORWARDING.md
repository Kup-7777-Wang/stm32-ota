# 主控板 APP 转发下游版本查询

本补充适用于 **IC1000 主控板的旧业务 APP**。目标是主控板、EG 和高压泵都运行 APP 时，上位机点击「读取下游 APP 版本」即可读到两块下游板的版本。

主控板能回答自己的 `APP_IDENTIFY`，只能证明 PC 串口的本板解析和应答正常。下游查询还需在主控板 APP 增加一段从 PC 串口到 USART3 的完整转发。

## 1. 数据经过哪里

```text
上位机  ── 0x18，内层 0x16 ──▶ 主控板 APP 的 PC 串口
                                  │ 原始 0x18 帧
                                  ▼
                           USART3 RS485 ──▶ EG 或高压泵
                                  ▲
                                  │ 原始 0x98 帧，内层 0x96
上位机  ◀────── 原始 0x98 ────── 主控板 APP
```

| 对象 | 底板 / 节点 | 波特率与格式 |
| --- | --- | --- |
| 主控板 PC 口 | `9 / 107` | 采用**当前烧录的主控板 APP** 的实际波特率。仓库示例 APP 为 115200 / 8N1，最近修改的 Bootloader 为 57600 / 8N1 |
| 高压泵 RS485 | `16 / 103` | 9600 / 8N1，OTA 寻址帧 |
| EG RS485 | `11 / 108` | 9600 / 8N1，OTA 寻址帧 |

主控板 APP 的这个入口负责读取下游 APP 身份和版本。下游固件写入由主控板 Bootloader 的转发流程处理。

## 2. 改旧主控板 APP 的 PC 串口轮询

1. 同步新版 `ota_app_poll.c/.h`。在头文件里确认已有 `OTA_APP_POLL_GATEWAY_READ`、`OTA_APP_POLL_FORWARD` 和 `forward_target`。工程继续编译 `ota_app.c`、`ota_app_poll.c`、`ota_route.c`。
2. 找到**上位机所连的 PC 串口**的轮询函数。在业务解包的帧边界调用 `OtaApp_PollBuffer()`，把格式参数设成 `OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ`。
3. 增加 `OTA_APP_POLL_FORWARD` 分支。使用本轮窥视得到的连续快照 `head`，移除 `result.consumed` 字节后，把这段快照交给本文件第 3 节的转发函数。

主控板 PC 口只开启 `OTA_APP_POLL_RAW` 时，`0x18` 会走 `OTA_APP_POLL_NOT_OTA`。如果只补上 `OTA_APP_POLL_ADDRESSED`，调用方会按板端模式处理，目标是其他板的有效帧会被静默消费。PC 口使用网关标志才能进入转发分支。

在你已有的轮询循环中，按下面顺序处理状态。这里的 `partial_expired` 仍用现有逻辑，根据最后一个实际收到的字节判断。

```c
OtaAppPollStatus status = OtaApp_PollBuffer(
    &ota_app, head, available,
    OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ,
    partial_expired, &result);

if (status == OTA_APP_POLL_WAIT) {
    return;
}
if (status == OTA_APP_POLL_FORWARD) {
    LegacyRx_Consume(result.consumed);
    MainApp_ForwardVersion(head, &result);
    continue;
}
/* 接着执行工程现有的 CONSUMED 本板应答与 NOT_OTA 业务解包分支。 */
```

转发分支处理的就是上位机发来的完整原始帧，正常为 **31 字节**。使用 `head` 和 `result.consumed` 发送。此时 `result.reply_length` 为零，因为主控板还要等待下游回复。对于异步总线任务，入队前把原始帧、目标地址及序号复制到任务自己持有的内存。

## 3. 把请求接到现有 USART3 事务

把下面两个函数放在旧主控板 APP 的 OTA 适配文件中，并接上表中的旧工程驱动接口。此示例用于可以独占一问一答事务的总线任务。如果有常驻 USART3 DMA、接收任务或主动上报，沿用现有总线任务收包，把下面的匹配条件接入它的回包分发。

| 示例接口 | 接到旧工程的行为 |
| --- | --- |
| `Legacy_Rs485Acquire()` / `Legacy_Rs485Release()` | 获取和释放原有总线事务的使用权，避免与业务请求交叉 |
| `Legacy_Rs485SendAndWaitTc()` | 发出整帧，等待 UART TC，切回可接收状态后返回。发送失败也恢复接收方向 |
| `Legacy_Rs485ReadByte()` | 用现有接收缓冲区或总线驱动读取一个字节，在给定毫秒内返回。成功时带上该字节的接收时间，使用与 `HAL_GetTick()` 相同的时基 |
| `Legacy_PcSend()` | 从上位机所连的 PC 串口发出完整回复。若是异步发送，先把回包复制到持久发送缓冲区 |

```c
#include "main.h"
#include "ota_app_poll.h"

static OtaRouteReceiver downstream_rx;

static OtaRouteStatus MainApp_QueryRs485(const uint8_t *request, uint16_t request_size,
                                       OtaRouteAddress target, uint8_t sequence,
                                       uint8_t reply[OTA_ROUTE_REPLY_MAX], uint16_t *reply_size)
{
    const uint32_t timeout_ms = OtaRoute_ReplyTimeoutMs(0x16U);
    OtaRouteStatus status = OTA_ROUTE_LINK_ERROR;

    *reply_size = 0U;
    if (!Legacy_Rs485Acquire(50U)) {
        return status;
    }

    downstream_rx.count = 0U;
    if (Legacy_Rs485SendAndWaitTc(request, request_size)) {
        uint32_t started_at = HAL_GetTick();
        uint32_t last_rx_tick = started_at;
        status = OTA_ROUTE_NO_REPLY;

        while (true) {
            uint32_t elapsed = (uint32_t)(HAL_GetTick() - started_at);
            uint32_t wait_ms;
            uint32_t received_at;
            uint16_t size;
            uint8_t byte;

            if (elapsed >= timeout_ms) {
                break;
            }
            wait_ms = timeout_ms - elapsed;
            if (wait_ms > 10U) {
                wait_ms = 10U;
            }
            if (!Legacy_Rs485ReadByte(&byte, &received_at, wait_ms)) {
                continue;
            }
            if (downstream_rx.count != 0U &&
                (uint32_t)(received_at - last_rx_tick) >= OTA_APP_FRAME_TIMEOUT_MS) {
                downstream_rx.count = 0U;
            }
            last_rx_tick = received_at;
            size = OtaRoute_ReceiveByte(&downstream_rx, byte);

            if (size == OTA_ROUTE_REPLY_MAX &&
                OtaRoute_CheckReply(downstream_rx.bytes, size, target, sequence, 0x96U) != 0U) {
                uint16_t i;
                for (i = 0U; i < size; ++i) {
                    reply[i] = downstream_rx.bytes[i];
                }
                *reply_size = size;
                status = OTA_ROUTE_OK;
                break;
            }
        }
    }

    Legacy_Rs485Release();
    return status;
}

static void MainApp_ForwardVersion(const uint8_t *request, const OtaAppPollResult *route)
{
    uint8_t reply[OTA_ROUTE_REPLY_MAX];
    uint16_t reply_size;
    OtaRouteStatus status = MainApp_QueryRs485(request, (uint16_t)route->consumed,
                                            route->forward_target, route->forward_sequence,
                                            reply, &reply_size);

    if (status != OTA_ROUTE_OK) {
        reply_size = OtaRoute_WrapReply(route->forward_target.board, route->forward_target.node,
                                       route->forward_sequence, status, NULL, 0U, reply);
    }
    (void)Legacy_PcSend(reply, reply_size);
}
```

`OtaRoute_ReplyTimeoutMs(0x16)` 当前返回 200 ms，从请求发送完成后开始等待。正常 APP 版本回包带有原始 `0x96` 帧，封装后总长为 **88 字节**。`OtaRoute_CheckReply()` 核对目标、序号、内层命令和内外层 CRC。

下游超时时，主控板通过 `OtaRoute_WrapReply()` 返回同地址、同序号的 **14 字节 `0x98`**，状态为 `OTA_ROUTE_NO_REPLY（1）`。RS485 发送失败或总线事务获取失败时返回 `OTA_ROUTE_LINK_ERROR（3）`。主控板向 PC 回送的是整帧，串口发送长度用 `reply_size`。

仓库示例主控板的 USART3 方向控制使用 PD10。MCU 侧低电平发送，高电平接收，光耦后的收发器侧电平相反。旧工程优先复用原有 RS485 发送函数和方向时序。 [板级参考实现](../F107_IC1000_Main_App/Core/Src/ic1000_main_ota.c)

## 4. 下游 APP 检查

仓库版泵板和 EG APP 已经支持寻址查询。如果下游也用了你自己的旧 APP，确认在各自的 RS485 轮询入口开启 `OTA_APP_POLL_ADDRESSED`，按正确的底板和节点初始化 `OtaAppIdentity`，并在同一个 RS485 端口回送通用接口生成的完整应答。下游的版本字段取本板自己的 APP 版本。

## 5. 用抓包定位并验收

先在 PC 串口发送 `A5 5A 01 16 42 00 00 AE F4`。收到 `A5 5A 01 96 42 …` 并确认底板 9、节点 107 后，记下此时成功的**主控板 APP 波特率**。关闭占用该 COM 口的串口助手，再打开上位机的「读取下游 APP 版本」。通过另一路监听主控板 USART3 的 9600 / 8N1 RS485。

| 检查位置 | 预期结果与排查点 |
| --- | --- |
| 主控板 PC 串口 RX | 收到完整 31 字节的 `A5 5A 01 18`。若只收到残帧，检查接收缓冲区、波特率和帧边界 |
| `OtaApp_PollBuffer()` 返回处 | 返回 `OTA_APP_POLL_FORWARD`，检查 `forward_target`、`forward_sequence` 和 `consumed`。若落入业务解包，先检查 PC 口的转发标志和实际输入字节 |
| 主控板 USART3 TX | 出现与 PC 请求字节完全相同的 `0x18`。未发出时，检查转发分支、总线事务及 DE/RE |
| 主控板 USART3 RX | 下游返回匹配的 `0x98`。若收到请求但无回包，检查下游 APP 模式、地址、寻址解析和方向控制 |
| 主控板 PC 串口 TX | 回送同一份 `0x98`。若 485 已有正确回包，检查回送串口、长度和缓冲区生命周期 |
| 上位机模块表 | 两块板的「APP 版本」显示各自实际版本，查询期间主控板和下游板保持运行 APP |

之前的抓包里，PC 发出的 EG 和泵板请求都通过了内外层 CRC，PC 收到的是 `FF FB F1 01 05 00 01`。可以用上表从 PC 收包到 USART3 逐段定位。还需总线抓包确认这段数据来自哪里。

验收时再断开一块下游板，确认该板出现无应答，另一块板的版本仍能读取，并回归普通业务串口帧。

[本板 OTA 通用接入参考](APP_OTA_INTEGRATION.md)
