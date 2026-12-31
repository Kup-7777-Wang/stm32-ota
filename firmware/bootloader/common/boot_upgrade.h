#ifndef BOOT_UPGRADE_H
#define BOOT_UPGRADE_H

#include <stdint.h>
#include "boot_target.h"

#ifndef BOOT_UPGRADE_BLOCK_SIZE
#define BOOT_UPGRADE_BLOCK_SIZE 128U
#endif

typedef enum {
    BOOT_UPGRADE_OK = 0,
    BOOT_UPGRADE_WRONG_SESSION = 6,
    BOOT_UPGRADE_BUSY = 7,
    BOOT_UPGRADE_BAD_BLOCK = 8,
    BOOT_UPGRADE_FLASH_ERROR = 9,
    BOOT_UPGRADE_BAD_CRC = 10,
    BOOT_UPGRADE_INCOMPLETE = 11,
    BOOT_UPGRADE_BAD_VECTORS = 12,
    BOOT_UPGRADE_WRONG_LAYOUT = 13
} BootUpgradeStatus;

typedef enum {
    BOOT_UPGRADE_IDLE = 0,
    BOOT_UPGRADE_RECEIVING,
    BOOT_UPGRADE_VERIFIED
} BootUpgradeState;

typedef struct {
    uint32_t token;
    uint32_t size;
    uint32_t crc32;
    uint32_t initial_sp;
    uint32_t reset_vector;
    uint32_t app_version; /* Zero for a legacy BEGIN, otherwise see boot_record.h. */
} BootUpgradeImage;

typedef struct {
    BootUpgradeImage image;
    uint32_t offset;
    BootUpgradeState state;
} BootUpgradeSession;

BootUpgradeStatus BootUpgrade_Begin(BootUpgradeSession *session, const BootUpgradeImage *image);
BootUpgradeStatus BootUpgrade_Data(BootUpgradeSession *session, uint32_t token, uint32_t offset,
                                    const uint8_t *data, uint32_t length);
BootUpgradeStatus BootUpgrade_End(BootUpgradeSession *session, uint32_t token);
BootUpgradeStatus BootUpgrade_Abort(BootUpgradeSession *session, uint32_t token);

#endif
