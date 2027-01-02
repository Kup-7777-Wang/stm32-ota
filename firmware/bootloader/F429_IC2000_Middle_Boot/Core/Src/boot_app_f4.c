#include "boot_app.h"
#include "boot_flash.h"
#include "stm32f4xx_hal.h"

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

    if (record.image_size < (BOOT_APP_VECTOR_BYTES + 2U) || record.image_size > BOOT_FLASH_IMAGE_SIZE) {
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
/* bootloader_flash.sct keeps these two words outside the Boot RW/ZI region.
 * Use ordinary SRAM across a software reset, without touching the user's RTC.
 * Once the APP starts, it is free to use the entire SRAM region again. */
#define BOOT_JUMP_MAGIC 0x524E3432U
#define BOOT_MAILBOX ((volatile uint32_t *)(uintptr_t)(BOOT_TARGET_SRAM_END - 8U))

void BootJump_Request(void)
{
    BOOT_MAILBOX[1] = ~BOOT_JUMP_MAGIC;
    BOOT_MAILBOX[0] = BOOT_JUMP_MAGIC;
    __DSB();
}

uint8_t BootJump_ConsumeRequest(void)
{
    uint32_t reset = RCC->CSR;
    uint32_t magic = BOOT_MAILBOX[0];
    uint32_t complement = BOOT_MAILBOX[1];

    BOOT_MAILBOX[0] = 0U;
    BOOT_MAILBOX[1] = 0U;
    __HAL_RCC_CLEAR_RESET_FLAGS();
    __DSB();
    return (uint8_t)((reset & RCC_CSR_SFTRSTF) != 0U &&
                     magic == BOOT_JUMP_MAGIC && complement == ~BOOT_JUMP_MAGIC);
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
    for (index = 0U; index <= (SCnSCB->ICTR & 0xFU); ++index) {
        NVIC->ICER[index] = 0xFFFFFFFFU;
        NVIC->ICPR[index] = 0xFFFFFFFFU;
    }
    SysTick->CTRL = 0U;
    SysTick->LOAD = 0U;
    SysTick->VAL = 0U;
    SCB->ICSR = SCB_ICSR_PENDSTCLR_Msk | SCB_ICSR_PENDSVCLR_Msk;
    __set_BASEPRI(0U);
    __set_FAULTMASK(0U);
    __set_CONTROL(0U);
    SCB->VTOR = BOOT_FLASH_IMAGE_START;
    __DSB();
    __ISB();
    boot_enter_application(initial_sp, entry);
    for (;;) {
    }
}
#endif
