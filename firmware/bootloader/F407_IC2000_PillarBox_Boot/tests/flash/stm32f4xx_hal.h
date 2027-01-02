/* Host-only HAL stub. Do not add tests/flash to the Keil include path. */
#ifndef TEST_F407_HAL_H
#define TEST_F407_HAL_H

#include <stdint.h>

#define STM32F407xx 1
#define FLASH_SECTOR_5              5U
#define FLASH_SECTOR_6              6U
#define FLASH_BANK_1                1U
#define FLASH_TYPEERASE_SECTORS     0U
#define FLASH_VOLTAGE_RANGE_3       2U
#define FLASH_TYPEPROGRAM_HALFWORD  1U
#define FLASH_TYPEPROGRAM_WORD      2U

typedef struct {
    uint32_t TypeErase, Banks, Sector, NbSectors, VoltageRange;
} FLASH_EraseInitTypeDef;
typedef enum { HAL_OK, HAL_ERROR } HAL_StatusTypeDef;

extern uint16_t mock_size;
#define FLASHSIZE_BASE ((uintptr_t)&mock_size)

uint32_t HAL_GetDEVID(void);
HAL_StatusTypeDef HAL_FLASH_Unlock(void);
HAL_StatusTypeDef HAL_FLASH_Lock(void);
HAL_StatusTypeDef HAL_FLASHEx_Erase(FLASH_EraseInitTypeDef *erase, uint32_t *failed);
HAL_StatusTypeDef HAL_FLASH_Program(uint32_t kind, uint32_t address, uint64_t data);
void FLASH_FlushCaches(void);

#endif
