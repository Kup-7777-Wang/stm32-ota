#include "ic1000_main_ota.h"
#include "cmsis_os.h"
#include "main.h"
#include "ota_app.h"
#include "usart.h"

#define HEARTBEAT_INTERVAL_MS 500U
#define UART_REPLY_MARGIN_MS 20U
#define RX_QUEUE_SIZE 64U

typedef struct {
    uint32_t tick;
    uint8_t byte;
} ReceivedByte;

static OtaAppIdentity identity = {
    .chip = 0x0107U,
    .version_major = IC1000_MAIN_APP_VERSION_MAJOR,
    .version_minor = IC1000_MAIN_APP_VERSION_MINOR,
    .version_patch = IC1000_MAIN_APP_VERSION_PATCH,
    .instrument = 0x0003U,
    .role = 0x0004U,
    .node = 107U,
    .board = 9U
};
static OtaApp parser;
static OtaAppReply reply;
static ReceivedByte queue[RX_QUEUE_SIZE];
static volatile uint8_t head;
static volatile uint8_t tail;
static volatile bool rx_lost;
static uint8_t rx_byte;
static uint32_t last_blink;

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* This APP has no process-control or downstream jobs yet. */
    return true;
}

static void arm_receive(void)
{
    if (HAL_UART_Receive_IT(&huart1, &rx_byte, 1U) != HAL_OK) {
        rx_lost = true;
    }
}

void HAL_UART_RxCpltCallback(UART_HandleTypeDef *uart)
{
    uint8_t next;

    if (uart != &huart1 || uart->ErrorCode != HAL_UART_ERROR_NONE) {
        return;
    }
    if (!rx_lost) {
        next = (uint8_t)((head + 1U) % RX_QUEUE_SIZE);
        if (next != tail) {
            queue[head].byte = rx_byte;
            queue[head].tick = HAL_GetTick();
            head = next;
        } else {
            rx_lost = true;
        }
    }
    arm_receive();
}

void HAL_UART_ErrorCallback(UART_HandleTypeDef *uart)
{
    if (uart == &huart1) {
        rx_lost = true;
        if (uart->RxState == HAL_UART_STATE_READY) {
            __HAL_UART_CLEAR_OREFLAG(uart);
            arm_receive();
        }
    }
}

static bool receive_byte(ReceivedByte *received)
{
    uint32_t irq_mask = __get_PRIMASK();
    bool available = false;

    __disable_irq();
    if (rx_lost) {
        tail = head;
        parser.received = 0U;
        rx_lost = false;
    } else if (tail != head) {
        *received = queue[tail];
        tail = (uint8_t)((tail + 1U) % RX_QUEUE_SIZE);
        available = true;
    }
    __set_PRIMASK(irq_mask);
    return available;
}

void IC1000_MainOtaInit(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t index;

    identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        identity.uid[index] = uid[index];
    }
    OtaApp_Init(&parser, &identity, can_enter_bootloader, NULL);
    last_blink = HAL_GetTick();
    __HAL_UART_CLEAR_OREFLAG(&huart1);
    arm_receive();
}

void IC1000_MainOtaPoll(void)
{
    uint32_t now = HAL_GetTick();
    ReceivedByte received;

    if (now - last_blink >= HEARTBEAT_INTERVAL_MS) {
        last_blink = now;
        HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    }
    if (!receive_byte(&received)) {
        osDelay(1U);
        return;
    }
    if (OtaApp_ReceiveByte(&parser, received.byte, received.tick, &reply)) {
        uint32_t baud = huart1.Init.BaudRate;
        uint32_t timeout = UART_REPLY_MARGIN_MS + (reply.length * 10000U + baud - 1U) / baud;

        /* HAL_UART_Transmit waits for TC before the APP requests a reset. */
        if (HAL_UART_Transmit(&huart1, reply.bytes, (uint16_t)reply.length, timeout) == HAL_OK &&
            reply.reset_after_tx) {
            NVIC_SystemReset();
        }
    }
}
