#pragma once
#include <stdint.h>
typedef uint32_t TickType_t;
typedef long BaseType_t;
#define pdFALSE 0L
#define pdTRUE 1L
#define pdMS_TO_TICKS(ms) ((TickType_t)(ms))
#define configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY 5
#define taskENTER_CRITICAL() ((void)0)
#define taskEXIT_CRITICAL() ((void)0)
#define portYIELD_FROM_ISR(wake) ((void)(wake))
