/* Host-only test. The driver, CAN TX vector and routing decoder are production code. */
#include <string.h>
#include "can.h"
#include "pillar_can.h"
#include "pillar_ota.h"
#include "stm32f4xx_it.h"
#include "ota_route.h"
#include "ic2000_pillar_can.h"
#include "task.h"

static unsigned checks, error_line, now_us, tx_done, aborted, pace_count;
static unsigned tx_pending, tx_mode, tx_slot, timer_broken, expected_gap;
static uint32_t notifications, overflow, configured_irqs;
static CAN_TypeDef regs;
CAN_HandleTypeDef hcan1 = {&regs};
TIM_TypeDef timer;
TIM_HandleTypeDef htim14;

static uint8_t pending_rx[8], sent[8];
static uint32_t pending_id, pending_len, sent_len;
static unsigned resets, failed_last;
static uint8_t loopback[OTA_ROUTE_REPLY_MAX];
static uint16_t peer_target, peer_count;
static unsigned peer_frames;
static uint8_t peer_pci = 0x30, peer_stmin = 2, peer_bs;

#define CHECK(v) do { ++checks; if (!(v) && !error_line) error_line = __LINE__; } while (0)

uint32_t HAL_GetTick(void) { return now_us / 1000U; }
void osDelay(uint32_t ms) { now_us += 1000U * ms; }
uint32_t HAL_RCC_GetPCLK1Freq(void) { return 42000000U; }
void HAL_RCC_GetClockConfig(RCC_ClkInitTypeDef *c, uint32_t *latency)
{
    c->APB1CLKDivider = 4;
    *latency = 5;
}
void HAL_NVIC_SetPriority(uint32_t irq, uint32_t priority, uint32_t sub)
{
    CHECK((irq == 19 || irq == 54) && priority == 5 && sub == 0);
}
void HAL_NVIC_ClearPendingIRQ(uint32_t irq) { CHECK(irq == 19 || irq == 54); }
void HAL_NVIC_EnableIRQ(uint32_t irq) { configured_irqs |= (irq == 19 ? 1U : irq == 54 ? 2U : 0U); }
void HAL_CAN_IRQHandler(CAN_HandleTypeDef *h)
{
    /* Model W1C after the custom TX handler has captured TXOK and written RQCP. */
    CHECK(h == &hcan1 && !(regs.TSR & 0x020202U));
    regs.TSR = 0;
}
void HAL_TIM_IRQHandler(TIM_HandleTypeDef *h) { CHECK(h == &htim14); }
HAL_StatusTypeDef HAL_CAN_ConfigFilter(CAN_HandleTypeDef *h, CAN_FilterTypeDef *f)
{
    CHECK(h == &hcan1 && f->FilterBank == 0 && f->FilterFIFOAssignment == 0);
    CHECK((f->FilterIdHigh << 16 | f->FilterIdLow) == ((IC2000_PILLAR_REQUEST_ID << 3) | CAN_ID_EXT));
    CHECK(f->FilterMaskIdHigh == 0xFFFF && f->FilterMaskIdLow == 0xFFFE);
    CHECK(f->FilterMode == CAN_FILTERMODE_IDMASK && f->FilterScale == CAN_FILTERSCALE_32BIT);
    CHECK(f->FilterActivation == ENABLE && f->SlaveStartFilterBank == 14);
    return HAL_OK;
}
HAL_StatusTypeDef HAL_CAN_Start(CAN_HandleTypeDef *h) { CHECK(h == &hcan1); return HAL_OK; }
HAL_StatusTypeDef HAL_CAN_ActivateNotification(CAN_HandleTypeDef *h, uint32_t flags)
{
    CHECK(h == &hcan1 && flags == CAN_IT_TX_MAILBOX_EMPTY);
    return HAL_OK;
}

static void receive(uint32_t id, const uint8_t *data, unsigned len)
{
    CHECK(!pending_len && len <= 8 && len > 0);
    pending_len = len;
    pending_id = id;
    memcpy(pending_rx, data, len);
}
uint8_t GetFlag(uint32_t f) { CHECK(f == CAN_FLAG_FOV0); return (uint8_t)overflow; }
void ClearFlag(uint32_t f) { CHECK(f == CAN_FLAG_FOV0); overflow = 0; }
uint32_t HAL_CAN_GetRxFifoFillLevel(CAN_HandleTypeDef *h, uint32_t fifo)
{
    CHECK(h == &hcan1 && fifo == 0);
    return pending_len ? 1U : 0U;
}
HAL_StatusTypeDef HAL_CAN_GetRxMessage(CAN_HandleTypeDef *h, uint32_t fifo, CAN_RxHeaderTypeDef *hdr, uint8_t *data)
{
    CHECK(h == &hcan1 && fifo == 0 && pending_len);
    hdr->IDE = CAN_ID_EXT;
    hdr->ExtId = pending_id;
    hdr->RTR = CAN_RTR_DATA;
    hdr->DLC = pending_len;
    memcpy(data, pending_rx, pending_len);
    pending_len = 0;
    return HAL_OK;
}
static void inject_fc(void)
{
    uint8_t fc[3] = {peer_pci, peer_bs, peer_stmin};
    if (peer_pci) receive(IC2000_PILLAR_REQUEST_ID, fc, 3);
}
HAL_StatusTypeDef HAL_CAN_AddTxMessage(CAN_HandleTypeDef *h, CAN_TxHeaderTypeDef *hdr, uint8_t *bytes, uint32_t *mb)
{
    CHECK(!tx_pending && h == &hcan1 && hdr->ExtId == IC2000_PILLAR_REPLY_ID);
    CHECK(hdr->IDE == CAN_ID_EXT && hdr->RTR == CAN_RTR_DATA && hdr->DLC <= 8);
    tx_slot = (tx_slot + 1U) % 3U;
    *mb = 1U << tx_slot;
    tx_pending = 1;
    sent_len = hdr->DLC;
    memcpy(sent, bytes, sent_len);
    if (tx_mode) return HAL_OK;
    if ((bytes[0] & 0xF0U) == 0x10U) {
        peer_target = (uint16_t)(((bytes[0] & 15U) << 8) | bytes[1]);
        CHECK(sent_len == 8 && peer_target <= sizeof(loopback));
        memcpy(loopback, bytes + 2, 6);
        peer_count = 6;
        peer_frames = 0;
        inject_fc();
    } else if ((bytes[0] & 0xF0U) == 0x20U) {
        ++peer_frames;
        CHECK((bytes[0] & 15U) == (peer_frames & 15U));
        CHECK(peer_count + sent_len - 1 <= peer_target);
        memcpy(loopback + peer_count, bytes + 1, sent_len - 1);
        peer_count += (uint16_t)(sent_len - 1U);
        if (peer_bs && peer_frames % peer_bs == 0 && peer_count < peer_target) inject_fc();
    }
    return HAL_OK;
}
HAL_StatusTypeDef HAL_CAN_AbortTxRequest(CAN_HandleTypeDef *h, uint32_t mailbox)
{
    CHECK(h == &hcan1 && tx_pending && mailbox == (1U << tx_slot));
    ++aborted;
    tx_pending = 0;
    return HAL_OK;
}
TaskHandle_t xTaskGetCurrentTaskHandle(void) { return &regs; }
BaseType_t xTaskNotifyFromISR(TaskHandle_t who, uint32_t value, eNotifyAction action, BaseType_t *wake)
{
    CHECK(who == &regs && action == eSetBits);
    notifications |= value;
    *wake = pdTRUE;
    return pdTRUE;
}
BaseType_t xTaskNotifyWait(uint32_t entry, uint32_t clear, uint32_t *events, TickType_t ticks)
{
    BaseType_t ready;
    notifications &= ~entry;
    if (ticks && !notifications) {
        if (tx_pending && tx_mode != 1 && !(failed_last && peer_target && peer_count == peer_target && sent[0] >= 0x20 && sent[0] < 0x30)) {
            uint32_t bit = 1U << (tx_slot * 8U);
            /* Completion of an unrelated mailbox must not wake the sender. */
            regs.TSR = 3U << (((tx_slot + 1U) % 3U) * 8U);
            CAN1_TX_IRQHandler();
            CHECK(!notifications);
            regs.TSR = bit | (tx_mode == 2 ? 0U : bit << 1);
            CAN1_TX_IRQHandler();
            CHECK(notifications == 1U);
            tx_pending = 0;
            ++tx_done;
            now_us += 280;
        } else if ((timer.CR1 & TIM_CR1_CEN) && !timer_broken) {
            uint32_t gap = (timer.ARR + 1U) * 2U;
            CHECK(gap == expected_gap && (timer.CR1 & TIM_CR1_OPM));
            ++pace_count;
            now_us += gap;
            timer.CR1 &= ~TIM_CR1_CEN;
            timer.SR = TIM_SR_UIF;
            TIM6_DAC_IRQHandler();
            CHECK(notifications == 2U && timer.DIER == 0 && timer.SR == 0);
        } else {
            now_us += ticks * 1000U;
        }
    }
    ready = notifications ? pdTRUE : pdFALSE;
    if (events) *events = notifications;
    notifications &= ~clear;
    return ready;
}

uint16_t test_flash_kib = 1024;
uint32_t HAL_GetDEVID(void) { return 0x413; }
uint32_t HAL_GetUIDw0(void) { return 0x04030201U; }
uint32_t HAL_GetUIDw1(void) { return 0x08070605U; }
uint32_t HAL_GetUIDw2(void) { return 0x0C0B0A09U; }
void Error_Handler(void) { CHECK(0); }
void NVIC_SystemReset(void) {
    CHECK(!tx_pending && peer_count == peer_target && peer_count == 34);
    ++resets;
}

static void feed(uint32_t id, const uint8_t *bytes, unsigned length)
{
    receive(id,bytes,length);
    PillarOta_Poll();
}

/* Simulate the F429: 6 bytes in the first frame, 7 per consecutive frame. */
static unsigned request(const uint8_t *raw, unsigned n)
{
    unsigned i, seq = 1;
    uint8_t data[8] = {0x10, (uint8_t)n};
    CHECK(n >= 8 && n <= 63);
    peer_count = peer_target = 0;
    memcpy(data + 2,raw,6);
    feed(IC2000_PILLAR_REQUEST_ID,data,8);
    CHECK(sent_len == 3 && sent[0] == 0x30 && sent[1] == 0 && sent[2] == 2);
    for (i = 6; i < n; i += 7) {
        unsigned len = n - i > 7 ? 7 : n - i;
        data[0] = (uint8_t)(0x20 | seq++);
        memcpy(data + 1,raw + i,len);
        now_us += 2000;
        feed(IC2000_PILLAR_REQUEST_ID,data,len + 1);
    }
    return peer_count;
}

#ifndef PILLAR_INTEROP
static void append_crc(uint8_t *frame, unsigned n)
{
    unsigned i, bit;
    uint16_t crc = 0xFFFF;
    for (i = 2; i < n - 2; ++i) {
        crc ^= (uint16_t)frame[i] << 8;
        for (bit = 0; bit < 8; ++bit)
            crc = (uint16_t)((crc << 1) ^ (crc & 0x8000 ? 0x1021 : 0));
    }
    frame[n - 2] = (uint8_t)crc;
    frame[n - 1] = (uint8_t)(crc >> 8);
}

static unsigned make_request(uint8_t *raw, uint8_t cmd, uint8_t node, uint8_t uid0)
{
    static const char hex[] = "0123456789ABCDEF";
    uint8_t inner[25] = {0xA5,0x5A,1,0,0xB7,0,0,5,0,IC2000_PILLAR_NODE_ID,0,1,2,3,4,5,6,7,8,9,10,11,12};
    unsigned i, n = cmd == 0x17 ? 25 : 9, size = 13 + 2*n;
    inner[3] = cmd;
    inner[5] = (uint8_t)(n-9);
    inner[11] = uid0;
    append_crc(inner,n);
    memcpy(raw,inner,7);
    raw[3] = 0x18;
    raw[5] = (uint8_t)(size-9);
    raw[7] = 5; raw[8] = 0; raw[9] = node; raw[10] = 0;
    for(i=0; i<n; ++i) {
        raw[11+2*i]=(uint8_t)hex[inner[i]>>4];
        raw[12+2*i]=(uint8_t)hex[inner[i]&15];
    }
    append_crc(raw,size);
    return size;
}

static unsigned run_checks(void)
{
    uint8_t raw[64], ff[8] = {0x10, 63}, cf[8] = {0x21};
    uint8_t node = IC2000_PILLAR_NODE_ID;
    OtaRouteAddress address = {5, IC2000_PILLAR_NODE_ID};
    unsigned n, before;
    CHECK(PillarOta_Init());
    CHECK(configured_irqs == 3 && timer.PSC == 167);
    expected_gap = 2000;
    n = make_request(raw,0x16,node,1);
    CHECK(request(raw,n)==88 && peer_frames==12 && pace_count==12);
    CHECK(OtaRoute_CheckReply(loopback,88,address,0xB7,0x96));
    CHECK(loopback[26]=='0' && loopback[27]=='7' && loopback[28]=='0' && loopback[29]=='4');
    CHECK(loopback[30]=='0' && loopback[31]=='2'); /* APP mode */
    peer_bs = 4; peer_stmin = 0xF3; expected_gap = 300;
    CHECK(request(raw,n)==88 && OtaRoute_CheckReply(loopback,88,address,0xB7,0x96));
    peer_bs = 0; peer_stmin = 2; expected_gap = 2000;

    n = make_request(raw,0x03,node,1);
    CHECK(!request(raw,n)); /* No Boot identity while in APP. */
    n = make_request(raw,0x17,(uint8_t)(node^1),1);
    CHECK(!request(raw,n));
    n = make_request(raw,0x17,node,0xFF);
    CHECK(request(raw,n)==34 && OtaRoute_CheckReply(loopback,34,address,0xB7,0x97));
    CHECK(loopback[26]=='0' && loopback[27]=='1');
    n = make_request(raw,0x17,node,1);
    raw[n-1] ^= 1;
    CHECK(!request(raw,n));
    raw[13] ^= 1;
    append_crc(raw,n);
    CHECK(!request(raw,n));
    n = make_request(raw,0x17,node,1);
    raw[7] = 1; append_crc(raw,n);
    CHECK(!request(raw,n));
    n = make_request(raw,0x17,node,1);
    test_flash_kib = 512;
    CHECK(PillarOta_Init() && request(raw,n)==34 && loopback[27]=='2');
    test_flash_kib = 1024;
    CHECK(PillarOta_Init());
    before = tx_done;
    feed(IC2000_PILLAR_REQUEST_ID ^ 256U,ff,8);
    CHECK(tx_done == before);
    ff[1] = 64;
    feed(IC2000_PILLAR_REQUEST_ID,ff,8);
    CHECK(sent[0]==0x32);
    ff[1] = 63;
    overflow = 1;
    feed(IC2000_PILLAR_REQUEST_ID,ff,8);
    CHECK(!overflow && !pending_len);
    feed(IC2000_PILLAR_REQUEST_ID,ff,8);
    cf[0]=0x22;
    feed(IC2000_PILLAR_REQUEST_ID,cf,8);
    cf[0]=0x21;
    feed(IC2000_PILLAR_REQUEST_ID,ff,8);
    now_us += 251000;
    feed(IC2000_PILLAR_REQUEST_ID,cf,8);
    CHECK(!resets);
    /* A valid request still cannot cause a reset after a failed final TX. */
    failed_last = 1;
    request(raw,n);
    CHECK(!resets && aborted==1);
    failed_last = 0;
    timer_broken=1;
    request(raw,n);
    CHECK(!resets && !timer.DIER && !(timer.CR1 & TIM_CR1_CEN));
    timer_broken=0;
    peer_pci=0x32;
    request(raw,n);
    CHECK(!resets);
    peer_pci=0;
    request(raw,n);
    CHECK(!resets);
    peer_pci=0x30;
    CHECK(request(raw,n)==34 && resets==1 && loopback[27]=='0');
    CHECK(OtaRoute_CheckReply(loopback,34,address,0xB7,0x97));
    return error_line;
}

#ifdef PILLAR_TEST_DLL
__declspec(dllexport) unsigned run(void) { return run_checks(); }
__declspec(dllexport) unsigned count(void) { return checks; }
#else
#include <stdio.h>
int main(void)
{
    unsigned failed = run_checks();
    printf("%u checks, first failed line (0 = pass): %u\n",checks,failed);
    return failed ? 1 : 0;
}
#endif
#endif
