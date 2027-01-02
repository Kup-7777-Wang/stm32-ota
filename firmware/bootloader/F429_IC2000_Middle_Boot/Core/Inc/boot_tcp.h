#ifndef BOOT_TCP_H
#define BOOT_TCP_H

/* Call once from a CMSIS-RTOS task after MX_LWIP_Init(). Never returns. */
void BootTcp_Run(void);

#endif
