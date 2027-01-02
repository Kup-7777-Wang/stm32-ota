#ifndef PILLAR_TEST_CAN_H
#define PILLAR_TEST_CAN_H
#include "stm32f4xx_hal.h"
#define HAL_GetUIDw0() 0x04030201U
#define HAL_GetUIDw1() 0x08070605U
#define HAL_GetUIDw2() 0x0C0B0A09U
uint32_t HAL_GetTick(void);
void Test_Reset(void);
#define NVIC_SystemReset() do { Test_Reset(); return; } while (0)
#endif
