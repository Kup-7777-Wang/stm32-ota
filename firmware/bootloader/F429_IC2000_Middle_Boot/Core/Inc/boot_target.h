#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#include "boot_can_port.h"
#define BOOT_CAN_REQUESTER         1

/* IC2000 middle controller, STM32F429ZGT6, 1 MiB single-bank layout. */
#define BOOT_TARGET_CHIP           0x0429U
#define BOOT_TARGET_VERSION_PATCH  7U
#define BOOT_TARGET_SRAM_END       0x20030000U
#define BOOT_UPGRADE_BLOCK_SIZE    512U
#define BOOT_NODE_ID               429U

#define BOOT_FLASH_DEVICE_KIB      1024U
#define BOOT_FLASH_START           0x08000000U
#define BOOT_FLASH_STATE_START     0x08020000U
#define BOOT_FLASH_IMAGE_START     0x08040000U
#define BOOT_FLASH_END             0x08100000U
/* Only sectors 5..11 are erased by OTA. All of them are 128 KiB. */
#define BOOT_FLASH_PAGE_SIZE       0x00020000U

#define BOOT_TCP_PORT              5000U
#define BOOT_TCP_ALLOWED_HOST      192,168,110,80
#define BOOT_AUTO_RUN_DELAY_MS     10000U

#endif
