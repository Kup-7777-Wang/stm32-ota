# IC2000 柱箱 CAN Boot 0.9.6

PC 经 TCP 连接 IC2000 中位机，F429 经 CAN1 转发给 F407ZG 柱箱。柱箱只接收发给本机的寻址 OTA 包。当前只开通这一块下游板，未改业务 APP 和 WPF。没有有效 APP 的柱箱可先做握手和空板检测。

## 1. 设备和报文

| 项目 | 约定 |
| --- | --- |
| 柱箱 | STM32F407ZG，芯片码 0x0407，1 MiB，仪器 1，角色 2，底板 5 |
| 节点 | 205（0xCD），与柱箱 CAN 物理地址相同 |
| 网关 | F429 节点 429，CAN 源地址 0xF1 |
| 网关到柱箱 | 扩展数据帧 0x18DACDF1 |
| 柱箱到网关 | 扩展数据帧 0x18DAF1CD |
| CAN1 | 500 kbit/s，PA11 RX，PA12 TX，APB1 42 MHz，分频 4，BS1 15 TQ，BS2 5 TQ |
| 传输 | 经典 CAN，29 位物理寻址，ISO-TP，BS=0，STmin=2 ms |
| 应用层 | AS160 使用的 0x18 / 0x98 外层，保留内层完整 v1 帧的大写十六进制 ASCII、序号和双层 CRC16 |
| 分块 | 每块最多 512 字节固件，最大内帧 529 字节，最大路由包 1071 字节，首帧 1 帧及连续帧 153 帧 |
| 运行指示 | PE4 每 100 ms 翻转一次。擦除时闪烁可能短暂停顿 |

**更改节点** 在 [ic2000_pillar_can.h](../../common/ic2000_pillar_can.h) 修改 `IC2000_PILLAR_NODE_ID` 这一个宏。柱箱的 `BOOT_NODE_ID`、握手信息、网关校验和双方扩展 ID 都从此处取得。使用 1 至 254 之间的独立地址，避开网关地址 241 和其他设备。重新编译并烧录两端 Boot。测试命令加 `--node 新节点号`，底板类型 5 不变。

## 2. 编译和首次下载

1. 检查实板是 STM32F407ZG、8 MHz 外部晶振，板载 CAN 收发器已使能，电源适合现有 3.3 V Flash 配置。先核对旧固件、参数和校准数据分区。备份旧程序，避免全片擦除。
2. 用 Keil 打开 `MDK-ARM/F407_IC2000_PillarBox_Boot.uvprojx`，使用 ARM Compiler 5 和 STM32F4 设备包，执行 Rebuild。检查 `.map` 的 LR_IROM1 起点为 `0x08000000`，最大 `0x20000`。Boot 的 SRAM 范围是 `0x20000000` 起、长度 `0x1FFF8`。最末 8 字节保留给一次性启动标志。
3. 首次用调试器烧录 Boot，下载选 Erase Sectors。Boot 空板应持续快闪。升级命令只写 APP 分区。
4. 如果要通过 PC 网口试验，还需让网关运行支持此路由的 F429 Boot 0.9.7。原有 0.9.6 只能升级中位机自身。首次更新 F429 Boot 也要使用调试器并选 Erase Sectors，保留它的状态区和 APP。
5. 接好 CAN，复位中位机，待网口就绪；有已提交 APP 的柱箱在握手前再复位。电脑网卡用 `192.168.110.80/24`，目标为 `192.168.110.200:5000`。具体命令见 [柱箱联调说明](../F429_IC2000_Middle_Boot/tests/tcp/PILLAR.md)。请使用柱箱返回的 UID。

| 分区 | 扇区 | 起点 | 长度 |
| --- | --- | --- | --- |
| Boot | 0–4 | 0x08000000 | 128 KiB |
| 提交记录 | 5 | 0x08020000 | 128 KiB |
| 柱箱 APP | 6–11 | 0x08040000 | 768 KiB，0xC0000 |

分区参考 [ST RM0090](https://www.st.com/resource/en/reference_manual/dm00031020-stm32f407-417-427-437-4x9-4a9-4x7-advanced-arm-based-mcus-stmicroelectronics.pdf) 的 STM32F405/407 Flash 扇区表。APP 必须按此地址链接并正确设置 VTOR，MSP 8 字节对齐且在 0x20000000 以上、0x20020000 以内。状态区尾部存在旧数据时驱动会拒绝更新，先核对旧数据用途。不可用 F429 的 IC2000-MIDDLE.bin 代替柱箱固件，两者起点相同，单靠向量无法证明固件型号。

## 3. 调试参考

- 上电后约 5 秒，若有有效 APP 且未锁住 Boot，则校验后启动。仅 APP_STATUS（0x19）不锁定，正常握手锁定到 RUN_APP 或复位。无有效 APP 则继续等待。新板状态码 20，已提交且校验通过为 0。状态码 14 或 15 时先核实原有程序和记录。
- BEGIN 核对底板、节点、UID、芯片容量、起始地址和向量后才擦写。END 全长回读 CRC32，通过后写入提交标记。RUN_APP 复核有效镜像，完整 CAN 应答发送成功后才复位并跳转。APP 是否正常运行仍需业务心跳确认。中断后若设备报告会话忙，先确认上次写入已经停止，复位柱箱并重新探测再重传。
- 本次未做柱箱业务 APP 在线切换。已有 APP 的设备测试时须先让它回到 Boot。识别和预检不擦写。中位机断开 TCP 后约 10 秒自动启动其有效 APP。
- 观察一次 `probe --pillar`。客户端先读中位机身份，再用序号 02 发送以下柱箱识别帧。该内容是完整 ISO-TP 负载。

~~~text
A5 5A 01 18 02 16 00 05 00 CD 00 41 35 35 41 30 31 30 33 30 32 30 30 30 30 45 31 34 45 9B 19
~~~

总线上首帧应为 `18DACDF1  10 1F A5 5A 01 18 02 16`，流控应为 `18DAF1CD  30 00 02`。识别应答外层 0x98、路由状态 0、内层 0x83。柱箱按任务轮询 FIFO0，接收断点看 `BootCan_Read` 或 `handle_addressed_request`。TX 由 CAN1_TX_IRQHandler 通知，TIM6_DAC_IRQHandler 控制连续帧间隔，HAL tick 使用 TIM14。长时间停在单帧断点会造成 ISO-TP 超时。
- 重新生成 CubeMX 后检查默认任务栈 512 words、Boot/OTA 组的 8 个源文件、头文件路径 `../../common` 与 `../../../common` 以及 `bootloader_flash.sct`。不要把 tests 子目录加入 Keil。
- 主机测试在 `tests/can` 下运行。使用带标准 C 库的桌面 GCC，Windows 可用 MinGW x64。CAN 服务测试用模拟的 ISO-TP 负载与 Flash，不直接接触实板。

~~~sh
gcc -std=gnu99 -DBOOT_HOST_TEST -DTEST_CAN_SERVICE -I. -I../flash -I../../Core/Inc -I../../../common -I../../../../common test_service.c ../flash/test_flash.c ../../Core/Src/boot_flash_f4.c ../../Core/Src/boot_record_f4.c ../../Core/Src/boot_app_f4.c ../../../common/boot_info.c ../../../common/boot_upgrade.c ../../../common/boot_service.c ../../../../common/ota_route.c -o test_service
~~~
