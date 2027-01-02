#pragma once
#include "FreeRTOS.h"
typedef void *TaskHandle_t;
typedef enum {eSetBits} eNotifyAction;
TaskHandle_t xTaskGetCurrentTaskHandle(void);
BaseType_t xTaskNotifyWait(uint32_t, uint32_t, uint32_t *, TickType_t);
BaseType_t xTaskNotifyFromISR(TaskHandle_t, uint32_t, eNotifyAction, BaseType_t *);
