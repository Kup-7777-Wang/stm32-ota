# stm32-ota

STM32 在线升级（IAP + OTA）方案：下位机固件 + 上位机烧录工具，同仓库维护。

## 下载 Windows 上位机

[STM32-OTA-Setup.exe（Windows x64）](host/download/STM32-OTA-Setup.exe)

在文件页面点击下载即可获取安装包。

## 目录结构

```
.
├─ firmware/
│  ├─ bootloader/    下位机引导：上电检测升级标志、收包、写 Flash、校验、跳转
│  └─ app/           业务固件（Keil 工程），提供升级请求入口
├─ host/
│  ├─ cli/           命令行烧录工具，可脚本化，便于批量升级
│  └─ gui/           图形上位机
├─ protocol/         升级协议：帧格式、状态机、应答码
├─ docs/             Flash 分区表、升级流程、踩坑记录
└─ bsp-common/       板级驱动公共库
```

## 职责划分

| 模块 | 职责 |
|---|---|
| bootloader | 常驻不改；判断升级请求、接收并校验固件、写入 App 分区、跳转 |
| app | 业务逻辑；收到升级命令后写标志位并复位，交给 bootloader 处理 |
| host/cli | 读 `.bin`、分包、按协议收发、校验、失败重试 |
| host/gui | 在 cli 之上包一层界面：串口选择、进度、日志 |

## 进度

- [ ] 协议 v1 定义（`protocol/v1.md`）
- [ ] Flash 分区确定（`docs/flash-layout.md`）
- [ ] bootloader 实现
- [ ] app 侧升级入口
- [ ] 上位机 CLI
- [ ] 上位机 GUI

## 约定

- 固件版本用 tag 标记：`boot-v1.0.0`、`app-v1.2.0`
- 协议变更时新增 `protocol/vN.md`，不直接改已发布版本
- 编译产物（`.hex/.bin/.axf/Objects/Listings`）不入库，发布走 Releases
