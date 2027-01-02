#pragma once
#include <stdint.h>
typedef enum { HAL_OK, HAL_ERROR, HAL_BUSY, HAL_TIMEOUT } HAL_StatusTypeDef;
typedef struct { uint32_t TSR; } CAN_TypeDef; typedef struct { CAN_TypeDef *Instance; } CAN_HandleTypeDef;
typedef struct { uint32_t ExtId, IDE, RTR, DLC; } CAN_TxHeaderTypeDef;
typedef CAN_TxHeaderTypeDef CAN_RxHeaderTypeDef;
typedef struct {
    uint32_t FilterIdHigh, FilterIdLow, FilterMaskIdHigh, FilterMaskIdLow;
    uint32_t FilterFIFOAssignment, FilterBank, FilterMode, FilterScale, FilterActivation, SlaveStartFilterBank;
} CAN_FilterTypeDef;
#define CAN_FILTERMODE_IDMASK 0U
#define CAN_FILTERSCALE_32BIT 1U
#define CAN_FILTER_FIFO0 0U
#define CAN_RX_FIFO0 0U
#define ENABLE 1U
#define CAN_ID_EXT 4U
#define CAN_RTR_DATA 0U
#define CAN_FLAG_FOV0 1U
#define CAN_FLAG_RQCP0 2U
#define CAN_FLAG_RQCP1 3U
#define CAN_FLAG_RQCP2 4U
#define CAN_FLAG_TXOK0 5U
#define CAN_FLAG_TXOK1 6U
#define CAN_FLAG_TXOK2 7U
#define CAN_TX_MAILBOX0 1U
#define CAN_TX_MAILBOX1 2U
uint32_t HAL_GetTick(void);
HAL_StatusTypeDef HAL_CAN_ConfigFilter(CAN_HandleTypeDef *, CAN_FilterTypeDef *);
HAL_StatusTypeDef HAL_CAN_Start(CAN_HandleTypeDef *);
uint32_t HAL_CAN_GetRxFifoFillLevel(CAN_HandleTypeDef *, uint32_t);
HAL_StatusTypeDef HAL_CAN_GetRxMessage(CAN_HandleTypeDef *, uint32_t, CAN_RxHeaderTypeDef *, uint8_t *);
HAL_StatusTypeDef HAL_CAN_AddTxMessage(CAN_HandleTypeDef *, CAN_TxHeaderTypeDef *, uint8_t *, uint32_t *);
uint32_t HAL_CAN_IsTxMessagePending(CAN_HandleTypeDef *, uint32_t);
HAL_StatusTypeDef HAL_CAN_AbortTxRequest(CAN_HandleTypeDef *, uint32_t);
uint8_t GetFlag(uint32_t);
void ClearFlag(uint32_t);
#define __HAL_CAN_GET_FLAG(h, f) GetFlag(f)
#define __HAL_CAN_CLEAR_FLAG(h, f) ClearFlag(f)
#define CAN_FILTER_FIFO1 1U
#define CAN_RX_FIFO1 1U
#define CAN_FLAG_FOV1 8U
uint32_t HAL_GetUIDw0(void);
uint32_t HAL_GetUIDw1(void);
uint32_t HAL_GetUIDw2(void);
void NVIC_SystemReset(void);

#define CAN_TSR_RQCP0 (1U << 0)
#define CAN_TSR_RQCP1 (1U << 8)
#define CAN_TSR_RQCP2 (1U << 16)
#define CAN_IT_TX_MAILBOX_EMPTY 1U
typedef struct { uint32_t CR1, DIER, SR, PSC, ARR, EGR; } TIM_TypeDef;
extern TIM_TypeDef timer;
#define TIM6 (&timer)
#define TIM_CR1_CEN 1U
#define TIM_CR1_URS 4U
#define TIM_CR1_OPM 8U
#define TIM_DIER_UIE 1U
#define TIM_SR_UIF 1U
#define TIM_EGR_UG 1U
#define TIM6_DAC_IRQn 54U
#define CAN1_TX_IRQn 19U
#define __HAL_RCC_TIM6_CLK_ENABLE() ((void)0)
#define SET_BIT(a,b) ((a) |= (b))
#define CLEAR_BIT(a,b) ((a) &= ~(b))
#define RCC_HCLK_DIV1 0U
typedef struct { uint32_t APB1CLKDivider; } RCC_ClkInitTypeDef;
uint32_t HAL_RCC_GetPCLK1Freq(void);
void HAL_RCC_GetClockConfig(RCC_ClkInitTypeDef *, uint32_t *);
void HAL_NVIC_SetPriority(uint32_t, uint32_t, uint32_t);
void HAL_NVIC_ClearPendingIRQ(uint32_t);
void HAL_NVIC_EnableIRQ(uint32_t);
HAL_StatusTypeDef HAL_CAN_ActivateNotification(CAN_HandleTypeDef *, uint32_t);

extern CAN_HandleTypeDef hcan1;
typedef TIM_TypeDef TIM_HandleTypeDef;
void HAL_CAN_IRQHandler(CAN_HandleTypeDef *);
void HAL_TIM_IRQHandler(TIM_HandleTypeDef *);
