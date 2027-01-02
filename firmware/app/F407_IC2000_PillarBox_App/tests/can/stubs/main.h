#pragma once
#include "can.h"
extern uint16_t test_flash_kib;
#define FLASHSIZE_BASE (&test_flash_kib)
uint32_t HAL_GetDEVID(void);
void Error_Handler(void);
