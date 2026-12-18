# 旧工程 APP 在线升级接入与调试参考

本文件可连同旧 APP 工程和 OTA 公共源码交给代码助手。目标是在原有串口轮询解包的帧边界加入 OTA 识别。上位机可以读取 APP 身份和版本，设备允许升级时可以通过串口请求软复位，随后由现有 Bootloader 接管升级。

## 1. 接手工程时先确认

记录以下项目的实际文件和函数位置，再决定修改点。旧工程的函数名、串口号和引脚以工程及原理图为准。

| 要确认的内容 | 从哪里找 |
| --- | --- |
| Keil 工程、构建目标、芯片型号、APP 版本 | `.uvprojx`、版本头文件 |
| 对应的 Bootloader 和板卡身份 | 对应 Bootloader 的 `boot_board_identity.h`、`boot_target.h` |
| 串口接线、波特率、收发方向 | 工程的 `.ioc`、串口初始化、原理图 |
| 缓冲区生产者和消费者 | UART/DMA 中断、接收回调、周期任务 |
| 业务协议帧边界、半帧及噪声处理 | 旧解包函数和状态机 |
| 发送完成事件、RS485 DE/RE 控制 | 旧发送接口、UART TC 处理或 DMA 发送回调 |
| 当前允许复位进入升级的业务状态 | 设备的空闲、停止和维护状态判定 |
| APP 实际链接地址、向量表、镜像导出位置 | 链接配置、MAP、`SystemInit` 或 `main` |

优先改动旧工程自己的 OTA 适配文件、轮询入口、必要的 APP 链接配置和工程文件。复用原有 UART 中断、DMA、业务解包和 RS485 驱动。旧工程缺少 RX 时间戳、缓冲区窥视或发送完成接口时，补到对应驱动或应用适配层。

## 2. 公共源码与工程配置

| 仓库目录 | 文件 | 用途 |
| --- | --- | --- |
| `firmware/app/common` | `ota_app.c`、`ota_app.h` | APP 身份应答和进入 Bootloader 请求 |
| `firmware/app/common` | `ota_app_poll.c`、`ota_app_poll.h` | 从接收缓冲区头部判帧 |
| `firmware/common` | `ota_route.c`、`ota_route.h` | RS485 寻址帧编解码 |

把三个 `.c` 加入 Keil APP 工程组，头文件目录加入 Include Paths。用现有的源码包移植时，这六个源码文件可以放在旧 APP 工程的同一个 `OTA` 目录。仓库中的 `tests/` 用于主机测试，单独编译。

## 3. 身份、链路与升级顺序

下表是当前项目的已知参数。移植到其他板或变体时，查目标 Bootloader、板卡配置和上位机支持范围后填写。

| 板卡 | 芯片 ID | 仪器 ID | 角色 | 底板 / 节点 | 建议 BIN 文件名 |
| --- | --- | --- | --- | --- | --- |
| IC1000 高压泵 | `0x0103` | `0x7FFF` | `3` | `16 / 103` | `IC1000-PUMP.bin` |
| IC1000 EG | `0x0107` | `0x0003` | `5` | `11 / 108` | `IC1000-EG.bin` |
| IC1000 主控板 | `0x0107` | `0x0003` | `4` | `9 / 107` | `IC1000-HOST.bin` |

EG 工程路径保留了历史名称 `F103_IC1000_EG_App`，当前实际芯片按 STM32F107 配置。

| 当前板的接口 | 参数 | `OtaApp_PollBuffer` 接收格式 |
| --- | --- | --- |
| 高压泵 USART3，RS232 | 115200 / 8N1 | `OTA_APP_POLL_RAW` |
| 高压泵 USART1，RS485 | 9600 / 8N1 | 经主控板透传使用 `OTA_APP_POLL_ADDRESSED`。需要兼容现有 RS485 直连原始帧时，可在该接口同时开启 `OTA_APP_POLL_RAW` |
| EG USART1，RS232 | 115200 / 8N1 | `OTA_APP_POLL_RAW` |
| EG USART3，RS485 | 9600 / 8N1 | `OTA_APP_POLL_ADDRESSED` |
| 主控板 USART1，PC 串口 | 仓库示例 APP 为 115200 / 8N1，以实际烧录的 APP 配置为准 | 本板识别用 `OTA_APP_POLL_RAW`，读取下游版本时再开启 `OTA_APP_POLL_GATEWAY_READ` |
| 主控板 USART3，下游 RS485 | 9600 / 8N1 | 由网关转发层处理。APP 可转发版本查询，升级固件时由 Bootloader 转发 |

主控板透传 EG 需要 Bootloader 0.9.3 或更新版本。当前上位机的一键升级按已选固件执行 EG → 高压泵 → 主控板。只选下游板时，可以用「启动主控板 APP」结束主控板的 Bootloader 会话。

如果要在主控板 APP 运行时读取下游版本，除本板 OTA 接入外，还要实现 PC 口的 `OTA_APP_POLL_FORWARD` 分支。按 [主控板转发示例](README.md#主控板-app-读取下游版本) 接入现有 USART3 总线事务。将原始寻址请求发到下游，把匹配的 `0x98` 应答回送 PC。只接入本节的本板轮询示例时，主控板本身会回答版本查询，下游版本查询需要这个转发分支。

## 4. 接入示例

示例按当前高压泵的身份给出，`APP_VERSION_*` 和 `Legacy_*` 由旧工程提供。其他板使用上表和目标 Bootloader 的实际身份。这里的 UART 读写、维护状态和缓冲区操作都是适配接口，接手工程后要替换成实际函数。

```c
#include "main.h"
#include "ota_app_poll.h"

static OtaApp app_ota;
static OtaAppIdentity app_identity = {
    .chip = 0x0103U,
    .version_major = APP_VERSION_MAJOR,
    .version_minor = APP_VERSION_MINOR,
    .version_patch = APP_VERSION_PATCH,
    .instrument = 0x7FFFU,
    .role = 3U,
    .node = 103U,
    .board = 16U
};

static bool App_CanEnterBootloader(void *context)
{
    (void)context;
    return Legacy_CanRestartForUpgrade();
}

void App_InitOta(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t i;

    app_identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    for (i = 0U; i < sizeof(app_identity.uid); ++i) {
        app_identity.uid[i] = uid[i];
    }
    OtaApp_Init(&app_ota, &app_identity, App_CanEnterBootloader, NULL);
}

void App_PollSerial(void *port, uint8_t ota_formats)
{
    uint8_t head[OTA_APP_POLL_MAX_REQUEST_SIZE];
    OtaAppPollResult result;
    uint32_t last_rx_tick;
    size_t count;

    while ((count = Legacy_PeekRx(port, head, sizeof(head), &last_rx_tick)) != 0U) {
        if (Legacy_AtFrameBoundary(port)) {
            bool expired = (uint32_t)(HAL_GetTick() - last_rx_tick) >= OTA_APP_FRAME_TIMEOUT_MS;
            OtaAppPollStatus status = OtaApp_PollBuffer(
                &app_ota, head, count, ota_formats, expired, &result);

            if (status == OTA_APP_POLL_WAIT) {
                return;
            }
            if (status == OTA_APP_POLL_CONSUMED) {
                Legacy_ConsumeRx(port, result.consumed);
                if (result.reply_length != 0U &&
                    Legacy_SendAndWaitForTc(port, result.reply, result.reply_length) &&
                    result.reset_after_tx) {
                    NVIC_SystemReset();
                    return;
                }
                continue;
            }
        }

        if (!Legacy_ParseOneAtHead(port)) {
            return;
        }
    }
}
```

### 适配函数的约定

- 在串口轮询开始前调用 `App_InitOta()`。身份对象应长期有效。UID 读取必须保留原始 12 字节的顺序，与 Bootloader 一致。其他 STM32 系列用其实际设备头文件和对应取值方式。
- `Legacy_PeekRx` 只读不弹出。若为环形缓冲区，在回绕处按接收顺序拼出连续快照，最多复制 `OTA_APP_POLL_MAX_REQUEST_SIZE` 字节，目前是 63 字节。对于 ISR/DMA 并发生产者，沿用旧驱动的同步方式，保证快照和读位置稳定。同一串口只保留一个缓冲区消费者。
- `last_rx_tick` 记录最后一个字节实际到达的时间，与 `HAL_GetTick()` 使用同一时基。20 ms 是当前协议的参考字节间隔超时。缓存里的完整帧仍可被处理，周期轮询晚于 20 ms 本身不会使完整帧失效。UART IDLE 事件可用于唤醒轮询，软件仍按最后收字节的时刻判断残缺帧。
- `Legacy_AtFrameBoundary` 在业务解包器等待新帧头时返回真。如果业务解析器已接收了某帧的一部分，继续由它处理到帧边界。若旧协议检查整帧后才消费，且每轮都从该帧的头部开始，可结合实际帧头识别保证这个约定。
- `Legacy_ParseOneAtHead` 返回真时必须推进读位置，例如消费一帧业务数据，或跳过一个前导噪声字节。半帧留在缓冲区，等待更多数据。如果原函数会一次跳到后面的业务帧头，要把跳过噪声的过程改为逐字节检查 OTA 候选，避免越过合法 OTA 帧。遇到串口溢出或 DMA 覆盖，按旧驱动的丢帧和重新同步策略恢复。
- `Legacy_SendAndWaitForTc` 在原端口发送，实际到达 UART TC 后才报告成功。RS485 发送前切换到 TX，最后一个停止位发完后切回 RX。异步发送时，须把回包复制到持久发送缓冲区，把复位请求绑定到本次发送，在该端口的 UART TC 完成事件里处理。发送失败或超时应保留 APP 运行，由上位机重试。
- `Legacy_CanRestartForUpgrade` 使用项目真实的空闲或维护条件。现场输出已到允许重启的状态才放行。上位机可能重试，重复请求的准备动作应可重复执行。首次调试可先验证忙状态返回，再在可重启状态验证软复位。

## 5. 抓包与返回值

原始帧格式为 `A5 5A | 版本 01 | 命令 | 序号 | 长度 u16 | 数据 | CRC16 u16`。长度和 CRC 按小端编码。CRC 覆盖从版本字节到数据结尾，使用初值 `0xFFFF`、多项式 `0x1021`。寻址请求 `0x18` 的载荷由底板号 u16、节点号 u16 和内层帧的大写 ASCII HEX 组成，内外层序号一致。寻址响应命令为 `0x98`。

| 请求 | 在 APP 内的行为 |
| --- | --- |
| `0x16 APP_IDENTIFY` | 应答 `0x96`，包含 APP 版本、运行模式、底板、节点和 UID |
| `0x17 ENTER_BOOTLOADER` | 请求包含底板 u16、节点 u16、UID 12 B。应答 `0x97`，状态 0 表示接受，1 表示身份不匹配，2 表示业务忙。只有状态 0 且回包发完后才复位 |
| 合法寻址帧发给同一总线上的其他板 | 返回 `OTA_APP_POLL_CONSUMED`、原帧字节数和零应答长度，保持总线安静 |
| 主控板 PC 口开启转发标志后收到下游版本查询 | 返回 `OTA_APP_POLL_FORWARD`，由主控板应用通过 USART3 完成转发 |
| 非 OTA、CRC 错误或已超时的残缺候选 | 返回 `OTA_APP_POLL_NOT_OTA`，读位置由业务解析处理 |
| 有效前缀但还没收完整 | 返回 `OTA_APP_POLL_WAIT`，保持读位置 |

以下均为只查询身份的十六进制请求，序号为 `42`。使用对应接口和波特率，预期收到序号相同的 `96` 或 `98` 应答。

```text
RS232 原始帧
A5 5A 01 16 42 00 00 AE F4

高压泵 RS485 寻址帧，底板 16，节点 103
A5 5A 01 18 42 16 00 10 00 67 00 41 35 35 41 30 31 31 36 34 32 30 30 30 30 41 45 46 34 2C 82

EG RS485 寻址帧，底板 11，节点 108
A5 5A 01 18 42 16 00 0B 00 6C 00 41 35 35 41 30 31 31 36 34 32 30 30 30 30 41 45 46 34 CD 34
```

上位机在 APP 运行时可能先发 Bootloader 的 `0x03` 身份探测，再发 `0x16`。本入口处理 APP 的身份和复位命令，写入镜像、回读校验和 `RUN_APP` 由 Bootloader 处理。

## 6. APP 分区、导出和首次安装

当前三个已联调的 IC1000 目标以 `0x08010800` 为 APP 和向量表起址，APP 区长度为 `0x2F800`，Flash 上界为 `0x08040000`。迁移到其他目标时按该 Bootloader 的布局校对。若旧工程启用了自定义 scatter 文件，以 MAP 里的实际链接结果为准。

1. 在 MAP 核对 APP 加载区和 `__Vectors`。初始化中断前确立 APP 的 VTOR，并检查后续初始化是否又覆盖它。仓库三个示例 APP 使用 Keil 启动符号 `__Vectors`。
2. 导出以 APP 向量表为开头的裸 BIN。检查镜像头部的初始 MSP 落在目标芯片 RAM，复位向量为 Thumb 地址且指向 APP 区。使用固件目录匹配功能时按上表命名。

   ```powershell
   & 'D:\Keil_v5\ARM\ARMCC\bin\fromelf.exe' --bin --output='IC1000-PUMP.bin' '.\目标工程.axf'
   ```

   按当前工程使用的 Keil 工具链替换工具路径和 AXF。若同名存在 `.bin.json`，同步更新底板、长度、CRC32 和 APP 版本，避免旧清单校验失败。
3. 首次给还未接入 OTA 的旧 APP 安装新版时，复位设备并从已有 Bootloader 的升级窗口开始，通过上位机正常写入和提交。当前 Bootloader 的 APP 启动依赖有效镜像记录，直接用调试器只写 APP 数据区可能无法通过启动检查。
4. 安装后，上位机从运行中的 APP 开始升级应看到 `0x16` 身份确认、`0x17` 应答、软复位、同 UID 的 Bootloader 握手、写入、回读校验、`RUN_APP` 和新版 APP 版本确认。

## 7. 调试顺序与验收

| 现象或检查 | 推荐断点及检查项 |
| --- | --- |
| 发身份查询后 APP 没回应 | 先检查 UART 收到的原始字节和缓冲区计数，再断到 `App_PollSerial`、`OtaApp_PollBuffer`。检查 `ota_formats`、波特率、帧边界、是否由其他任务先消费 |
| 数据分两轮到达 | 第一轮 `WAIT` 且读位置不变。补齐后只消费本帧。再测 OTA 帧与业务帧前后粘连，以及环形回绕 |
| 回了 `0x97` 但未复位 | 检查 `result.reset_after_tx`。状态 1 核对底板、节点、UID，状态 2 检查设备升级许可。状态 0 检查 UART TC、RS485 方向和软件复位调用 |
| 复位后找不到 Bootloader | 检查当前串口在 Bootloader 是否启用、波特率及握手是否赶上窗口。主控板场景同时检查 USART3 转发、底板和节点 |
| 写入通过，启动后业务中断失效 | 核对 MAP、VTOR、启动文件和实际中断向量，再查 UART 或 RTOS 初始化 |
| 业务收包回归 | 发送正常业务帧、载荷含 `A5 5A` 的业务帧、坏 CRC OTA 和有效帧前的噪声。确认业务帧能正常解析，错误数据不会触发复位 |
| 共享 RS485 | 地址 16/103 只由泵板回，地址 11/108 只由 EG 回。验证应答尾部完整和方向切换 |

上位机启动命令，在 `stm32-ota` 仓库根目录运行。

```powershell
dotnet run --project .\host\gui -c Release
```

交付给用户时给出实际修改的文件和函数、目标板与串口参数、Keil 构建和 MAP 结果，以及已实测、未实测的项目。实板闭环以运行中的 APP 无需手动复位即可升级、写入后读回同 UID 的新 APP 版本、旧业务帧继续正常为验收条件。

## 仓库内参考

- [公共轮询接口与简版示例](README.md)
- [OTA v1 协议](../../../protocol/v1.md)
- [高压泵 APP 工程说明](../F103_IC1000_Pump_App/README.md)
- [EG APP 工程说明](../F103_IC1000_EG_App/README.md)
- [主控板 APP 工程说明](../F107_IC1000_Main_App/README.md)
- [上位机操作手册](../../../host/README.md)
