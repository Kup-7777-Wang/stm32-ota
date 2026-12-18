# 在现有 APP 的串口轮询中接入 OTA

在业务解包前调用 `OtaApp_PollBuffer()`。它从接收缓冲区头部判断一帧，支持上位机的 `APP_IDENTIFY`（`0x16`）和 `ENTER_BOOTLOADER`（`0x17`），也支持通过 RS485 收到的寻址封装（`0x18`）。

## 添加源文件

- 将 `ota_app.c`、`ota_app_poll.c`、`ota_route.c` 加入旧 APP 工程。
- 将 `ota_app.h`、`ota_app_poll.h`、`ota_route.h` 所在目录加入编译器的 Include Paths。仓库中的 `ota_route.c/.h` 位于 `firmware/common`。
- 初始化 `OtaAppIdentity` 和 `OtaApp`。芯片、仪器、角色、底板号、节点号和 UID 与该板的 Bootloader 一致。版本填 APP 实际版本，UID 和 Flash 容量从本机读取。
- 将设备是否允许进入升级的判断传给 `OtaApp_Init(&ota_app, &identity, CanEnterBootloader, context)`。根据实际业务状态放行，例如泵停止或设备已进入维护模式。回调可能因串口重试重复调用，业务清理应能重复执行。

仓库已联调的身份配置如下。新增板型时使用该板 Bootloader 的身份配置。

| 板子 | 芯片 | 仪器 | 角色 | 底板 | 节点 |
| --- | --- | --- | --- | --- | --- |
| IC1000 高压泵 | 0x0103 | 0x7FFF | 3 | 16 | 103 |
| IC1000 EG | 0x0107 | 0x0003 | 5 | 11 | 108 |
| IC1000 主控板 | 0x0107 | 0x0003 | 4 | 9 | 107 |

## 接入轮询

函数只看缓冲区头部。业务协议已经开始接收一帧时，继续由业务解包器处理到帧边界。使用环形缓冲区时，可以把头部最多 `OTA_APP_POLL_MAX_REQUEST_SIZE` 字节复制到临时区，跨回绕拼成一个连续快照。取快照时保留原缓冲区的读位置。

| 返回值 | 调用方操作 |
| --- | --- |
| `OTA_APP_POLL_WAIT` | 保留当前数据，下一轮再判断 |
| `OTA_APP_POLL_NOT_OTA` | 把原始数据交给业务解包器 |
| `OTA_APP_POLL_CONSUMED` | 从原缓冲区移除 `result.consumed` 字节。有应答时从原端口发送。寻址目标是其他板时，应答长度为零 |
| `OTA_APP_POLL_FORWARD` | 主控板接到有效的下游版本查询，将原始帧交给 RS485 转发层 |

帧头、版本、命令、长度和 CRC16 都通过后才消费 OTA 帧。分段到达时，以接收端**最后一个字节的实际到达时间**判断候选帧是否超时。现有 OTA 以 20 ms 作为参考；一次硬件 UART IDLE 中断可以通知有数据可读，候选帧仍可保留到软件超时。候选帧超时且仍不完整时，函数把原始数据交回业务解包器。

下面的 `LegacyRx_*`、`Legacy_ParseOneAtHead`、`Legacy_SendAndWaitTxComplete` 对应旧工程已有的缓冲区、解包和发送接口。例子按一轮处理当前缓冲区中的所有可处理帧编写。

```c
void App_ParsePoll(void)
{
    uint8_t head[OTA_APP_POLL_MAX_REQUEST_SIZE];
    OtaAppPollResult result;
    size_t available;

    while ((available = LegacyRx_Peek(head, sizeof(head))) != 0U) {
        if (LegacyRx_AtFrameBoundary()) {
            bool expired = LegacyRx_IdleForMs(OTA_APP_FRAME_TIMEOUT_MS);
            OtaAppPollStatus status = OtaApp_PollBuffer(
                &ota_app, head, available, ota_port_formats, expired, &result);

            if (status == OTA_APP_POLL_WAIT) {
                return;
            }
            if (status == OTA_APP_POLL_CONSUMED) {
                LegacyRx_Consume(result.consumed);
                if (result.reply_length != 0U &&
                    Legacy_SendAndWaitTxComplete(result.reply, result.reply_length) &&
                    result.reset_after_tx) {
                    NVIC_SystemReset();
                    return;
                }
                continue;
            }
        }

        if (!Legacy_ParseOneAtHead()) {
            return;
        }
    }
}
```

业务解包函数成功时消费一帧。如果当前是噪声且要继续找帧头，每次跳过一个字节，再回到循环判断下一处头部，避免整段搜索业务帧头时跨过 OTA 帧。业务帧的有效载荷始终由业务解包器处理。如果旧协议本身能生成与 OTA 完全相同的有效帧，需要调整协议标识或使用不同的串口。

## 串口和复位

- RS232 直连使用 `OTA_APP_POLL_RAW`。EG 的 RS485 使用 `OTA_APP_POLL_ADDRESSED`。高压泵保留已联调的兼容方式时，其 RS485 可设成 `OTA_APP_POLL_RAW | OTA_APP_POLL_ADDRESSED`；共享总线优先用寻址帧，以免多个设备应答同一个无地址请求。
- 发送复用该端口原有的 RS485 方向控制。接受进入升级后，等待 UART TC（最后停止位发送完成），再执行软件复位，由现有 Bootloader 的握手窗口接管。若用 DMA 异步发送，给发送缓冲区留出直到 UART TC 的生命周期，并在完成事件中执行复位。
- 主控板 APP 的 PC 口用 `OTA_APP_POLL_RAW | OTA_APP_POLL_GATEWAY_READ` 支持本板请求和下游版本查询。升级下游固件仍由 Bootloader 负责转发。

## 主控板 APP 读取下游版本

主控板 APP 运行时，上位机发送由 `0x18` 封装的 `APP_IDENTIFY`。在 PC 口调用 `OtaApp_PollBuffer()` 时开启 `OTA_APP_POLL_GATEWAY_READ`，再在业务解包前增加这个分支。泵板和 EG 的 RS485 入口继续用 `OTA_APP_POLL_ADDRESSED`。

```c
if (status == OTA_APP_POLL_FORWARD) {
    LegacyRx_Consume(result.consumed);
    MainApp_ForwardVersion(head, &result);
    continue;
}
```

`head` 是轮询时复制的连续快照。使用同一份原始数据从主控板 USART3 发出，帧头、地址、序号和 CRC 都随原帧转发。接收下游回复后，将完整的 `0x98` 原样从主控板 PC 口发回。示例中的 `MainApp_QueryRs485` 对接旧工程原有的 USART3 事务接口。

```c
static void MainApp_ForwardVersion(const uint8_t *request, const OtaAppPollResult *route)
{
    uint8_t reply[OTA_ROUTE_REPLY_MAX];
    uint16_t size = 0U;
    OtaRouteStatus status;

    status = MainApp_QueryRs485(request, (uint16_t)route->consumed,
                               reply, sizeof(reply), &size,
                               route->forward_target, route->forward_sequence);
    if (status == OTA_ROUTE_OK &&
        (size > sizeof(reply) ||
         OtaRoute_CheckReply(reply, size, route->forward_target, route->forward_sequence, 0x96U) == 0U)) {
        status = OTA_ROUTE_NO_REPLY;
    }
    if (status != OTA_ROUTE_OK) {
        size = OtaRoute_WrapReply(route->forward_target.board, route->forward_target.node,
                                 route->forward_sequence, status, NULL, 0U, reply);
    }
    (void)Legacy_SendAndWaitTxComplete(reply, size);
}
```

`MainApp_QueryRs485` 在旧工程的同一个 RS485 事务或串口任务中执行，发送完成后切回接收。可用 `OtaRoute_ReceiveByte()` 拼帧，在 `OtaRoute_ReplyTimeoutMs(0x16)` 的窗口内只接收地址、序号及内层命令 `0x96` 匹配的回复，其余帧按旧总线调度处理。发送错误返回 `OTA_ROUTE_LINK_ERROR`，超时返回 `OTA_ROUTE_NO_REPLY`，拿到有效帧返回 `OTA_ROUTE_OK`。完整的板级参考在 `../F107_IC1000_Main_App/Core/Src/ic1000_main_ota.c` 的 `forward_downstream()`。

先在 PC 口用串口助手发 `A5 5A 01 16 42 00 00 AE F4` 确认主控板 APP 的实际波特率和身份应答。再点击上位机的「读取下游 APP 版本」，在 USART3 的 9600 / 8N1 总线上抓包。若 PC 口已收到完整的 `A5 5A 01 18` 而 USART3 上无同样的帧，检查 PC 口的转发标志和 `OTA_APP_POLL_FORWARD` 分支。若 USART3 有请求而无 `0x98`，检查对应下游板的运行模式、地址和 RS485。若 USART3 已有有效 `0x98`，检查主控板回送至 PC 口的数据是否完整。
