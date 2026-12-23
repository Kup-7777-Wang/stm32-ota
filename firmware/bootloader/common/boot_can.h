#ifndef BOOT_CAN_H
#define BOOT_CAN_H

#include "stm32f1xx_hal.h"

/* One physical, half-duplex ISO-TP link over classic CAN. */
void BootCan_Start(uint32_t request_id, uint32_t reply_id);

/* A completed packet is readable until the next call. Zero means no packet. */
uint16_t BootCan_Read(const uint8_t **packet);
HAL_StatusTypeDef BootCan_Reply(const uint8_t *packet, uint16_t size);

#endif
