#include "stm32f1xx_hal.h"
#include "mock_hal.h"

#include <windows.h>
#include <string.h>

uint16_t g_mock_flash_size_kib = 256U;

static uint8_t *g_flash = 0;
static int g_program_budget = -1;
static int g_program_count = 0;
static int g_erase_failure = 0;

static uint8_t *flash_base(void)
{
    if (g_flash == 0) {
        g_flash = (uint8_t *)VirtualAlloc((void *)(uintptr_t)MOCK_FLASH_BASE, MOCK_FLASH_SIZE,
                                          MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    }
    return g_flash;
}

static int flash_range_ok(uint32_t address, uint32_t length)
{
    if (address < MOCK_FLASH_BASE || length > MOCK_FLASH_SIZE) {
        return 0;
    }
    return (address - MOCK_FLASH_BASE) <= MOCK_FLASH_SIZE - length;
}

int mock_flash_reset(void)
{
    if (flash_base() == 0) {
        return 0;
    }
    memset(g_flash, 0xFF, MOCK_FLASH_SIZE);
    g_mock_flash_size_kib = 256U;
    g_program_budget = -1;
    g_program_count = 0;
    g_erase_failure = 0;
    return 1;
}

void mock_flash_fail_program_after(int half_words)
{
    g_program_budget = half_words;
}

void mock_flash_fail_next_erase(void)
{
    g_erase_failure = 1;
}

int mock_flash_program_count(void)
{
    return g_program_count;
}

HAL_StatusTypeDef HAL_FLASH_Unlock(void)
{
    return HAL_OK;
}

HAL_StatusTypeDef HAL_FLASH_Lock(void)
{
    return HAL_OK;
}

HAL_StatusTypeDef HAL_FLASHEx_Erase(FLASH_EraseInitTypeDef *erase, uint32_t *page_error)
{
    uint32_t page;

    if (erase == 0 || flash_base() == 0) {
        return HAL_ERROR;
    }
    if (g_erase_failure != 0) {
        g_erase_failure = 0;
        if (page_error != 0) {
            *page_error = erase->PageAddress;
        }
        return HAL_ERROR;
    }
    for (page = 0U; page < erase->NbPages; ++page) {
        uint32_t address = erase->PageAddress + page * FLASH_PAGE_SIZE;
        if (!flash_range_ok(address, FLASH_PAGE_SIZE)) {
            return HAL_ERROR;
        }
        memset((void *)(uintptr_t)address, 0xFF, FLASH_PAGE_SIZE);
    }
    if (page_error != 0) {
        *page_error = 0xFFFFFFFFU;
    }
    return HAL_OK;
}

HAL_StatusTypeDef HAL_FLASH_Program(uint32_t type, uint32_t address, uint64_t data)
{
    uint16_t old_value;
    uint16_t new_value;

    if (type != FLASH_TYPEPROGRAM_HALFWORD || !flash_range_ok(address, 2U) || flash_base() == 0) {
        return HAL_ERROR;
    }
    if (g_program_budget == 0) {
        return HAL_ERROR;
    }
    if (g_program_budget > 0) {
        --g_program_budget;
    }
    old_value = *(volatile uint16_t *)(uintptr_t)address;
    /* NOR Flash programming can only clear bits. */
    new_value = (uint16_t)(old_value & (uint16_t)data);
    *(volatile uint16_t *)(uintptr_t)address = new_value;
    ++g_program_count;
    return HAL_OK;
}
