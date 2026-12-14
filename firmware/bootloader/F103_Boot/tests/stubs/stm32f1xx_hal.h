#ifndef STM32F1XX_HAL_H
#define STM32F1XX_HAL_H

/* Host-test stub of the STM32F1 HAL Flash API used by the Bootloader modules.
 * Placed in the include path before the real driver headers. */

#include <stdint.h>

typedef enum {
    HAL_OK = 0x00,
    HAL_ERROR = 0x01,
    HAL_BUSY = 0x02,
    HAL_TIMEOUT = 0x03
} HAL_StatusTypeDef;

#define FLASH_PAGE_SIZE           0x800U
#define FLASH_TYPEERASE_PAGES     0x00000000U
#define FLASH_BANK_1              1U
#define FLASH_TYPEPROGRAM_HALFWORD 0x00000001U

typedef struct {
    uint32_t TypeErase;
    uint32_t Banks;
    uint32_t PageAddress;
    uint32_t NbPages;
} FLASH_EraseInitTypeDef;

extern uint16_t g_mock_flash_size_kib;
#define FLASHSIZE_BASE ((uintptr_t)(&g_mock_flash_size_kib))

HAL_StatusTypeDef HAL_FLASH_Unlock(void);
HAL_StatusTypeDef HAL_FLASH_Lock(void);
HAL_StatusTypeDef HAL_FLASHEx_Erase(FLASH_EraseInitTypeDef *erase, uint32_t *page_error);
HAL_StatusTypeDef HAL_FLASH_Program(uint32_t type, uint32_t address, uint64_t data);

#endif
