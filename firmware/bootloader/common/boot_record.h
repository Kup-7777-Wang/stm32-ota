#ifndef BOOT_RECORD_H
#define BOOT_RECORD_H

#include <stdint.h>

/*
 * Persistent image record, stored at the start of the reserved state page
 * (BOOT_FLASH_STATE_START, 0x08010000). Layout, little endian:
 *
 *   offset 0   u32 magic      0x544F4F42 ("BOOT")
 *   offset 4   u16 format     1 (legacy) or 2 (versioned)
 *   offset 6   u16 reserved   0xFFFF
 *   offset 8   u32 image size, bytes
 *   offset 12  u32 image CRC-32/ISO-HDLC
 *   v1: offset 16 u32 CRC-32 over bytes 0..15, offset 20 u32 "CMIT"
 *   v2: offset 16 u8 major, minor, patch, reserved (0xFF)
 *       offset 20 u32 CRC-32 over bytes 0..19, offset 24 u32 "CMIT"
 *
 * The commit marker is programmed last, so an interrupted commit leaves the
 * record invalid instead of reporting a half-written image as usable.
 * A blank record, a record invalidated by a new BEGIN and a record whose
 * commit marker was never written all read back as BOOT_RECORD_NONE.
 */

#define BOOT_RECORD_FORMAT 1U
#define BOOT_RECORD_FORMAT_VERSIONED 2U

/* RAM only: zero means unknown. Low bytes are major, minor, patch in
 * wire order, with a separate flag so that even 0.0.0 is representable. */
#define BOOT_APP_VERSION_KNOWN 0x01000000U
#define BOOT_APP_VERSION_MASK  0x00FFFFFFU

typedef enum {
    BOOT_RECORD_OK = 0,
    BOOT_RECORD_NONE,
    BOOT_RECORD_CORRUPT,
    BOOT_RECORD_FLASH_ERROR,
    BOOT_RECORD_BAD_ARGUMENT
} BootRecordStatus;

typedef struct {
    uint32_t image_size;
    uint32_t image_crc32;
    uint32_t app_version;
} BootRecordInfo;

/* Reads and classifies the record. info is cleared and only filled for BOOT_RECORD_OK. */
BootRecordStatus BootRecord_Read(BootRecordInfo *info);

/* Invalidates any existing record, verifies the invalidation by readback and
 * returns BOOT_RECORD_OK when the state page no longer holds a committed
 * record. A blank page needs no programming. */
BootRecordStatus BootRecord_Invalidate(void);

/* Erases the state page, writes and verifies the record body, then programs
 * the commit marker as the last step. */
BootRecordStatus BootRecord_Commit(const BootRecordInfo *info);

#endif
