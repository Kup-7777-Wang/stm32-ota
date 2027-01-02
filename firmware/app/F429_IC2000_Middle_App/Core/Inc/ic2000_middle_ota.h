#ifndef IC2000_MIDDLE_OTA_H
#define IC2000_MIDDLE_OTA_H

/* Keep the endpoint and the board identity in sync with the F429 Boot. */
#define IC2000_APP_VERSION_MAJOR  1U
#define IC2000_APP_VERSION_MINOR  0U
#define IC2000_APP_VERSION_PATCH  0U
#define IC2000_APP_TCP_PORT       5000U
#define IC2000_APP_PC_IP          192,168,110,80

/* Runs in one FreeRTOS task, after MX_LWIP_Init(). */
void IC2000_MiddleOtaRun(void);

#endif
