#ifndef NL_ACQUISITION_H
#define NL_ACQUISITION_H

#include <stdint.h>
#include "ecat_diagnostics.h"

#ifdef _WIN32
#ifdef NL_ACQUISITION_EXPORTS
#define NL_API __declspec(dllexport)
#else
#define NL_API __declspec(dllimport)
#endif
#else
#define NL_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

enum {
    NL_ACQUISITION_STOPPED = 0,
    NL_ACQUISITION_RUNNING = 1,
    NL_ACQUISITION_ERROR = 2,
    NL_ACQUISITION_DIAGNOSTIC = 3 /* Actual EtherCAT states are in diagnostics. */
};

typedef struct nl_acquisition nl_acquisition_t;

typedef struct {
    int32_t state;
    int32_t driver_error;
    int32_t vendor_error;
    uint32_t main_cycle_us;
    uint32_t enc4a_ready_mask;
    uint32_t ft6a_ready_mask;
    uint64_t timestamp_ns;
    uint64_t ft6a_sample_count;
    uint64_t ft6a_dropped_samples;
    uint32_t ft6a_cycle_counter;
    double fx;
    double fy;
    double fz;
    double tx;
    double ty;
    double tz;
} nl_acquisition_snapshot_t;

/* All fields are four bytes; shared with the WPF interop declaration. */
typedef struct {
    int32_t vendor_error;
    int32_t rollback_status;
    int32_t rollback_vendor_error;
    uint32_t write_attempted;
    uint32_t changed;
    uint32_t readback_valid;
    float sensitivity;
    float range;
    float previous_sensitivity;
    float previous_range;
} nl_ft6a_config_result_t;

/* Read-only full channel configuration; existing scalar configuration ABI is unchanged. */
typedef struct {
    uint32_t mode;
    float sensitivity, range;
    float matrix[6];
    int32_t vendor_error;
} nl_ft6a_calibration_input_t;
NL_API int32_t nl_acquisition_read_calibration_input(nl_acquisition_t *context,
    uint32_t channel, nl_ft6a_calibration_input_t *result);

/* All fields are 32 bits; unknown counters/flags use UINT32_MAX. */
typedef struct {
    uint32_t attempted, saved, counter_before, counter_after;
    uint32_t load_factory_default, save_error, initialization_error;
    int32_t vendor_error, resume_status;
} nl_eeprom_result_t;
/* Explicit whole-card save, never called by startup or scalar configuration. */
NL_API int32_t nl_acquisition_save_eeprom(nl_acquisition_t *context, nl_eeprom_result_t *result);

NL_API nl_acquisition_t *nl_acquisition_create(void);
NL_API int32_t nl_acquisition_prepare(nl_acquisition_t *context, uint32_t board_alias, uint32_t channel, const char *eni_path_utf8);
NL_API int32_t nl_acquisition_get_diagnostics(nl_acquisition_t *context, nl_ecat_diagnostics_t *diagnostics);
NL_API int32_t nl_acquisition_enter_op(nl_acquisition_t *context);
NL_API int32_t nl_acquisition_request_preop(nl_acquisition_t *context);
NL_API int32_t nl_acquisition_open(nl_acquisition_t *context,
                                   uint32_t board_alias,
                                   uint32_t channel,
                                   const char *eni_path_utf8);
/* Apply selected saved channels in Pre-OP and verify before enabling PDO.
 * Arrays contain six REAL values indexed by channel; unselected entries ignored. */
NL_API int32_t nl_acquisition_open_configured(nl_acquisition_t *context,
    uint32_t board_alias, uint32_t channel, const char *eni_path_utf8,
    uint32_t channel_mask, const float *sensitivity, const float *range);
NL_API int32_t nl_acquisition_poll(nl_acquisition_t *context,
                                   uint32_t timeout_ms);
NL_API int32_t nl_acquisition_get_snapshot(
    const nl_acquisition_t *context, nl_acquisition_snapshot_t *snapshot);
/* Read current structural-sensor parameters on the acquisition owner thread. */
NL_API int32_t nl_acquisition_read_ft6a(nl_acquisition_t *context,
    uint32_t channel, nl_ft6a_config_result_t *result);
/* PREOP only. Keep existing sensitivity, range and matrix. */
NL_API int32_t nl_acquisition_set_ft6a_structural(nl_acquisition_t *context,
    uint32_t channel);
/* Run on the acquisition owner thread. Does not save EEPROM or clear zero. */
NL_API int32_t nl_acquisition_configure_ft6a(nl_acquisition_t *context,
    uint32_t channel, float sensitivity, float range,
    nl_ft6a_config_result_t *result);
NL_API void nl_acquisition_close(nl_acquisition_t *context);
NL_API void nl_acquisition_destroy(nl_acquisition_t *context);

#ifdef __cplusplus
}
#endif

#endif
