# IC2000 柱箱 F407 APP 1.0.0

本工程用于联调柱箱 OTA、版本回读和心跳灯。当前 CubeMX 骨架没有控温、加热保护或业务任务。连接实际加热负载前请先完成相应的保护逻辑，并让 can_enter_bootloader() 只在业务空闲且输出安全时允许复位。

## 编译与首次写入

1. 保持 firmware 内的目录关系。用 Keil 5 打开 [工程](MDK-ARM/F407_IC2000_PillarBox_App.uvprojx)，选 ARM Compiler 5 并 Rebuild。不要把 tests 加入 Keil。若芯片已有其他程序或参数，先确认分区并保留备份。
2. 在 map 中核对 LR_APP 起点 0x08040000、长度上限 0xC0000，RAM 为 0x20000000–0x2001FFFF。启动代码在 HAL 初始化之前把 VTOR 指向链接后的 __Vectors。工程自动调用 fromelf 导出 MDK-ARM\F407_IC2000_PillarBox_App\IC2000-PILLARBOX.bin，使用前核对修改时间。
3. 可使用已经通过探测的 F429 中位机 Boot 0.9.7 和 F407 柱箱 Boot 0.9.6。PC 用 192.168.110.80/24，TCP 连接 192.168.110.200:5000，中位机通过 CAN1 转发。中位机需进入支持透传的 Boot。若中位机本身已有 APP，可使用原有中位机 APP 的 f429_app.cs enter-boot 命令，或复位中位机。断开 TCP 约 10 秒后中位机可能自动进入 APP，下一次操作前确认它处于 Boot。
4. 按 [联调流程](tests/tcp/README.md) 先做离线自检，再 probe。柱箱空板应返回底板 5、节点 205、APP_STATUS 20。执行下列命令时使用柱箱行的 UID。首次通过升级流程写入，以便 Boot 在状态扇区提交有效记录。仅通过 Keil 写 APP 无法创建这条记录。

在本工程目录执行以下命令，先做离线自检，然后准备好中位机 Boot 再探测。

~~~powershell
$bin = (Resolve-Path '.\MDK-ARM\F407_IC2000_PillarBox_App\IC2000-PILLARBOX.bin').Path
dotnet run --file .\tests\tcp\f407_app.cs -- self-test
dotnet run --no-build --file .\tests\tcp\f407_app.cs -- probe
~~~

核对 UID 并再次确认中位机当前处于 Boot。以下命令将改写柱箱 APP。

~~~powershell
$uid = Read-Host '请输入柱箱的 24 位 UID'
dotnet run --no-build --file .\tests\tcp\f407_app.cs -- upgrade $bin --uid $uid --version 1.0.0
~~~

5. 成功后应显示同一个柱箱 UID 和 APP 1.0.0，PE4 由 Boot 每 100 ms 翻转变为 APP 每 500 ms 翻转。再执行一次 upgrade 可验证 APP 主动切回 Boot、升级后重新启动和回读，无需复位柱箱。不应将中位机的 BIN 送入柱箱，两者 APP 同起点，裸 BIN 的向量无法保证型号正确。

## 代码位置

| 文件 | 用途 |
| --- | --- |
| [ic2000_pillar_can.h](../../common/ic2000_pillar_can.h) | 中位机 Boot、柱箱 Boot 和本 APP 共用的节点 ID 与 CAN 扩展 ID |
| [pillar_ota.h](Core/Inc/pillar_ota.h) | APP 版本宏和底板类型 5 |
| [pillar_ota.c](Core/Src/pillar_ota.c) | 硬件 UID、容量、允许进入 Boot 的条件和应答后复位 |
| [pillar_can.c](Core/Src/pillar_can.c) | CAN1 接收过滤、ISO-TP 分帧、发送中断与 TIM6 帧间隔 |
| [ota_app_poll.c](../common/ota_app_poll.c)、[ota_app.c](../common/ota_app.c)、[ota_route.c](../../common/ota_route.c) | 校验寻址、序号及两层 CRC，解析 APP 版本查询和切换命令 |
| [ic2000_pillarbox_app.sct](MDK-ARM/ic2000_pillarbox_app.sct) | APP 链接布局 |

更改节点时只改 IC2000_PILLAR_NODE_ID（默认 205）。确保两块 Boot 和柱箱 APP 使用同一份配置，三者重新编译。测试命令加 --node 新编号。版本变化时同步调整 pillar_ota.h 里的三段版本号和命令的 --version。

## 通信和移植

- 保留 CubeMX 的 CAN1 PA11/PA12，APB1 42 MHz，分频 4，BS1 15，BS2 5，500 kbit/s。默认 29 位请求 ID 0x18DACDF1，应答 ID 0x18DAF1CD。ISO-TP 流控 BS=0、STmin=2 ms。外层命令 0x18，回复 0x98，内层仅处理 0x16 和 0x17。
- APP 的 0x16 查询返回芯片、运行模式、版本、容量、仪器、角色、节点、UID 和底板。0x17 原样核对底板、节点和 12 字节 UID。身份不符或业务忙时拒绝复位。最后一帧发送成功后才执行普通软件复位，Boot 在约 5 秒内等待 0x03 握手。升级工具会主动识别并锁住同一个柱箱。512 字节 DATA 写入和最终校验由现有 Boot 完成。
- 当前 APP 独占 CAN1、滤波器 0、FIFO0、TIM6 和默认任务通知。TIM14 继续提供 HAL 时基。若移植到有业务 CAN 的 APP，需统一分配滤波器和收发队列，合并 IRQ，避免抢读消息。PillarOta_Init 与 PillarOta_Poll 由同一任务调用。接收周期 1 ms，发送应答会阻塞，业务实时任务请独立调度。
- 再次用 CubeMX 生成后，请复核 Keil 工程中的链接文件、公共源码分组、头文件路径、默认任务 512 words、CAN1_TX 用户区回调以及导出 BIN 的命令。

## 离线测试

在 tests/can 目录，可以使用带 C99 标准库的桌面 GCC 执行以下命令。测试使用模拟外设，不接触实板。测试替身仅用于此命令。

~~~sh
gcc -std=c99 -Istubs -I../../Core/Inc -I../../../common -I../../../../common test_app_can.c ../../Core/Src/pillar_ota.c ../../Core/Src/pillar_can.c ../../Core/Src/stm32f4xx_it.c ../../../common/ota_app.c ../../../common/ota_app_poll.c ../../../../common/ota_route.c -o test_app_can
~~~

运行生成的 test_app_can，首个失败行号为 0 表示通过。测试覆盖完整识别、UID 不匹配、CRC 错误、错误目标、流控、帧序号与超时、发送失败后保持 APP、重试后成功复位。
