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
#include "boot_serial.h"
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
  static BootInfoReceiver receivers[BOOT_SERIAL_COUNT];
  static BootInfoSession session;
  BootDeviceIdentity device;
  static uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE];
  uint8_t auto_start_pending = 1U;
  uint32_t boot_window_start;

  device.flash_kib = BootFlash_DeviceSizeKiB();
  device.instrument_type = BOOT_BOARD_INSTRUMENT;
  device.module_role = BOOT_BOARD_ROLE;
  device.node_id = BOOT_BOARD_NODE_ID;
  device.board_type = BOOT_BOARD_TYPE;
  device.uid[0] = HAL_GetUIDw0();
  device.uid[1] = HAL_GetUIDw1();
  device.uid[2] = HAL_GetUIDw2();

  (void)argument;
  receivers[BOOT_SERIAL_DEBUG].allow_text_probe = 1U;
  boot_window_start = HAL_GetTick();
  BootSerial_Start();

  for (;;)
  {
    unsigned link;
    uint8_t had_input = 0U;

    for (link = 0U; link < BOOT_SERIAL_COUNT; ++link)
    {
      BootInfoReceiver *receiver = &receivers[link];
      uint8_t request;
      uint16_t reply_size;
      BootSerialReadResult result = BootSerial_Read((BootSerialLink)link, &request);

      if (result == BOOT_SERIAL_EMPTY)
      {
        continue;
      }
      had_input = 1U;
      if (result == BOOT_SERIAL_NEW_FRAME || result == BOOT_SERIAL_RX_LOST)
      {
        receiver->count = 0U;
      }
      if (result == BOOT_SERIAL_RX_LOST)
      {
        continue;
      }
      reply_size = BootInfo_ReceiveByte(receiver, &session, request, &device, reply);
      if (reply_size == 0U)
      {
        continue;
      }

      /* A supported request holds the Bootloader for this boot. */
      auto_start_pending = 0U;
      if (BootSerial_Reply((BootSerialLink)link, reply, reply_size) == HAL_OK &&
          receiver->run_requested != 0U)
      {
        BootJump_Request();
        NVIC_SystemReset();
      }
      /* A partial reply leaves RUN_APP available for a host retry. */
      receiver->run_requested = 0U;
    }
    if (auto_start_pending != 0U &&
        (HAL_GetTick() - boot_window_start) >= BOOT_AUTO_START_WINDOW_MS)
    {
      /* Check once. An invalid image leaves the serial recovery path available. */
      auto_start_pending = 0U;
      if (BootApp_Validate(0) == BOOT_APP_OK)
      {
        BootJump_Request();
        NVIC_SystemReset();
      }
    }
    if (had_input == 0U)
    {
      osDelay(1U);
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

