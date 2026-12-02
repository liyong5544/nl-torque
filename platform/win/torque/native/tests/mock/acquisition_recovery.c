/* Fault injection only: this library never loads a vendor SDK or opens hardware. */
#include <stdatomic.h>
#include <stdlib.h>
#include <string.h>
#include "nl_acquisition.h"
#ifdef _WIN32
#include <windows.h>
#define POLL_WAIT() Sleep(10)
#else
#include <unistd.h>
#define POLL_WAIT() usleep(10000)
#endif

struct nl_acquisition { nl_acquisition_snapshot_t snapshot; };
static atomic_int failures, mode, opens, active, overlap;
static atomic_int config_calls, config_hold, native_calls;

NL_API void mock_reset(int open_failures)
{
    atomic_store(&failures, open_failures);
    atomic_store(&mode, 0);
    atomic_store(&opens, 0);
    atomic_store(&overlap, 0);
    atomic_store(&config_calls, 0);
    atomic_store(&config_hold, 0);
}
NL_API void mock_mode(int value) { atomic_store(&mode, value); }
NL_API int mock_opens(void) { return atomic_load(&opens); }
NL_API int mock_active(void) { return atomic_load(&active); }
NL_API int mock_overlap(void) { return atomic_load(&overlap); }
NL_API int mock_config_calls(void) { return atomic_load(&config_calls); }
NL_API void mock_config_hold(int value) { atomic_store(&config_hold, value); }

int32_t nl_acquisition_configure_ft6a(nl_acquisition_t *context,
    uint32_t channel, float sensitivity, float range, nl_ft6a_config_result_t *result)
{
    int fault;
    (void)context;
    if (atomic_fetch_add(&native_calls, 1) != 0) atomic_store(&overlap, 1);
    atomic_fetch_add(&config_calls, 1);
    while (atomic_load(&config_hold)) POLL_WAIT();
    fault = atomic_load(&mode);
    memset(result, 0, sizeof(*result));
    result->write_attempted = 1;
    result->changed = 1;
    result->readback_valid = 1;
    result->sensitivity = sensitivity;
    result->range = range;
    result->previous_sensitivity = 1;
    result->previous_range = 10;
    if (fault == 7 || fault == 8) {
        result->vendor_error = 32794;
        result->rollback_status = fault == 8 ? -2 : 0;
        result->rollback_vendor_error = fault == 8 ? 32794 : 0;
    }
    atomic_fetch_sub(&native_calls, 1);
    return channel >= 6 ? -1 : fault == 7 || fault == 8 ? -2 : 0;
}

nl_acquisition_t *nl_acquisition_create(void)
{
    if (atomic_fetch_add(&active, 1) != 0) atomic_store(&overlap, 1);
    return calloc(1, sizeof(nl_acquisition_t));
}
int32_t nl_acquisition_open(nl_acquisition_t *context, uint32_t board,
                            uint32_t channel, const char *eni)
{
    (void)board; (void)channel; (void)eni;
    atomic_fetch_add(&opens, 1);
    if (atomic_load(&mode) == 5 || atomic_fetch_sub(&failures, 1) > 0) {
        context->snapshot.driver_error = -2;
        context->snapshot.vendor_error = atomic_load(&mode) == 5 ? 32773 : 32829;
        return -2;
    }
    context->snapshot.state = 1;
    context->snapshot.main_cycle_us = 1000;
    context->snapshot.ft6a_ready_mask = 63;
    return 0;
}
int32_t nl_acquisition_poll(nl_acquisition_t *context, uint32_t timeout)
{
    int value = atomic_load(&mode);
    (void)timeout;
    if (atomic_fetch_add(&native_calls, 1) != 0) atomic_store(&overlap, 1);
    POLL_WAIT();
    atomic_fetch_sub(&native_calls, 1);
    if (value == 1) return 0; /* OP but no first PDO yet. */
    if (value >= 2 && value <= 4) {
        atomic_store(&mode, 0);
        context->snapshot.state = 2;
        context->snapshot.driver_error = value == 2 ? -9 : value == 3 ? -10 : -2;
        context->snapshot.vendor_error = value == 4 ? 80014 : 0;
        return context->snapshot.driver_error;
    }
    context->snapshot.timestamp_ns += 1000000;
    context->snapshot.ft6a_sample_count++;
    return 0;
}
int32_t nl_acquisition_get_snapshot(const nl_acquisition_t *context,
                                    nl_acquisition_snapshot_t *snapshot)
{
    *snapshot = context->snapshot;
    return 0;
}
void nl_acquisition_close(nl_acquisition_t *context) { memset(&context->snapshot, 0, sizeof(context->snapshot)); }
void nl_acquisition_destroy(nl_acquisition_t *context)
{
    free(context);
    atomic_fetch_sub(&active, 1);
}
