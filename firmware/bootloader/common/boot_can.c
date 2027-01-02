#include "boot_can.h"

#include <string.h>
#include "boot_info.h"
#include "cmsis_os.h"
#include "FreeRTOS.h"
#include "task.h"
#include "ota_route.h"

/* Defaults for AS160 and Tigger. Other targets map their bxCAN handle,
 * IRQ numbers and entry points in boot_target.h. TIM6 is the pacing timer. */
#ifndef BOOT_CAN_HANDLE
#define BOOT_CAN_HANDLE          hcan
#endif
#ifndef BOOT_CAN_TX_IRQ
#define BOOT_CAN_TX_IRQ          USB_HP_CAN1_TX_IRQn
#endif
#ifndef BOOT_CAN_TX_HANDLER
#define BOOT_CAN_TX_HANDLER      USB_HP_CAN1_TX_IRQHandler
#endif
#ifndef BOOT_CAN_TIM6_IRQ
#define BOOT_CAN_TIM6_IRQ        TIM6_IRQn
#endif
#ifndef BOOT_CAN_TIM6_HANDLER
#define BOOT_CAN_TIM6_HANDLER    TIM6_IRQHandler
#endif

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
#define CAN_PACKET_MAX       OTA_ROUTE_REQUEST_SIZE(BOOT_INFO_MAX_REQUEST_SIZE)

enum {
    CAN_TP_SINGLE = 0x00U,
    CAN_TP_FIRST = 0x10U,
    CAN_TP_FOLLOWING = 0x20U,
    CAN_TP_CONTINUE = 0x30U,
    CAN_TP_WAIT = 0x31U,
    CAN_TP_OVERFLOW = 0x32U
};

typedef struct {
    uint32_t rx_id;
    uint32_t tx_id;
    uint32_t fifo;
    uint32_t overrun_flag;
    uint8_t active;
    uint16_t expected;
    uint16_t received;
    uint8_t next_sequence;
    uint32_t last_rx;
    uint8_t packet[CAN_PACKET_MAX];
} BootCanLink;

static BootCanLink local_link;
#ifdef BOOT_CAN_RELAY_TX_ID
static BootCanLink downstream_link;
#endif
/* The BootService task is the sole owner of both links and the pacing timer. */
static TaskHandle_t can_task;
static volatile uint32_t tx_complete_mask;
static volatile HAL_StatusTypeDef tx_result;

static void notify_can_task(uint32_t event)
{
    BaseType_t wake = pdFALSE;
    xTaskNotifyFromISR(can_task, event, eSetBits, &wake);
    portYIELD_FROM_ISR(wake);
}

void BOOT_CAN_TX_HANDLER(void)
{
    uint32_t status = BOOT_CAN_HANDLE.Instance->TSR;
    uint32_t completed = status & CAN_TX_COMPLETE_MASK;
    uint32_t expected_mailbox = tx_complete_mask;

    /* Writing RQCP clears TXOK as well, so use the snapshot above. */
    BOOT_CAN_HANDLE.Instance->TSR = completed;
    if ((completed & expected_mailbox) != 0U) {
        tx_result = (status & (expected_mailbox << 1U)) != 0U ? HAL_OK : HAL_ERROR;
        tx_complete_mask = 0U;
        notify_can_task(CAN_EVENT_TX);
    }
}

void BOOT_CAN_TIM6_HANDLER(void)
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
    HAL_NVIC_SetPriority(BOOT_CAN_TIM6_IRQ, configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY, 0U);
    HAL_NVIC_ClearPendingIRQ(BOOT_CAN_TIM6_IRQ);
    HAL_NVIC_EnableIRQ(BOOT_CAN_TIM6_IRQ);
    HAL_NVIC_SetPriority(BOOT_CAN_TX_IRQ, configLIBRARY_MAX_SYSCALL_INTERRUPT_PRIORITY, 0U);
    HAL_NVIC_ClearPendingIRQ(BOOT_CAN_TX_IRQ);
    HAL_NVIC_EnableIRQ(BOOT_CAN_TX_IRQ);
    return HAL_CAN_ActivateNotification(&BOOT_CAN_HANDLE, CAN_IT_TX_MAILBOX_EMPTY);
}

static void configure_link(BootCanLink *link, uint32_t rx_id, uint32_t tx_id, uint32_t fifo, uint32_t bank)
{
    const uint32_t filter_id = (rx_id << 3U) | CAN_ID_EXT;
    CAN_FilterTypeDef filter = {0};

    link->expected = 0U;
    link->rx_id = rx_id;
    link->tx_id = tx_id;
    link->fifo = fifo;
    link->overrun_flag = fifo == CAN_RX_FIFO0 ? CAN_FLAG_FOV0 : CAN_FLAG_FOV1;
    filter.FilterBank = bank;
    filter.FilterMode = CAN_FILTERMODE_IDMASK;
    filter.FilterScale = CAN_FILTERSCALE_32BIT;
    filter.FilterIdHigh = filter_id >> 16U;
    filter.FilterIdLow = filter_id & 0xFFFFU;
    filter.FilterMaskIdHigh = 0xFFFFU;
    filter.FilterMaskIdLow = 0xFFFEU; /* Match the ID, IDE and RTR bits. */
    filter.FilterFIFOAssignment = fifo == CAN_RX_FIFO0 ? CAN_FILTER_FIFO0 : CAN_FILTER_FIFO1;
    filter.FilterActivation = ENABLE;
    filter.SlaveStartFilterBank = 14U;

    link->active = HAL_CAN_ConfigFilter(&BOOT_CAN_HANDLE, &filter) == HAL_OK;
}

void BootCan_Start(uint32_t request_id, uint32_t reply_id)
{
    configure_link(&local_link, request_id, reply_id, CAN_RX_FIFO0, 0U);
#ifdef BOOT_CAN_RELAY_TX_ID
    configure_link(&downstream_link, BOOT_CAN_RELAY_RX_ID, BOOT_CAN_RELAY_TX_ID, CAN_RX_FIFO1, 1U);
#endif
    if (HAL_CAN_Start(&BOOT_CAN_HANDLE) != HAL_OK || start_can_interrupts() != HAL_OK) {
        local_link.active = 0U;
#ifdef BOOT_CAN_RELAY_TX_ID
        downstream_link.active = 0U;
#endif
    }
}

static void discard_input(BootCanLink *link)
{
    CAN_RxHeaderTypeDef header;
    uint8_t ignored[CAN_FRAME_BYTES];
    unsigned i;
    link->expected = 0U;
    __HAL_CAN_CLEAR_FLAG(&BOOT_CAN_HANDLE, link->overrun_flag);
    for (i = 0U; i < CAN_RX_FIFO_DEPTH && HAL_CAN_GetRxFifoFillLevel(&BOOT_CAN_HANDLE, link->fifo) > 0U; ++i) {
        (void)HAL_CAN_GetRxMessage(&BOOT_CAN_HANDLE, link->fifo, &header, ignored);
    }
}

static uint8_t read_frame(BootCanLink *link, uint8_t data[CAN_FRAME_BYTES])
{
    CAN_RxHeaderTypeDef header;

    if (__HAL_CAN_GET_FLAG(&BOOT_CAN_HANDLE, link->overrun_flag)) {
        discard_input(link);
        return 0U;
    }
    if (HAL_CAN_GetRxFifoFillLevel(&BOOT_CAN_HANDLE, link->fifo) == 0U ||
        HAL_CAN_GetRxMessage(&BOOT_CAN_HANDLE, link->fifo, &header, data) != HAL_OK ||
        header.IDE != CAN_ID_EXT || header.RTR != CAN_RTR_DATA ||
        header.ExtId != link->rx_id || header.DLC > CAN_FRAME_BYTES) {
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

static HAL_StatusTypeDef send_frame(const BootCanLink *link, uint8_t data[CAN_FRAME_BYTES],
                                   uint8_t size, uint32_t timeout_ms)
{
    CAN_TxHeaderTypeDef header = {0};
    HAL_StatusTypeDef status;
    uint32_t mailbox;

    if (timeout_ms == 0U) {
        return HAL_TIMEOUT;
    }
    header.ExtId = link->tx_id;
    header.IDE = CAN_ID_EXT;
    header.RTR = CAN_RTR_DATA;
    header.DLC = size;

    /* A completion can arrive immediately after TXRQ. Arm its mailbox before
       the ISR can run and discard any notification left by a timed-out send. */
    (void)xTaskNotifyWait(0U, UINT32_MAX, 0, 0U);
    taskENTER_CRITICAL();
    status = HAL_CAN_AddTxMessage(&BOOT_CAN_HANDLE, &header, data, &mailbox);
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
    (void)HAL_CAN_AbortTxRequest(&BOOT_CAN_HANDLE, mailbox);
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
    HAL_NVIC_ClearPendingIRQ(BOOT_CAN_TIM6_IRQ);
    taskEXIT_CRITICAL();
    return HAL_TIMEOUT;
}

static uint16_t read_packet(BootCanLink *link, const uint8_t **packet, uint32_t flow_timeout_ms)
{
    uint8_t data[CAN_FRAME_BYTES];
    uint8_t size;
    uint8_t type;
    uint16_t count;

    if (link->active == 0U) {
        return 0U;
    }
    if (link->expected != 0U && HAL_GetTick() - link->last_rx >= CAN_SEGMENT_TIMEOUT) {
        link->expected = 0U;
    }
    size = read_frame(link, data);
    if (size == 0U) {
        return 0U;
    }
    type = data[0] & 0xF0U;
    if (type == CAN_TP_FIRST) {
        uint16_t length;
        uint8_t flow[CAN_FRAME_BYTES] = {CAN_TP_CONTINUE, 0U, CAN_RX_STMIN};

        link->expected = 0U;
        if (size != CAN_FRAME_BYTES) {
            return 0U;
        }
        length = (uint16_t)(((uint16_t)(data[0] & 0x0FU) << 8U) | data[1]);
        if (length <= CAN_FOLLOWING_BYTES) {
            return 0U;
        }
        if (length > sizeof(link->packet)) {
            flow[0] = CAN_TP_OVERFLOW;
            (void)send_frame(link, flow, 3U, flow_timeout_ms);
            return 0U;
        }
        if (send_frame(link, flow, 3U, flow_timeout_ms) == HAL_OK) {
            memcpy(link->packet, data + 2U, CAN_FIRST_BYTES);
            link->received = CAN_FIRST_BYTES;
            link->expected = length;
            link->next_sequence = 1U;
            link->last_rx = HAL_GetTick();
        }
        return 0U;
    }
    if (type == CAN_TP_SINGLE) {
        link->expected = 0U;
        count = data[0] & 0x0FU;
        if (count == 0U || count > size - 1U) {
            return 0U;
        }
        memcpy(link->packet, data + 1U, count);
        *packet = link->packet;
        return count;
    }
    if (type != CAN_TP_FOLLOWING || link->expected == 0U) {
        return 0U;
    }

    count = link->expected - link->received;
    if (count > CAN_FOLLOWING_BYTES) {
        count = CAN_FOLLOWING_BYTES;
    }
    if ((data[0] & 0x0FU) != link->next_sequence || size < count + 1U) {
        link->expected = 0U;
        return 0U;
    }
    memcpy(link->packet + link->received, data + 1U, count);
    link->received += count;
    link->next_sequence = (link->next_sequence + 1U) & 0x0FU;
    link->last_rx = HAL_GetTick();
    if (link->received != link->expected) {
        return 0U;
    }
    link->expected = 0U;
    *packet = link->packet;
    return link->received;
}

static HAL_StatusTypeDef wait_flow_control(BootCanLink *link, uint8_t *block_size, uint32_t *separation_ticks,
                                           uint32_t tx_start, uint32_t timeout_ms)
{
    uint32_t start = HAL_GetTick();
    uint8_t data[CAN_FRAME_BYTES];

    while (HAL_GetTick() - start < CAN_SEGMENT_TIMEOUT &&
           HAL_GetTick() - tx_start < timeout_ms) {
        if (read_frame(link, data) >= 3U) {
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

static HAL_StatusTypeDef send_packet(BootCanLink *link, const uint8_t *packet,
                                     uint16_t size, uint32_t timeout_ms)
{
    uint8_t data[CAN_FRAME_BYTES] = {0};
    uint16_t offset;
    uint8_t sequence = 1U;
    uint8_t remaining_in_block = 0U;
    uint32_t separation_ticks = 0U;
    uint32_t start = HAL_GetTick();
    HAL_StatusTypeDef status;

    if (link->active == 0U || size == 0U || size > CAN_PACKET_MAX) {
        return HAL_ERROR;
    }
    if (size <= CAN_FOLLOWING_BYTES) {
        data[0] = (uint8_t)size;
        memcpy(data + 1U, packet, size);
        return send_frame(link, data, (uint8_t)(size + 1U), timeout_ms);
    }
    data[0] = CAN_TP_FIRST | (uint8_t)(size >> 8U);
    data[1] = (uint8_t)size;
    memcpy(data + 2U, packet, CAN_FIRST_BYTES);
    status = send_frame(link, data, CAN_FRAME_BYTES, timeout_ms);
    if (status != HAL_OK) {
        return status;
    }

    for (offset = CAN_FIRST_BYTES; offset < size;) {
        uint16_t count = size - offset;
        if (remaining_in_block == 0U) {
            status = wait_flow_control(link, &remaining_in_block, &separation_ticks, start, timeout_ms);
            if (status != HAL_OK) {
                return status;
            }
            if (remaining_in_block == 0U) {
                /* All supported packets use fewer than 255 consecutive frames. */
                remaining_in_block = 255U;
            }
        }
        status = wait_separation(separation_ticks, remaining_time(start, timeout_ms));
        if (status != HAL_OK) {
            return status;
        }
        if (count > CAN_FOLLOWING_BYTES) {
            count = CAN_FOLLOWING_BYTES;
        }
        data[0] = CAN_TP_FOLLOWING | sequence;
        memcpy(data + 1U, packet + offset, count);
        status = send_frame(link, data, (uint8_t)(count + 1U), remaining_time(start, timeout_ms));
        if (status != HAL_OK) {
            return status;
        }
        --remaining_in_block;
        sequence = (sequence + 1U) & 0x0FU;
        offset += count;
    }
    return HAL_OK;
}

uint16_t BootCan_Read(const uint8_t **packet)
{
    return read_packet(&local_link, packet, CAN_SEGMENT_TIMEOUT);
}

HAL_StatusTypeDef BootCan_Reply(const uint8_t *packet, uint16_t size)
{
    if (size > OTA_ROUTE_REPLY_MAX) {
        return HAL_ERROR;
    }
    return send_packet(&local_link, packet, size, CAN_REPLY_TIMEOUT);
}

#ifdef BOOT_CAN_REQUESTER
HAL_StatusTypeDef BootCan_SendRequest(const uint8_t *packet, uint16_t size, uint32_t timeout_ms)
{
    if (local_link.active == 0U) {
        return HAL_ERROR;
    }
    /* A late reply from a timed-out exchange cannot satisfy a new request. */
    discard_input(&local_link);
    return send_packet(&local_link, packet, size, timeout_ms);
}
#endif

#ifdef BOOT_CAN_RELAY_TX_ID
HAL_StatusTypeDef BootCan_SendDownstream(const uint8_t *packet, uint16_t size, uint32_t timeout_ms)
{
    if (downstream_link.active == 0U) {
        return HAL_ERROR;
    }
    discard_input(&downstream_link);
    return send_packet(&downstream_link, packet, size, timeout_ms);
}

uint16_t BootCan_ReadDownstream(const uint8_t **packet, uint32_t timeout_ms)
{
    return read_packet(&downstream_link, packet, timeout_ms);
}
#endif
