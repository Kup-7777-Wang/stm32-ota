/* IC2000 F407 APP endpoint. Same ISO-TP timing, interrupt notifications and
 * mailbox completion rules as the AS160/F407 Boot transport. No bootloader
 * headers or Flash routines are linked into the application. */
#include "pillar_can.h"
#include "pillar_ota.h"
#include "ic2000_pillar_can.h"
#include "ota_app_poll.h"
#include "can.h"
#include "cmsis_os.h"
#include "FreeRTOS.h"
#include "task.h"
#include <string.h>

#define CAN_FRAME_BYTES      8U
#define CAN_FIRST_BYTES      6U
#define CAN_FOLLOWING_BYTES  7U
#define CAN_SEGMENT_TIMEOUT  250U
#define CAN_REPLY_TIMEOUT    3000U
#define CAN_RX_STMIN         2U
#define CAN_RX_FIFO_DEPTH    3U
#define CAN_PACE_CLOCK_HZ    500000U
#define CAN_PACE_TICKS_MS    (CAN_PACE_CLOCK_HZ / 1000U)
#define CAN_EVENT_TX         (1U << 0)
#define CAN_EVENT_PACE       (1U << 1)
#define CAN_TX_COMPLETE_MASK (CAN_TSR_RQCP0 | CAN_TSR_RQCP1 | CAN_TSR_RQCP2)

enum {
    CAN_TP_FIRST = 0x10U,
    CAN_TP_FOLLOWING = 0x20U,
    CAN_TP_CONTINUE = 0x30U,
    CAN_TP_WAIT = 0x31U,
    CAN_TP_OVERFLOW = 0x32U
};

/* The APP handles only routed IDENTIFY and ENTER_BOOTLOADER. The running
 * Bootloader owns DATA and its much larger reassembly buffer. */
static struct {
    uint16_t expected;
    uint16_t received;
    uint8_t next_sequence;
    uint32_t last_rx;
    uint8_t packet[OTA_APP_POLL_MAX_REQUEST_SIZE];
} rx;
static TaskHandle_t can_task;
static volatile uint32_t tx_complete_mask;
static volatile HAL_StatusTypeDef tx_result;

static void notify_can_task(uint32_t event)
{
    BaseType_t wake = pdFALSE;
    xTaskNotifyFromISR(can_task, event, eSetBits, &wake);
    portYIELD_FROM_ISR(wake);
}

void PillarOta_TxIRQHandler(void)
{
    uint32_t status = hcan1.Instance->TSR;
    uint32_t completed = status & CAN_TX_COMPLETE_MASK;
    uint32_t expected_mailbox = tx_complete_mask;

    /* Writing RQCP clears TXOK as well, so use the snapshot above. */
    hcan1.Instance->TSR = completed;
    if ((completed & expected_mailbox) != 0U) {
        tx_result = (status & (expected_mailbox << 1U)) != 0U ? HAL_OK : HAL_ERROR;
        tx_complete_mask = 0U;
        notify_can_task(CAN_EVENT_TX);
    }
}

void TIM6_DAC_IRQHandler(void)
{
    if ((TIM6->SR & TIM_SR_UIF) != 0U && (TIM6->DIER & TIM_DIER_UIE) != 0U) {
        TIM6->SR = 0U;
        TIM6->DIER = 0U;
        notify_can_task(CAN_EVENT_PACE);
    }
}

static HAL_StatusTypeDef start_can_interrupts(void)
{
    RCC_ClkInitTypeDef clocks;
    uint32_t flash_latency;
    uint32_t timer_clock = HAL_RCC_GetPCLK1Freq();

    HAL_RCC_GetClockConfig(&clocks, &flash_latency);
    if (clocks.APB1CLKDivider != RCC_HCLK_DIV1) {
        timer_clock *= 2U;
    }
    if (timer_clock < CAN_PACE_CLOCK_HZ || (timer_clock % CAN_PACE_CLOCK_HZ) != 0U) {
        return HAL_ERROR;
    }

    __HAL_RCC_TIM6_CLK_ENABLE();
    TIM6->DIER = 0U;
    /* 2 us per count allows the full 127 ms STmin range in 16 bits. */
    TIM6->CR1 = TIM_CR1_OPM | TIM_CR1_URS;
    TIM6->PSC = timer_clock / CAN_PACE_CLOCK_HZ - 1U;
    TIM6->EGR = TIM_EGR_UG;
    TIM6->SR = 0U;

    can_task = xTaskGetCurrentTaskHandle();
    HAL_NVIC_SetPriority(TIM6_DAC_IRQn, configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY, 0U);
    HAL_NVIC_ClearPendingIRQ(TIM6_DAC_IRQn);
    HAL_NVIC_EnableIRQ(TIM6_DAC_IRQn);
    HAL_NVIC_SetPriority(CAN1_TX_IRQn, configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY, 0U);
    HAL_NVIC_ClearPendingIRQ(CAN1_TX_IRQn);
    HAL_NVIC_EnableIRQ(CAN1_TX_IRQn);
    return HAL_CAN_ActivateNotification(&hcan1, CAN_IT_TX_MAILBOX_EMPTY);
}

bool PillarCan_Start(void)
{
    const uint32_t filter_id = (IC2000_PILLAR_REQUEST_ID << 3U) | CAN_ID_EXT;
    CAN_FilterTypeDef filter = {0};

    rx.expected = 0U;
    filter.FilterBank = 0U;
    filter.FilterMode = CAN_FILTERMODE_IDMASK;
    filter.FilterScale = CAN_FILTERSCALE_32BIT;
    filter.FilterIdHigh = filter_id >> 16U;
    filter.FilterIdLow = filter_id & 0xFFFFU;
    filter.FilterMaskIdHigh = 0xFFFFU;
    filter.FilterMaskIdLow = 0xFFFEU;
    filter.FilterFIFOAssignment = CAN_FILTER_FIFO0;
    filter.FilterActivation = ENABLE;
    filter.SlaveStartFilterBank = 14U;
    return HAL_CAN_ConfigFilter(&hcan1, &filter) == HAL_OK &&
           HAL_CAN_Start(&hcan1) == HAL_OK && start_can_interrupts() == HAL_OK;
}

static void discard_input(void)
{
    CAN_RxHeaderTypeDef header;
    uint8_t ignored[CAN_FRAME_BYTES];
    unsigned i;
    rx.expected = 0U;
    __HAL_CAN_CLEAR_FLAG(&hcan1, CAN_FLAG_FOV0);
    for (i = 0U; i < CAN_RX_FIFO_DEPTH && HAL_CAN_GetRxFifoFillLevel(&hcan1, CAN_RX_FIFO0) > 0U; ++i) {
        (void)HAL_CAN_GetRxMessage(&hcan1, CAN_RX_FIFO0, &header, ignored);
    }
}

static uint8_t read_frame(uint8_t data[CAN_FRAME_BYTES])
{
    CAN_RxHeaderTypeDef header;

    if (__HAL_CAN_GET_FLAG(&hcan1, CAN_FLAG_FOV0)) {
        discard_input();
        return 0U;
    }
    if (HAL_CAN_GetRxFifoFillLevel(&hcan1, CAN_RX_FIFO0) == 0U ||
        HAL_CAN_GetRxMessage(&hcan1, CAN_RX_FIFO0, &header, data) != HAL_OK ||
        header.IDE != CAN_ID_EXT || header.RTR != CAN_RTR_DATA ||
        header.ExtId != IC2000_PILLAR_REQUEST_ID || header.DLC > CAN_FRAME_BYTES) {
        return 0U;
    }
    return (uint8_t)header.DLC;
}

static uint32_t remaining_time(uint32_t start, uint32_t timeout_ms)
{
    uint32_t elapsed = HAL_GetTick() - start;
    return elapsed < timeout_ms ? timeout_ms - elapsed : 0U;
}

static uint8_t wait_event(uint32_t event, uint32_t timeout_ms)
{
    uint32_t events;
    /* One extra RTOS tick covers rounding of the timeout, not the send interval. */
    return xTaskNotifyWait(0U, UINT32_MAX, &events, pdMS_TO_TICKS(timeout_ms) + 1U) == pdTRUE &&
           (events & event) != 0U;
}

static HAL_StatusTypeDef send_frame(uint8_t data[CAN_FRAME_BYTES],
                                   uint8_t size, uint32_t timeout_ms)
{
    CAN_TxHeaderTypeDef header = {0};
    HAL_StatusTypeDef status;
    uint32_t mailbox;

    if (timeout_ms == 0U) {
        return HAL_TIMEOUT;
    }
    header.ExtId = IC2000_PILLAR_REPLY_ID;
    header.IDE = CAN_ID_EXT;
    header.RTR = CAN_RTR_DATA;
    header.DLC = size;

    /* A completion can arrive immediately after TXRQ. Arm its mailbox before
       the ISR can run and discard any notification left by a timed-out send. */
    (void)xTaskNotifyWait(0U, UINT32_MAX, 0, 0U);
    taskENTER_CRITICAL();
    status = HAL_CAN_AddTxMessage(&hcan1, &header, data, &mailbox);
    if (status == HAL_OK) {
        tx_complete_mask = mailbox == CAN_TX_MAILBOX0 ? CAN_TSR_RQCP0 :
                           (mailbox == CAN_TX_MAILBOX1 ? CAN_TSR_RQCP1 : CAN_TSR_RQCP2);
    }
    taskEXIT_CRITICAL();
    if (status != HAL_OK) {
        return status;
    }
    if (wait_event(CAN_EVENT_TX, timeout_ms < CAN_SEGMENT_TIMEOUT ? timeout_ms : CAN_SEGMENT_TIMEOUT)) {
        return tx_result;
    }

    taskENTER_CRITICAL();
    tx_complete_mask = 0U;
    (void)HAL_CAN_AbortTxRequest(&hcan1, mailbox);
    taskEXIT_CRITICAL();
    return HAL_TIMEOUT;
}

static HAL_StatusTypeDef wait_separation(uint32_t ticks, uint32_t timeout_ms)
{
    if (ticks == 0U) {
        return HAL_OK;
    }
    if (timeout_ms * CAN_PACE_TICKS_MS <= ticks) {
        return HAL_TIMEOUT;
    }

    (void)xTaskNotifyWait(0U, UINT32_MAX, 0, 0U);
    TIM6->ARR = ticks - 1U;
    TIM6->EGR = TIM_EGR_UG;
    TIM6->SR = 0U;
    TIM6->DIER = TIM_DIER_UIE;
    SET_BIT(TIM6->CR1, TIM_CR1_CEN);
    if (wait_event(CAN_EVENT_PACE, timeout_ms)) {
        return HAL_OK;
    }

    taskENTER_CRITICAL();
    TIM6->DIER = 0U;
    CLEAR_BIT(TIM6->CR1, TIM_CR1_CEN);
    TIM6->SR = 0U;
    HAL_NVIC_ClearPendingIRQ(TIM6_DAC_IRQn);
    taskEXIT_CRITICAL();
    return HAL_TIMEOUT;
}

uint16_t PillarCan_Read(const uint8_t **packet)
{
    uint8_t data[CAN_FRAME_BYTES];
    uint8_t size;
    uint8_t type;
    uint16_t count;

    if (rx.expected != 0U && HAL_GetTick() - rx.last_rx >= CAN_SEGMENT_TIMEOUT) {
        rx.expected = 0U;
    }
    size = read_frame(data);
    if (size == 0U) {
        return 0U;
    }
    type = data[0] & 0xF0U;
    if (type == CAN_TP_FIRST) {
        uint16_t length;
        uint8_t flow[CAN_FRAME_BYTES] = {CAN_TP_CONTINUE, 0U, CAN_RX_STMIN};

        rx.expected = 0U;
        if (size != CAN_FRAME_BYTES) {
            return 0U;
        }
        length = (uint16_t)(((uint16_t)(data[0] & 0x0FU) << 8U) | data[1]);
        if (length <= CAN_FOLLOWING_BYTES) {
            return 0U;
        }
        if (length > sizeof(rx.packet)) {
            flow[0] = CAN_TP_OVERFLOW;
            (void)send_frame(flow, 3U, CAN_SEGMENT_TIMEOUT);
            return 0U;
        }
        if (send_frame(flow, 3U, CAN_SEGMENT_TIMEOUT) == HAL_OK) {
            memcpy(rx.packet, data + 2U, CAN_FIRST_BYTES);
            rx.received = CAN_FIRST_BYTES;
            rx.expected = length;
            rx.next_sequence = 1U;
            rx.last_rx = HAL_GetTick();
        }
        return 0U;
    }
    /* An addressed request cannot fit into a single CAN frame. */
    if (type != CAN_TP_FOLLOWING) {
        rx.expected = 0U;
        return 0U;
    }
    if (rx.expected == 0U) {
        return 0U;
    }

    count = rx.expected - rx.received;
    if (count > CAN_FOLLOWING_BYTES) {
        count = CAN_FOLLOWING_BYTES;
    }
    if ((data[0] & 0x0FU) != rx.next_sequence || size < count + 1U) {
        rx.expected = 0U;
        return 0U;
    }
    memcpy(rx.packet + rx.received, data + 1U, count);
    rx.received += count;
    rx.next_sequence = (rx.next_sequence + 1U) & 0x0FU;
    rx.last_rx = HAL_GetTick();
    if (rx.received != rx.expected) {
        return 0U;
    }
    rx.expected = 0U;
    *packet = rx.packet;
    return rx.received;
}

static HAL_StatusTypeDef wait_flow_control(uint8_t *block_size, uint32_t *separation_ticks,
                                           uint32_t tx_start, uint32_t timeout_ms)
{
    uint32_t start = HAL_GetTick();
    uint8_t data[CAN_FRAME_BYTES];

    while (HAL_GetTick() - start < CAN_SEGMENT_TIMEOUT &&
           HAL_GetTick() - tx_start < timeout_ms) {
        if (read_frame(data) >= 3U) {
            if (data[0] == CAN_TP_CONTINUE) {
                uint8_t timing = data[2];
                *block_size = data[1];
                if (timing <= 0x7FU) {
                    *separation_ticks = timing * CAN_PACE_TICKS_MS;
                } else if (timing >= 0xF1U && timing <= 0xF9U) {
                    *separation_ticks = (timing - 0xF0U) * (CAN_PACE_TICKS_MS / 10U);
                } else {
                    *separation_ticks = 127U * CAN_PACE_TICKS_MS;
                }
                return HAL_OK;
            }
            if (data[0] == CAN_TP_OVERFLOW) {
                return HAL_ERROR;
            }
            if (data[0] == CAN_TP_WAIT) {
                start = HAL_GetTick();
            }
        }
        osDelay(1U);
    }
    return HAL_TIMEOUT;
}

bool PillarCan_Reply(const uint8_t *packet, uint16_t size)
{
    uint8_t data[CAN_FRAME_BYTES] = {0};
    uint16_t offset;
    uint8_t sequence = 1U;
    uint8_t remaining_in_block = 0U;
    uint32_t separation_ticks = 0U;
    uint32_t start = HAL_GetTick();

    if (size <= CAN_FOLLOWING_BYTES || size > OTA_ROUTE_REPLY_MAX) {
        return false;
    }
    data[0] = CAN_TP_FIRST | (uint8_t)(size >> 8U);
    data[1] = (uint8_t)size;
    memcpy(data + 2U, packet, CAN_FIRST_BYTES);
    if (send_frame(data, CAN_FRAME_BYTES, CAN_REPLY_TIMEOUT) != HAL_OK) {
        return false;
    }

    for (offset = CAN_FIRST_BYTES; offset < size;) {
        uint16_t count = size - offset;
        if (remaining_in_block == 0U) {
            if (wait_flow_control(&remaining_in_block, &separation_ticks, start, CAN_REPLY_TIMEOUT) != HAL_OK) {
                return false;
            }
            if (remaining_in_block == 0U) {
                remaining_in_block = 255U; /* BS=0 allows the entire reply. */
            }
        }
        if (wait_separation(separation_ticks, remaining_time(start, CAN_REPLY_TIMEOUT)) != HAL_OK) {
            return false;
        }
        if (count > CAN_FOLLOWING_BYTES) {
            count = CAN_FOLLOWING_BYTES;
        }
        data[0] = CAN_TP_FOLLOWING | sequence;
        memcpy(data + 1U, packet + offset, count);
        if (send_frame(data, (uint8_t)(count + 1U), remaining_time(start, CAN_REPLY_TIMEOUT)) != HAL_OK) {
            return false;
        }
        --remaining_in_block;
        sequence = (sequence + 1U) & 0x0FU;
        offset += count;
    }
    return true;
}
