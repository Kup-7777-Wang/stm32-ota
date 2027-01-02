#ifndef PILLAR_OTA_H
#define PILLAR_OTA_H

#include <stdbool.h>

/* Report the running software version, independently of the Boot record. */
#define PILLAR_APP_VERSION_MAJOR  1U
#define PILLAR_APP_VERSION_MINOR  0U
#define PILLAR_APP_VERSION_PATCH  0U
#define PILLAR_APP_BOARD          5U

/* Run in the default task after MX_CAN1_Init. For integration in an existing
 * task, call Init once and Poll every millisecond from that same task. */
void PillarOta_Run(void);
bool PillarOta_Init(void);
void PillarOta_Poll(void);

/* Latch TXOK before the generated HAL dispatcher clears the mailbox flags. */
void PillarOta_TxIRQHandler(void);

#endif
