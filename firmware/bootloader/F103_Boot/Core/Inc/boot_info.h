#ifndef BOOT_INFO_H
#define BOOT_INFO_H

#include <stdint.h>

#define BOOT_INFO_REQUEST_SIZE 9U
#define BOOT_INFO_REPLY_SIZE 17U

typedef struct {
    uint8_t bytes[BOOT_INFO_REQUEST_SIZE];
    uint8_t count;
} BootInfoReceiver;

uint16_t BootInfo_ReceiveByte(BootInfoReceiver *receiver, uint8_t byte, uint16_t flash_kib,
                              uint8_t reply[BOOT_INFO_REPLY_SIZE]);

#endif
