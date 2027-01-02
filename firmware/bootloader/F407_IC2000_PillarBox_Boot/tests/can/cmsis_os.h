#ifndef PILLAR_TEST_OS_H
#define PILLAR_TEST_OS_H
/* In this fixture every call to BootCan_Read supplies a complete packet.
 * If the input script runs out, stop the task so that the test can fail. */
#define osDelay(ms) do { (void)(ms); return; } while (0)
#endif
