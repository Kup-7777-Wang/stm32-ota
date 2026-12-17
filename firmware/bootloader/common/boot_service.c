#include "boot_app.h"
#include "boot_flash.h"
#include "boot_board_identity.h"
#include "boot_serial.h"
#include "cmsis_os.h"
#include "boot_service.h"
#ifdef BOOT_SERIAL_ROUTE_LINK
#include "ota_route.h"

static OtaRouteReceiver route_rx;
static uint8_t route_inner[BOOT_INFO_MAX_REQUEST_SIZE];
static uint8_t route_reply[OTA_ROUTE_REPLY_MAX];

#ifdef BOOT_GATEWAY_BUS_LINK
static OtaRouteReceiver downstream_rx;

static uint16_t receive_downstream_reply(OtaRouteAddress address, uint8_t sequence, uint8_t command)
{
  uint32_t start = HAL_GetTick();
  uint32_t timeout = OtaRoute_ReplyTimeoutMs(command);
  downstream_rx.count = 0U;
  while (HAL_GetTick() - start < timeout)
  {
    uint8_t byte;
    uint16_t size;
    BootSerialReadResult result = BootSerial_Read(BOOT_GATEWAY_BUS_LINK, &byte);
    if (result == BOOT_SERIAL_EMPTY)
    {
      osDelay(1U);
      continue;
    }
    if (result != BOOT_SERIAL_BYTE)
    {
      downstream_rx.count = 0U;
    }
    if (result == BOOT_SERIAL_RX_LOST)
    {
      continue;
    }
    size = OtaRoute_ReceiveByte(&downstream_rx, byte);
    if (size != 0U && OtaRoute_CheckReply(downstream_rx.bytes, size, address, sequence, (uint8_t)(command | 0x80U)))
    {
      return size;
    }
  }
  return 0U;
}

static uint16_t relay_downstream_frame(const uint8_t *frame, uint16_t size, const uint8_t **response)
{
  OtaRouteAddress target = {0U, 0U};
  OtaRouteStatus status = OTA_ROUTE_BAD_REQUEST;
  if (OtaRoute_UnwrapIc1000Request(frame, size, &target, route_inner, sizeof(route_inner)) != 0U)
  {
    BootSerial_DiscardInput(BOOT_GATEWAY_BUS_LINK);
    if (BootSerial_Reply(BOOT_GATEWAY_BUS_LINK, frame, size) == HAL_OK)
    {
      uint16_t reply_size = receive_downstream_reply(target, frame[4], route_inner[3]);
      if (reply_size != 0U)
      {
        *response = downstream_rx.bytes;
        return reply_size;
      }
      status = OTA_ROUTE_NO_REPLY;
    }
    else
    {
      status = OTA_ROUTE_LINK_ERROR;
    }
  }
  *response = route_reply;
  return OtaRoute_WrapReply(target.board, target.node, frame[4], status, 0, 0U, route_reply);
}
#endif

static uint16_t receive_routed_link(BootInfoReceiver *receiver, BootInfoSession *session,
                                   const BootDeviceIdentity *device, uint8_t byte,
                                   uint8_t reply[BOOT_INFO_MAX_REPLY_SIZE], const uint8_t **response)
{
  const uint8_t *frame = route_rx.bytes;
  uint16_t size;
  uint16_t index;
  uint16_t reply_size = 0U;
  uint8_t routed;

  /* Preserve the PC-facing text probe when no binary frame is in progress. */
  if (route_rx.count == 0U && receiver->allow_text_probe != 0U && byte == '?')
  {
    return BootInfo_ReceiveByte(receiver, session, byte, device, reply);
  }
  size = OtaRoute_ReceiveByte(&route_rx, byte);
  if (size == 0U)
  {
    return 0U;
  }
  routed = frame[3] == OTA_ROUTE_REQUEST;
#ifdef BOOT_SERIAL_ROUTE_ADDRESSED_ONLY
  if (!routed)
  {
    return 0U;
  }
#endif
  if (routed)
  {
#ifdef BOOT_GATEWAY_BUS_LINK
    return relay_downstream_frame(frame, size, response);
#else
    size = OtaRoute_UnwrapRequest(frame, size, device->board_type, device->node_id,
                                  route_inner, sizeof(route_inner));
    frame = route_inner;
#endif
  }
  else if (size > BOOT_INFO_MAX_REQUEST_SIZE)
  {
    return 0U;
  }
  for (index = 0U; index < size; ++index)
  {
    reply_size = BootInfo_ReceiveByte(receiver, session, frame[index], device, reply);
  }
  if (routed && reply_size != 0U)
  {
    *response = route_reply;
    return OtaRoute_WrapReply(device->board_type, device->node_id, frame[4], OTA_ROUTE_OK,
                              reply, reply_size, route_reply);
  }
  return reply_size;
}
#endif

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
      const uint8_t *response = reply;
      BootSerialReadResult result;

#ifdef BOOT_GATEWAY_BUS_LINK
      /* The RS485 link is read only while waiting for a relayed reply. */
      if (link == BOOT_GATEWAY_BUS_LINK)
      {
        continue;
      }
#endif
      result = BootSerial_Read(link, &request);

      if (result == BOOT_SERIAL_EMPTY)
      {
        continue;
      }
      had_input = 1U;
      if (result == BOOT_SERIAL_NEW_FRAME || result == BOOT_SERIAL_RX_LOST)
      {
        receiver->count = 0U;
#ifdef BOOT_SERIAL_ROUTE_LINK
        if (link == BOOT_SERIAL_ROUTE_LINK)
        {
          route_rx.count = 0U;
        }
#endif
      }
      if (result == BOOT_SERIAL_RX_LOST)
      {
        continue;
      }
#ifdef BOOT_SERIAL_ROUTE_LINK
      if (link == BOOT_SERIAL_ROUTE_LINK)
      {
        reply_size = receive_routed_link(receiver, &session, &device, request, reply, &response);
      }
      else
#endif
      {
        reply_size = BootInfo_ReceiveByte(receiver, &session, request, &device, reply);
      }
      if (reply_size == 0U)
      {
        continue;
      }

      /* A supported request holds the Bootloader for this boot. */
      auto_start_pending = 0U;
      if (BootSerial_Reply(link, response, reply_size) == HAL_OK &&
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
