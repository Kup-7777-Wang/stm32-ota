#include "pillar_ota.h"
#include "pillar_can.h"
#include "ic2000_pillar_can.h"
#include "ota_app_poll.h"
#include "main.h"
#include "cmsis_os.h"
#include <string.h>

static OtaApp parser;
static OtaAppIdentity identity = {
    .chip = 0x0407U,
    .version_major = PILLAR_APP_VERSION_MAJOR,
    .version_minor = PILLAR_APP_VERSION_MINOR,
    .version_patch = PILLAR_APP_VERSION_PATCH,
    .instrument = 1U,   /* IC2000 */
    .role = 2U,         /* F407 controller */
    .node = IC2000_PILLAR_NODE_ID,
    .board = PILLAR_APP_BOARD
};

static bool can_enter_bootloader(void *context)
{
    (void)context;
    /* This commissioning APP has no heater or process-control tasks.
     * When adding them require a safe, idle state here. false returns BUSY. */
    return identity.flash_kib == 1024U && HAL_GetDEVID() == 0x413U;
}

bool PillarOta_Init(void)
{
    uint32_t uid[3];
    uid[0] = HAL_GetUIDw0();
    uid[1] = HAL_GetUIDw1();
    uid[2] = HAL_GetUIDw2();
    memcpy(identity.uid, uid, sizeof(identity.uid));
    identity.flash_kib = *(const volatile uint16_t *)(uintptr_t)FLASHSIZE_BASE;
    OtaApp_Init(&parser, &identity, can_enter_bootloader, NULL);
    return PillarCan_Start();
}

void PillarOta_Poll(void)
{
    const uint8_t *packet;
    OtaAppPollResult result;
    uint16_t size = PillarCan_Read(&packet);
    if (!size) {
        return;
    }
    /* Each ISO-TP packet must contain exactly one addressed request. Raw
     * frames, other nodes, corrupt frames and Boot commands are ignored. */
    if (OtaApp_PollBuffer(&parser, packet, size, OTA_APP_POLL_ADDRESSED, true, &result)
            != OTA_APP_POLL_CONSUMED ||
        result.consumed != size || !result.reply_length) {
        return;
    }
    if (PillarCan_Reply(result.reply, (uint16_t)result.reply_length) && result.reset_after_tx) {
        /* No RUN_APP mailbox: a regular reset opens the existing 5 s Boot
         * window. The gateway must identify this same node to hold it. */
        NVIC_SystemReset();
    }
}

void PillarOta_Run(void)
{
    if (!PillarOta_Init()) {
        Error_Handler();
        return;
    }
    for (;;) {
        PillarOta_Poll();
        osDelay(1U);
    }
}
