#pragma once
#include <stdint.h>
uint32_t HAL_GetTick(void);
void NVIC_SystemReset(void);
#define HAL_GetUIDw0() 0x44332211U
#define HAL_GetUIDw1() 0x88776655U
#define HAL_GetUIDw2() 0xCCBBAA99U
