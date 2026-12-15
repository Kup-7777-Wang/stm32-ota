#include "boot_app.h"
#include "boot_flash.h"
#include "boot_board_identity.h"
#include "boot_serial.h"
#include "cmsis_os.h"
#include "boot_service.h"

#define BOOT_AUTO_START_WINDOW_MS 5000U

void BootService_Run(void)
{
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

  receivers[BOOT_SERIAL_PROBE_LINK].allow_text_probe = 1U;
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
      BootSerialReadResult result = BootSerial_Read(link, &request);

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
      if (BootSerial_Reply(link, reply, reply_size) == HAL_OK &&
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
}
