#ifndef BOOT_TARGET_H
#define BOOT_TARGET_H

#include "boot_can_port.h"
#include "ic2000_pillar_can.h"

/* IC2000 column oven, STM32F407ZGT6. The last two SRAM words belong to
 * the one-shot APP launch request until the Boot has consumed it. */
#define BOOT_TARGET_CHIP           0x0407U
#define BOOT_TARGET_VERSION_PATCH  6U
#define BOOT_TARGET_SRAM_END       0x20020000U
#define BOOT_UPGRADE_BLOCK_SIZE    512U

#define BOOT_FLASH_DEVICE_KIB      1024U
#define BOOT_FLASH_START           0x08000000U
#define BOOT_FLASH_STATE_START     0x08020000U
#define BOOT_FLASH_IMAGE_START     0x08040000U
#define BOOT_FLASH_END             0x08100000U
/* Sectors 5..11 only. Sectors 0..4 have different erase sizes. */
#define BOOT_FLASH_PAGE_SIZE       0x00020000U

/* Change IC2000_PILLAR_NODE_ID in firmware/common/ic2000_pillar_can.h. */
#define BOOT_NODE_ID               IC2000_PILLAR_NODE_ID
#define BOOT_CAN_REQUEST_ID        IC2000_PILLAR_REQUEST_ID
#define BOOT_CAN_REPLY_ID          IC2000_PILLAR_REPLY_ID

#endif
