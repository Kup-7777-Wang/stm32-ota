#ifndef BOOT_SERIAL_H
#define BOOT_SERIAL_H

#include "stm32f1xx_hal.h"
#include "boot_target.h"

typedef unsigned BootSerialLink;

typedef enum {
    BOOT_SERIAL_EMPTY = 0,
    BOOT_SERIAL_BYTE,
    BOOT_SERIAL_NEW_FRAME,
    BOOT_SERIAL_RX_LOST
} BootSerialReadResult;

void BootSerial_Start(void);
BootSerialReadResult BootSerial_Read(BootSerialLink link, uint8_t *byte);
#ifdef BOOT_GATEWAY_BUS_LINK
void BootSerial_DiscardInput(BootSerialLink link);
#endif
HAL_StatusTypeDef BootSerial_Reply(BootSerialLink link, const uint8_t *data, uint16_t size);

#endif
