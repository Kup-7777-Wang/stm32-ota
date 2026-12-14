/* USER CODE BEGIN Header */
/**
  ******************************************************************************
  * File Name          : freertos.c
  * Description        : Code for freertos applications
  ******************************************************************************
  * @attention
  *
  * Copyright (c) 2026 STMicroelectronics.
  * All rights reserved.
  *
  * This software is licensed under terms that can be found in the LICENSE file
  * in the root directory of this software component.
  * If no LICENSE file comes with this software, it is provided AS-IS.
  *
  ******************************************************************************
  */
/* USER CODE END Header */

/* Includes ------------------------------------------------------------------*/
#include "FreeRTOS.h"
#include "task.h"
#include "main.h"
#include "cmsis_os.h"

/* Private includes ----------------------------------------------------------*/
/* USER CODE BEGIN Includes */
#include "boot_app.h"
#include "boot_flash.h"
#include "boot_board_identity.h"
#include "usart.h"
/* USER CODE END Includes */

/* Private typedef -----------------------------------------------------------*/
/* USER CODE BEGIN PTD */

/* USER CODE END PTD */

/* Private define ------------------------------------------------------------*/
/* USER CODE BEGIN PD */
#define BOOT_AUTO_START_WINDOW_MS 5000U

/* USER CODE END PD */

/* Private macro -------------------------------------------------------------*/
/* USER CODE BEGIN PM */

/* USER CODE END PM */

/* Private variables ---------------------------------------------------------*/
/* USER CODE BEGIN Variables */
osThreadId ledTaskHandle;
/* USER CODE END Variables */
osThreadId defaultTaskHandle;

/* Private function prototypes -----------------------------------------------*/
/* USER CODE BEGIN FunctionPrototypes */
void StartLedTask(void const * argument);
/* USER CODE END FunctionPrototypes */

void StartDefaultTask(void const * argument);

void MX_FREERTOS_Init(void); /* (MISRA C 2004 rule 8.1) */

/* GetIdleTaskMemory prototype (linked to static allocation support) */
void vApplicationGetIdleTaskMemory( StaticTask_t **ppxIdleTaskTCBBuffer, StackType_t **ppxIdleTaskStackBuffer, uint32_t *pulIdleTaskStackSize );

/* USER CODE BEGIN GET_IDLE_TASK_MEMORY */
static StaticTask_t xIdleTaskTCBBuffer;
static StackType_t xIdleStack[configMINIMAL_STACK_SIZE];

void vApplicationGetIdleTaskMemory( StaticTask_t **ppxIdleTaskTCBBuffer, StackType_t **ppxIdleTaskStackBuffer, uint32_t *pulIdleTaskStackSize )
{
  *ppxIdleTaskTCBBuffer = &xIdleTaskTCBBuffer;
  *ppxIdleTaskStackBuffer = &xIdleStack[0];
  *pulIdleTaskStackSize = configMINIMAL_STACK_SIZE;
  /* place for user code */
}
/* USER CODE END GET_IDLE_TASK_MEMORY */

/**
  * @brief  FreeRTOS initialization
  * @param  None
  * @retval None
  */
void MX_FREERTOS_Init(void) {
  /* USER CODE BEGIN Init */

  /* USER CODE END Init */

  /* USER CODE BEGIN RTOS_MUTEX */
  /* add mutexes, ... */
  /* USER CODE END RTOS_MUTEX */

  /* USER CODE BEGIN RTOS_SEMAPHORES */
  /* add semaphores, ... */
  /* USER CODE END RTOS_SEMAPHORES */

  /* USER CODE BEGIN RTOS_TIMERS */
  /* start timers, add new ones, ... */
  /* USER CODE END RTOS_TIMERS */

  /* USER CODE BEGIN RTOS_QUEUES */
  /* add queues, ... */
  /* USER CODE END RTOS_QUEUES */

  /* Create the thread(s) */
  /* definition and creation of defaultTask */
  osThreadDef(defaultTask, StartDefaultTask, osPriorityNormal, 0, 128);
  defaultTaskHandle = osThreadCreate(osThread(defaultTask), NULL);

  /* USER CODE BEGIN RTOS_THREADS */
  /* definition and creation of ledTask */
  osThreadDef(ledTask, StartLedTask, osPriorityNormal, 0, 128);
  ledTaskHandle = osThreadCreate(osThread(ledTask), NULL);
  /* USER CODE END RTOS_THREADS */

}

/* USER CODE BEGIN Header_StartDefaultTask */
/**
  * @brief  Function implementing the defaultTask thread.
  * @param  argument: Not used
  * @retval None
  */
/* USER CODE END Header_StartDefaultTask */
void StartDefaultTask(void const * argument)
{
  /* USER CODE BEGIN StartDefaultTask */
  static BootInfoReceiver receiver;
  BootDeviceIdentity device;
  static uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
  uint8_t request;
  uint8_t auto_start_pending = 1U;
  uint16_t reply_size;
  uint32_t boot_window_start = HAL_GetTick();

  device.flash_kib = BootFlash_DeviceSizeKiB();
  device.instrument_type = BOOT_BOARD_INSTRUMENT;
  device.module_role = BOOT_BOARD_ROLE;
  device.node_id = BOOT_BOARD_NODE_ID;
  device.board_type = BOOT_BOARD_TYPE;
  device.uid[0] = HAL_GetUIDw0();
  device.uid[1] = HAL_GetUIDw1();
  device.uid[2] = HAL_GetUIDw2();

  for (;;)
  {
    reply_size = 0U;
    if (HAL_UART_Receive(&huart4, &request, 1U, 20U) == HAL_OK)
    {
      reply_size = BootInfo_ReceiveByte(&receiver, request, &device, reply);
    }
    else
    {
      receiver.count = 0U;
    }

    if (reply_size > 0U)
    {
      /* A supported request holds the Bootloader for this boot. */
      auto_start_pending = 0U;
      if (HAL_UART_Transmit(&huart4, reply, reply_size, 20U) != HAL_OK)
      {
        /* A partial reply cannot confirm RUN_APP; drop this request so the
         * host can retry the command. */
        receiver.run_requested = 0U;
      }
    }
    if (auto_start_pending != 0U &&
        (HAL_GetTick() - boot_window_start) >= BOOT_AUTO_START_WINDOW_MS)
    {
      /* Check once. An invalid image leaves the serial recovery path available. */
      auto_start_pending = 0U;
      receiver.run_requested = (uint8_t)(BootApp_Validate(0) == BOOT_APP_OK);
    }
    if (receiver.run_requested != 0U)
    {
      /* On reset, hand off before initializing peripherals or the scheduler. */
      BootJump_Request();
      NVIC_SystemReset();
    }
  }
  /* USER CODE END StartDefaultTask */
}

/* Private application code --------------------------------------------------*/
/* USER CODE BEGIN Application */
/**
  * @brief  Function implementing the ledTask thread.
  * @param  argument: Not used
  * @retval None
  */
void StartLedTask(void const * argument)
{
  (void)argument;

  for (;;)
  {
    HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    osDelay(100U);
  }
}
/* USER CODE END Application */

