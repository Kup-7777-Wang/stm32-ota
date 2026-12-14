#include "ic1000_ota.h"
#include "main.h"
#include "ota_app.h"
#include "usart.h"

#define HEARTBEAT_INTERVAL_MS 500U
#define UART_TIMEOUT_MS 20U

static OtaAppIdentity identity;
static OtaApp app;
static OtaAppReply reply;
static uint32_t last_blink;

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* Integrate the pump's idle/safe-state check here when its control logic is present. */
    return true;
}

void IC1000_OtaInit(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t index;

    identity.chip = 0x0103U;
    identity.version_major = IC1000_APP_VERSION_MAJOR;
    identity.version_minor = IC1000_APP_VERSION_MINOR;
    identity.version_patch = IC1000_APP_VERSION_PATCH;
    identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    identity.instrument = 0x7FFFU;
    identity.role = 3U;
    identity.node = 103U;
    identity.board = 16U;
    for (index = 0U; index < OTA_APP_UID_SIZE; ++index) {
        identity.uid[index] = uid[index];
    }
    OtaApp_Init(&app, &identity, can_enter_bootloader, NULL);
    last_blink = HAL_GetTick();
}

void IC1000_OtaPoll(void)
{
    uint8_t byte;
    HAL_StatusTypeDef received = HAL_UART_Receive(&huart4, &byte, 1U, UART_TIMEOUT_MS);
    uint32_t now_ms = HAL_GetTick();

    if (now_ms - last_blink >= HEARTBEAT_INTERVAL_MS) {
        last_blink = now_ms;
        HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    }
    if (received == HAL_OK && OtaApp_ReceiveByte(&app, byte, now_ms, &reply) &&
        HAL_UART_Transmit(&huart4, reply.bytes, (uint16_t)reply.length, UART_TIMEOUT_MS) == HAL_OK &&
        reply.reset_after_tx) {
        NVIC_SystemReset();
    }
}
