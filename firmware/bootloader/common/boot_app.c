#include "boot_app.h"
#include "boot_flash.h"
#include "stm32f1xx_hal.h"

#define BOOT_APP_SRAM_START   0x20000000U
#define BOOT_APP_VECTOR_BYTES 8U

static uint32_t load_le32(const uint8_t *data)
{
    return (uint32_t)data[0] | ((uint32_t)data[1] << 8) |
           ((uint32_t)data[2] << 16) | ((uint32_t)data[3] << 24);
}

static uint8_t valid_vectors(uint32_t initial_sp, uint32_t reset_vector, uint32_t image_size)
{
    uint32_t entry = reset_vector & ~1U;

    return initial_sp > BOOT_APP_SRAM_START && initial_sp <= BOOT_TARGET_SRAM_END &&
           (initial_sp & 7U) == 0U && (reset_vector & 1U) != 0U &&
           entry >= BOOT_FLASH_IMAGE_START + BOOT_APP_VECTOR_BYTES &&
           entry <= BOOT_FLASH_IMAGE_START + image_size - 2U;
}

BootAppStatus BootApp_Validate(BootRecordInfo *info)
{
    BootRecordInfo record;
    uint8_t header[BOOT_APP_VECTOR_BYTES];
    uint8_t chunk[64];
    uint32_t offset = 0U;
    uint32_t count;
    uint32_t index;
    uint32_t crc = 0xFFFFFFFFU;
    unsigned bit;

    switch (BootRecord_Read(&record)) {
    case BOOT_RECORD_OK:
        break;
    case BOOT_RECORD_NONE:
        if (info != 0) {
            *info = record;
        }
        return BOOT_APP_NO_RECORD;
    case BOOT_RECORD_CORRUPT:
        if (info != 0) {
            *info = record;
        }
        return BOOT_APP_RECORD_CORRUPT;
    default:
        if (info != 0) {
            info->image_size = 0U;
            info->image_crc32 = 0U;
            info->app_version = 0U;
        }
        return BOOT_APP_FLASH_ERROR;
    }
    if (info != 0) {
        *info = record;
    }

    if (record.image_size < BOOT_APP_VECTOR_BYTES || record.image_size > BOOT_FLASH_IMAGE_SIZE) {
        return BOOT_APP_BAD_RANGE;
    }
    if (BootFlash_Read(0U, header, sizeof(header)) != BOOT_FLASH_OK) {
        return BOOT_APP_FLASH_ERROR;
    }
    if (!valid_vectors(load_le32(header), load_le32(header + 4U), record.image_size)) {
        return BOOT_APP_BAD_VECTORS;
    }

    while (offset < record.image_size) {
        count = record.image_size - offset;
        if (count > sizeof(chunk)) {
            count = sizeof(chunk);
        }
        if (BootFlash_Read(offset, chunk, count) != BOOT_FLASH_OK) {
            return BOOT_APP_FLASH_ERROR;
        }
        for (index = 0U; index < count; ++index) {
            crc ^= chunk[index];
            for (bit = 0U; bit < 8U; ++bit) {
                crc = (crc >> 1) ^ ((crc & 1U) == 0U ? 0U : 0xEDB88320U);
            }
        }
        offset += count;
    }
    if ((crc ^ 0xFFFFFFFFU) != record.image_crc32) {
        return BOOT_APP_BAD_CRC;
    }
    return BOOT_APP_OK;
}

static BootAppStatus classify_uncommitted_image(void)
{
    uint8_t chunk[64];
    uint32_t offset = 0U;

    /* An interrupted transfer or an externally flashed APP may have no
     * committed record. Even a blank vector table is not proof of an empty board. */
    while (offset < BOOT_FLASH_IMAGE_SIZE) {
        uint32_t index;
        uint32_t count = BOOT_FLASH_IMAGE_SIZE - offset;
        if (count > sizeof(chunk)) {
            count = sizeof(chunk);
        }
        if (BootFlash_Read(offset, chunk, count) != BOOT_FLASH_OK) {
            return BOOT_APP_FLASH_ERROR;
        }
        for (index = 0U; index < count; ++index) {
            if (chunk[index] != 0xFFU) {
                return BOOT_APP_NO_RECORD;
            }
        }
        offset += count;
    }
    return BOOT_APP_EMPTY;
}

BootAppStatus BootApp_Query(BootRecordInfo *info)
{
    BootAppStatus status;

    if (BootFlash_DeviceSizeKiB() != BOOT_FLASH_DEVICE_KIB) {
        if (info != 0) {
            info->image_size = 0U;
            info->image_crc32 = 0U;
            info->app_version = 0U;
        }
        return BOOT_APP_FLASH_ERROR;
    }
    status = BootApp_Validate(info);
    return status == BOOT_APP_NO_RECORD ? classify_uncommitted_image() : status;
}

#ifndef BOOT_HOST_TEST

/* BKP->DRx is a 16-bit register on STM32F1; keep the one-shot magic 16 bits
 * wide so a 32-bit write/read cannot lose the upper half silently. */
#define BOOT_JUMP_MAGIC 0x5552U /* lower 16 bits of "RUNB" */

static void backup_access_enable(void)
{
    __HAL_RCC_PWR_CLK_ENABLE();
    __HAL_RCC_BKP_CLK_ENABLE();
    HAL_PWR_EnableBkUpAccess();
}

void BootJump_Request(void)
{
    backup_access_enable();
    BKP->DR1 = (uint16_t)BOOT_JUMP_MAGIC;
}

uint8_t BootJump_ConsumeRequest(void)
{
    uint16_t value;

    backup_access_enable();
    value = (uint16_t)BKP->DR1;
    BKP->DR1 = 0U; /* One-shot: clear before validating or jumping. */
    (void)BKP->DR1;
    HAL_PWR_DisableBkUpAccess();
    __HAL_RCC_BKP_CLK_DISABLE();
    __HAL_RCC_PWR_CLK_DISABLE();
    return (uint8_t)(value == BOOT_JUMP_MAGIC ? 1U : 0U);
}

#if defined(__CC_ARM)
/* Embedded assembler entry: after the MSP write there is no stack access at
 * all, and CPSIE i restores PRIMASK to 0 before branching to the APP. */
static __asm void boot_enter_application(uint32_t stack_top, uint32_t entry)
{
    MSR     MSP, r0
    CPSIE   i
    BX      r1
}
#elif defined(__GNUC__) || defined(__clang__)
__attribute__((naked, noreturn))
static void boot_enter_application(uint32_t stack_top __attribute__((unused)),
                                   uint32_t entry __attribute__((unused)))
{
    __asm volatile ("msr msp, r0\n"
                    "cpsie i\n"
                    "bx r1\n");
}
#else
#error "Boot APP handoff needs an assembler implementation for this compiler."
#endif

void BootJump_ToApp(void)
{
    uint32_t initial_sp;
    uint32_t entry;
    uint32_t index;

    if (BootApp_Validate(0) != BOOT_APP_OK) {
        return;
    }

    initial_sp = *(const volatile uint32_t *)(uintptr_t)BOOT_FLASH_IMAGE_START;
    entry = *(const volatile uint32_t *)(uintptr_t)(BOOT_FLASH_IMAGE_START + 4U);

    __disable_irq();
    for (index = 0U; index < 8U; ++index) {
        NVIC->ICER[index] = 0xFFFFFFFFU;
        NVIC->ICPR[index] = 0xFFFFFFFFU;
    }
    SysTick->CTRL = 0U;
    SysTick->LOAD = 0U;
    SysTick->VAL = 0U;
    SCB->ICSR = SCB_ICSR_PENDSTCLR_Msk | SCB_ICSR_PENDSVCLR_Msk;
    SCB->VTOR = BOOT_FLASH_IMAGE_START;
    __DSB();
    __ISB();
    boot_enter_application(initial_sp, entry);
    for (;;) {
    }
}

#else /* BOOT_HOST_TEST: emulate the 16-bit backup register. */

#define BOOT_JUMP_MAGIC 0x5552U

static uint16_t host_backup_dr1 = 0U;

void BootJump_TestWriteBackup(uint32_t value)
{
    host_backup_dr1 = (uint16_t)value; /* A 32-bit write keeps the low 16 bits. */
}

uint16_t BootJump_TestReadBackup(void)
{
    return host_backup_dr1;
}

void BootJump_Request(void)
{
    host_backup_dr1 = (uint16_t)BOOT_JUMP_MAGIC;
}

uint8_t BootJump_ConsumeRequest(void)
{
    uint16_t value = host_backup_dr1;

    host_backup_dr1 = 0U;
    return (uint8_t)(value == BOOT_JUMP_MAGIC ? 1U : 0U);
}

void BootJump_ToApp(void)
{
}

#endif
