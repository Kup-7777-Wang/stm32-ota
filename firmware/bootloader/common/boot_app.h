#ifndef BOOT_APP_H
#define BOOT_APP_H

#include <stdint.h>
#include "boot_record.h"

/* Failure codes are reported in the RUN_APP reply and continue the numbering
 * of the transfer statuses (0..13) in boot_upgrade.h. */
typedef enum {
    BOOT_APP_OK = 0,
    BOOT_APP_NO_RECORD = 14,
    BOOT_APP_RECORD_CORRUPT = 15,
    BOOT_APP_BAD_RANGE = 16,
    BOOT_APP_BAD_CRC = 17,
    BOOT_APP_BAD_VECTORS = 18,
    BOOT_APP_FLASH_ERROR = 19,
    BOOT_APP_EMPTY = 20 /* APP_STATUS only: no record and entire APP partition erased. */
} BootAppStatus;

/* Validates the committed record, the image range, the vector table and the
 * full-image CRC32. info receives the record values when the record itself is
 * valid; otherwise it is cleared. */
BootAppStatus BootApp_Validate(BootRecordInfo *info);

/* Read-only. Never changes the boot request, upgrade session or Flash. */
BootAppStatus BootApp_Query(BootRecordInfo *info);

/* One-shot boot request. The request lives in an RTC backup register, so it
 * survives exactly one software reset and is cleared as soon as it is read. */
void BootJump_Request(void);
uint8_t BootJump_ConsumeRequest(void);

#ifdef BOOT_HOST_TEST
/* Host-test hooks emulating the 16-bit BKP data register. */
void BootJump_TestWriteBackup(uint32_t value);
uint16_t BootJump_TestReadBackup(void);
#endif

/* Re-validates the image, then sets VTOR, MSP and the reset vector and leaves
 * the Bootloader. Returns without jumping when validation fails. */
void BootJump_ToApp(void);

#endif
