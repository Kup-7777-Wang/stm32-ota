# IC2000 中位机网络 Bootloader

中位机 Boot 0.9.7，仪器 1、底板 1、角色 1、节点 429。PC 通过 TCP 升级本机，或用 [柱箱联调命令](tests/tcp/PILLAR.md) 透传至 F407ZG。CAN1 500 kbit/s，柱箱底板 5，节点宏在 [ic2000_pillar_can.h](../../common/ic2000_pillar_can.h)。路由请求只允许柱箱目标，转发 RUN_APP 不复位中位机。WPF 界面未改。

## 首次上板

1. 确认板卡是 1 MiB 单 Bank 的 F429ZG，DB1M 为 0，供电为 3.3 V（擦写按 2.7–3.6 V 配置）。程序只检查选项字节，不更改它们。先备份旧 Boot、APP 和参数，尤其是扇区 5。确认 APP 区没有共用的参数页。
2. 通过 Keil 打开 `MDK-ARM/F429_IC2000_Middle_Boot.uvprojx`，用 ARM Compiler 5 和对应的 STM32F4 设备包 Rebuild。检查 map 中 LR_IROM1 起始 0x08000000、上限 0x20000。下载时选 Erase Sectors，避免全片擦除。不要将 Boot 的 HEX 或 BIN 当作业务 APP 发送。
3. 将 PC 网卡设置为 192.168.110.80 和掩码 255.255.255.0，直连中位机或接同一交换机。让网线先接好再复位，PA8 每 100 ms 翻转一次。等待 LAN8742 初始化。PG12 作为低有效 PHY 复位引脚。单 Bank 擦写时 LED 可能短暂停顿。
4. 先运行 [TCP 联调工具说明](tests/tcp/README.md) 中的 self-test，再运行 probe。无记录且 APP 分区全空时预期 APP_STATUS 为 20。识别和预检均不擦写。读取 UID 后，按说明运行 check 和 write。裸 BIN 无法证明板型、启动地址或版本，请选用本中位机的业务固件。
5. 写入完成后检查回读 CRC32 和版本记录。关闭连接约 10 秒后应进入 APP，也可在有效窗口内执行 run。请通过业务功能或 APP 心跳确认已运行。普通复位后应先出现 Boot 窗口，再自动进入有效 APP。若实板已装有未通过本协议提交的 APP，第一次需要用正确的 APP BIN 重新写入。

## 固件布局

分区依据 [ST RM0090 单 Bank 表](https://www.st.com/resource/en/reference_manual/dm00031020-stm32f407-417-427-437-4x9-4a9-4x7-advanced-arm-based-mcus-stmicroelectronics.pdf#page=78)。

| 区域 | 扇区 | 起始地址 | 长度 |
| --- | --- | --- | --- |
| Boot | 0–4 | 0x08000000 | 0x20000，128 KiB |
| 升级记录 | 5 | 0x08020000 | 0x20000，128 KiB |
| APP | 6–11 | 0x08040000 | 0xC0000，768 KiB |

- Boot 使用独立 scatter 文件 bootloader_flash.sct。普通 SRAM 最后 8 字节自 0x2002FFF8 起，专供 Boot 的一次性启动标志。软件复位后在 HAL 初始化前读取并清除，复核记录、向量及 CRC32，再设置 VTOR、MSP 和入口。APP 可以使用全部普通 SRAM。
- APP 链接 IROM1 起点 0x08040000，大小最多 0xC0000。初始 MSP 位于普通 SRAM，要求 8 字节对齐，允许栈顶 0x20030000，不接受 CCM 栈。APP 应在开中断前保证 SCB->VTOR 为 0x08040000，检查 SystemInit 是否重设了 VTOR。以 FLASH_BASE 为基址时偏移为 0x40000。
- BEGIN 校验身份、容量、向量和链接地址，再使旧记录失效并按镜像长度擦除整扇区。END 回读整镜像 CRC32，擦写扇区 5，最后写提交标记。扇区 5 前 28 字节之外存在非空数据时会拒绝写入。该保护无法识别仅占用头 28 字节的旧参数，不能代替备份。
- 单镜像更新无回滚副本。BEGIN 后断电且尚未提交时，Boot 不会启动未完成的 APP。恢复连接后重新完整写入。若未走 END 而通过调试器单独写入 APP，Boot 不会为其补建记录。

## TCP 和协议

板端监听 192.168.110.200 的 TCP 5000 端口，默认只处理来自 192.168.110.80 的连接。地址和掩码沿用 CubeMX 的 LWIP/App/lwip.c，端口、源 IP、节点和窗口在 Core/Inc/boot_target.h。沿用 CubeMX 配置的网关 192.168.110.80，同网段直连不依赖路由。建议在隔离维护网段测试，源 IP 和 UID 匹配不提供固件来源认证。

- 复用相邻 common 目录的 boot_info.c 与 boot_upgrade.c。每个 TCP 字节都交给 v1 帧解析器，支持拆包、粘包。直接传二进制帧，无额外长度前缀。识别用 0x03，状态查询 0x19，预检、开始、数据、结束、取消、启动依次为 0x10–0x15。DATA 最多 512 字节有效固件，按应答的下一偏移继续。
- 单连接串行处理。没有有效命令的连接约 3 秒释放，握手后约 30 秒无有效命令释放。空连、无效帧和单独 APP_STATUS 不锁定 Boot。识别后在同一连接内执行升级。断开连接会丢弃 RAM 会话，已成功提交的记录保留。RUN_APP 在排空 TCP 应答后请求软件复位。ACK 超时不会立即发起复位，释放后恢复常规自动启动判断。
- 网络初始化完成后普通启动窗口为 10 秒。无有效 APP 则持续等待。若 PHY 初始化失败，合法 APP 仍可按窗口启动，修复 PHY 后复位重试。物理拔线前后应测试重新识别。收到 0x03 请求时可在 BootInfo_ReceiveByte 或 serve_client 处断点，网络无应答时先看 HAL_ETH_Init、LAN8742_Init、ethernet_link_thread、ETH_IRQHandler 和 gnetif。

## 重新生成和回归

保持项目与相邻 common 目录的相对位置。CubeMX 重新生成后核对这些改动，尤其是用户区之外的网络驱动和链接选项。

- Keil Application/Boot 组应有 8 个源文件，头文件搜索路径包含 ../../common 和 ../../../common，LAN8742 驱动仅加入一次。使用指定 scatter 文件，保留普通 SRAM 的 8 字节标志区。
- FreeRTOS 默认任务 1536 words，堆 40960 字节。StartDefaultTask 初始化 LwIP 后进入 BootTcp_Run，另有独立 LED 任务。HAL 使用 TIM14 时基。TIM6 供 ISO-TP 帧间隔使用，CAN1 TX 中断先调用 BootCan_TxIRQHandler。
- lwipopts.h 保留 netconn、收发超时、linger、核心锁和缓冲区配置。lwip.c 和 ethernetif.c 保留 PHY 复位、链路重连时的 HAL_ETH_Start_IT、协商状态处理、收发任务栈和有限发送等待。
- tests/network 的 run_tests.ps1 用模拟 netconn 回放拆包、粘包、连接超时、重复连接及启动应答。tests/flash 的 test_flash.c 模拟 F429 的 Flash 与提交记录。tests/tcp 是单文件 .NET 工具。测试文件不加入 Keil，模拟 HAL 的目录也不添加到固件头文件路径。
