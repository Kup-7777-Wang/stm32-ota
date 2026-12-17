#include "ic1000_eg_ota.h"
#include "boot_board_identity.h"
#include "boot_serial.h"
#include "cmsis_os.h"
#include "main.h"
#include "ota_app.h"
#include "ota_route.h"

#define APP_LED_TOGGLE_MS 500U

static OtaAppIdentity identity = {
    .chip = BOOT_TARGET_CHIP,
    .version_major = IC1000_EG_APP_VERSION_MAJOR,
    .version_minor = IC1000_EG_APP_VERSION_MINOR,
    .version_patch = IC1000_EG_APP_VERSION_PATCH,
    .instrument = BOOT_BOARD_INSTRUMENT,
    .role = BOOT_BOARD_ROLE,
    .node = BOOT_BOARD_NODE_ID,
    .board = BOOT_BOARD_TYPE
};
static OtaApp parsers[BOOT_SERIAL_COUNT];
static OtaAppReply reply;
static OtaRouteReceiver route_rx;
static uint8_t inner_request[OTA_APP_MAX_REQUEST_SIZE];
static uint8_t route_reply[OTA_ROUTE_REPLY_MAX];
static uint32_t last_blink;

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* This bench APP has no process outputs. Check EG idle state here when adding its controls. */
    return true;
}

static uint16_t receive_addressed(BootSerialLink link, uint8_t byte, uint32_t tick)
{
    uint16_t size = OtaRoute_ReceiveByte(&route_rx, byte);
    uint16_t index;

    if (size == 0U) {
        return 0U;
    }

    size = OtaRoute_UnwrapRequest(route_rx.bytes, size, identity.board, identity.node,
                                 inner_request, sizeof(inner_request));
    for (index = 0U; index < size; ++index) {
        if (OtaApp_ReceiveByte(&parsers[link], inner_request[index], tick, &reply)) {
            return OtaRoute_WrapReply(identity.board, identity.node, inner_request[4], OTA_ROUTE_OK,
                                      reply.bytes, (uint16_t)reply.length, route_reply);
        }
    }
    return 0U;
}

void IC1000_EgOtaInit(void)
{
    const volatile uint8_t *uid = (const volatile uint8_t *)UID_BASE;
    size_t index;
    BootSerialLink link;

    identity.flash_kib = *(const volatile uint16_t *)FLASHSIZE_BASE;
    for (index = 0U; index < sizeof(identity.uid); ++index) {
        identity.uid[index] = uid[index];
    }
    for (link = 0U; link < BOOT_SERIAL_COUNT; ++link) {
        OtaApp_Init(&parsers[link], &identity, can_enter_bootloader, NULL);
    }
    last_blink = HAL_GetTick();
    BootSerial_Start();
}

void IC1000_EgOtaPoll(void)
{
    BootSerialLink link;
    bool had_input = false;
    uint32_t now = HAL_GetTick();

    if (now - last_blink >= APP_LED_TOGGLE_MS) {
        last_blink = now;
        HAL_GPIO_TogglePin(LED_GPIO_Port, LED_Pin);
    }

    for (link = 0U; link < BOOT_SERIAL_COUNT; ++link) {
        uint8_t byte;
        uint16_t length = 0U;
        const uint8_t *response = reply.bytes;
        BootSerialReadResult result = BootSerial_Read(link, &byte);

        if (result == BOOT_SERIAL_EMPTY) {
            continue;
        }
        had_input = true;
        if (result != BOOT_SERIAL_BYTE) {
            parsers[link].received = 0U;
            if (link == BOOT_SERIAL_ROUTE_LINK) {
                route_rx.count = 0U;
            }
        }
        if (result == BOOT_SERIAL_RX_LOST) {
            continue;
        }

        if (link == BOOT_SERIAL_ROUTE_LINK) {
            length = receive_addressed(link, byte, now);
            response = route_reply;
        } else if (OtaApp_ReceiveByte(&parsers[link], byte, now, &reply)) {
            length = (uint16_t)reply.length;
        }
        if (length != 0U && BootSerial_Reply(link, response, length) == HAL_OK && reply.reset_after_tx) {
            NVIC_SystemReset();
        }
    }

    if (!had_input) {
        osDelay(1U);
    }
}
