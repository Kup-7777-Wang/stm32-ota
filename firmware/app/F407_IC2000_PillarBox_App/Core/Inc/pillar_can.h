#ifndef PILLAR_CAN_H
#define PILLAR_CAN_H

#include <stdint.h>
#include <stdbool.h>

/* One ISO-TP responder on CAN1. The same task owns RX, TX and notifications.
 * Read returns one complete packet, valid until the next Read. */
bool PillarCan_Start(void);
uint16_t PillarCan_Read(const uint8_t **packet);
bool PillarCan_Reply(const uint8_t *packet, uint16_t size);
void TIM6_DAC_IRQHandler(void);

#endif
