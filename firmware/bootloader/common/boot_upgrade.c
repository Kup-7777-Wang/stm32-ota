#include "boot_upgrade.h"
#include "boot_flash.h"
#include "boot_record.h"

#define SRAM_START 0x20000000U
#define VECTOR_BYTES 8U

static uint32_t load_le32(const uint8_t *data)
{
    return (uint32_t)data[0] | ((uint32_t)data[1] << 8) |
           ((uint32_t)data[2] << 16) | ((uint32_t)data[3] << 24);
}

static uint8_t valid_vectors(const BootUpgradeImage *image)
{
    uint32_t entry = image->reset_vector & ~1U;
    return image->initial_sp > SRAM_START && image->initial_sp <= BOOT_TARGET_SRAM_END &&
           (image->initial_sp & 7U) == 0U && (image->reset_vector & 1U) != 0U &&
           entry >= BOOT_FLASH_IMAGE_START + VECTOR_BYTES &&
           entry <= BOOT_FLASH_IMAGE_START + image->size - 2U;
}

static uint8_t same_image(const BootUpgradeImage *first, const BootUpgradeImage *second)
{
    return first->size == second->size && first->crc32 == second->crc32 &&
           first->initial_sp == second->initial_sp && first->reset_vector == second->reset_vector &&
           first->app_version == second->app_version;
}

BootUpgradeStatus BootUpgrade_Begin(BootUpgradeSession *session, const BootUpgradeImage *image)
{
    uint32_t erase_size;

    if (image->token == 0U || image->size < VECTOR_BYTES || image->size > BOOT_FLASH_IMAGE_SIZE) {
        return BOOT_UPGRADE_BAD_BLOCK;
    }
    if (!valid_vectors(image)) {
        return BOOT_UPGRADE_BAD_VECTORS;
    }
    if (session->state != BOOT_UPGRADE_IDLE && session->image.token == image->token) {
        return same_image(&session->image, image) ? BOOT_UPGRADE_OK : BOOT_UPGRADE_BUSY;
    }
    if (session->state == BOOT_UPGRADE_RECEIVING) {
        return BOOT_UPGRADE_BUSY;
    }

    /* A new session retires the persisted record before the image area is
     * erased, so an interrupted upgrade can never be reported as valid. */
    if (BootRecord_Invalidate() != BOOT_RECORD_OK) {
        return BOOT_UPGRADE_FLASH_ERROR;
    }

    erase_size = (image->size + BOOT_FLASH_PAGE_SIZE - 1U) & ~(BOOT_FLASH_PAGE_SIZE - 1U);
    session->state = BOOT_UPGRADE_IDLE;
    session->offset = 0U;
    if (BootFlash_Erase(0U, erase_size) != BOOT_FLASH_OK) {
        return BOOT_UPGRADE_FLASH_ERROR;
    }
    session->image = *image;
    session->state = BOOT_UPGRADE_RECEIVING;
    return BOOT_UPGRADE_OK;
}

static BootUpgradeStatus check_duplicate(uint32_t offset, const uint8_t *data, uint32_t length)
{
    uint8_t readback[32];
    uint32_t checked = 0U;
    uint32_t count;
    uint32_t index;

    while (checked < length) {
        count = length - checked;
        if (count > sizeof(readback)) {
            count = sizeof(readback);
        }
        if (BootFlash_Read(offset + checked, readback, count) != BOOT_FLASH_OK) {
            return BOOT_UPGRADE_FLASH_ERROR;
        }
        for (index = 0U; index < count; ++index) {
            if (readback[index] != data[checked + index]) {
                return BOOT_UPGRADE_BAD_BLOCK;
            }
        }
        checked += count;
    }
    return BOOT_UPGRADE_OK;
}

BootUpgradeStatus BootUpgrade_Data(BootUpgradeSession *session, uint32_t token, uint32_t offset,
                                    const uint8_t *data, uint32_t length)
{
    uint32_t image_size = session->image.size;
    uint32_t even_length;
    uint8_t last_word[2];

    if (session->state == BOOT_UPGRADE_IDLE || session->image.token != token) {
        return BOOT_UPGRADE_WRONG_SESSION;
    }
    if (offset > session->offset || (offset & 1U) != 0U || length == 0U ||
        length > BOOT_UPGRADE_BLOCK_SIZE || offset >= image_size || length > image_size - offset ||
        ((length & 1U) != 0U && length != image_size - offset)) {
        return BOOT_UPGRADE_BAD_BLOCK;
    }
    if (offset < session->offset) {
        if (length > session->offset - offset) {
            return BOOT_UPGRADE_BAD_BLOCK;
        }
        return check_duplicate(offset, data, length);
    }
    if (offset == 0U && (length < VECTOR_BYTES || load_le32(data) != session->image.initial_sp ||
                         load_le32(data + 4U) != session->image.reset_vector)) {
        return BOOT_UPGRADE_BAD_VECTORS;
    }

    even_length = length & ~1U;
    if (even_length > 0U && BootFlash_Write(offset, data, even_length) != BOOT_FLASH_OK) {
        return BOOT_UPGRADE_FLASH_ERROR;
    }
    if (even_length < length) {
        last_word[0] = data[even_length];
        last_word[1] = 0xFFU;
        if (BootFlash_Write(offset + even_length, last_word, sizeof(last_word)) != BOOT_FLASH_OK) {
            return BOOT_UPGRADE_FLASH_ERROR;
        }
    }

    session->offset += length;
    return BOOT_UPGRADE_OK;
}

BootUpgradeStatus BootUpgrade_End(BootUpgradeSession *session, uint32_t token)
{
    uint8_t readback[32];
    BootRecordInfo record;
    uint32_t offset = 0U;
    uint32_t count;
    uint32_t index;
    uint32_t crc = 0xFFFFFFFFU;
    unsigned bit;

    if (session->state == BOOT_UPGRADE_IDLE || session->image.token != token) {
        return BOOT_UPGRADE_WRONG_SESSION;
    }
    if (session->state == BOOT_UPGRADE_VERIFIED) {
        /* Repeated END confirms the persisted result instead of trusting RAM. */
        return (BootRecord_Read(&record) == BOOT_RECORD_OK &&
                record.image_size == session->image.size &&
                record.image_crc32 == session->image.crc32 &&
                record.app_version == session->image.app_version) ? BOOT_UPGRADE_OK : BOOT_UPGRADE_FLASH_ERROR;
    }
    if (session->offset != session->image.size) {
        return BOOT_UPGRADE_INCOMPLETE;
    }

    while (offset < session->image.size) {
        count = session->image.size - offset;
        if (count > sizeof(readback)) {
            count = sizeof(readback);
        }
        if (BootFlash_Read(offset, readback, count) != BOOT_FLASH_OK) {
            return BOOT_UPGRADE_FLASH_ERROR;
        }
        for (index = 0U; index < count; ++index) {
            crc ^= readback[index];
            for (bit = 0U; bit < 8U; ++bit) {
                crc = (crc >> 1) ^ ((crc & 1U) == 0U ? 0U : 0xEDB88320U);
            }
        }
        offset += count;
    }
    if ((crc ^ 0xFFFFFFFFU) != session->image.crc32) {
        return BOOT_UPGRADE_BAD_CRC;
    }

    /* Only a verified image is committed, and the commit marker is written last. */
    record.image_size = session->image.size;
    record.image_crc32 = session->image.crc32;
    record.app_version = session->image.app_version;
    if (BootRecord_Commit(&record) != BOOT_RECORD_OK) {
        return BOOT_UPGRADE_FLASH_ERROR;
    }
    session->state = BOOT_UPGRADE_VERIFIED;
    return BOOT_UPGRADE_OK;
}

BootUpgradeStatus BootUpgrade_Abort(BootUpgradeSession *session, uint32_t token)
{
    if (session->state != BOOT_UPGRADE_RECEIVING || session->image.token != token) {
        return BOOT_UPGRADE_WRONG_SESSION;
    }
    session->state = BOOT_UPGRADE_IDLE;
    session->offset = 0U;
    return BOOT_UPGRADE_OK;
}
