#ifndef BOOT_CAN_PORT_H
#define BOOT_CAN_PORT_H

/* CubeMX owns the CAN1 TX vector. TIM6 is dedicated to ISO-TP pacing;
 * TIM14 remains the HAL tick source and the DAC is unused in this Boot. */
#define BOOT_CAN_HANDLE          hcan1
#define BOOT_CAN_TX_IRQ          CAN1_TX_IRQn
#define BOOT_CAN_TX_HANDLER      BootCan_TxIRQHandler
#define BOOT_CAN_TIM6_IRQ        TIM6_DAC_IRQn
#define BOOT_CAN_TIM6_HANDLER    TIM6_DAC_IRQHandler

void BootCan_TxIRQHandler(void);
void TIM6_DAC_IRQHandler(void);

#endif
