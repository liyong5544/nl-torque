#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "nl_acquisition.h"
#include "zlg_ecat_master.h"

struct nl_acquisition {
    zlg_ecat_master_t master;
    nl_acquisition_snapshot_t snapshot;
    nl_ecat_diagnostics_t diagnostics;
    uint8_t ft6a_counter_seen;
    uint8_t last_ft6a_cycle_counter;
};

static void on_enc4a(const enc4a_data_t *data, void *user_data)
{
    nl_acquisition_t *context = (nl_acquisition_t *)user_data;
    uint32_t channel;

    context->snapshot.enc4a_ready_mask = 0u;
    for (channel = 0u; channel < ENC4A_CHANNEL_COUNT; ++channel) {
        if (data->channel[channel].ready) {
            context->snapshot.enc4a_ready_mask |= 1u << channel;
        }
    }
}

static void on_ft6a(const ft6a_data_t *data, void *user_data)
{
    nl_acquisition_t *context = (nl_acquisition_t *)user_data;
    uint8_t cycle_counter = data->channel[0].cycle_counter;
    uint32_t channel;
    /* The vendor counter counts sensor conversions (manual 9.2.4), not
       delivered EtherCAT frames. At a slower bus rate, advances above one
       are legitimate. Do not manufacture a transport-loss count from it. */
    context->ft6a_counter_seen = 1u;
    context->last_ft6a_cycle_counter = cycle_counter;
    context->snapshot.ft6a_cycle_counter = cycle_counter;
    context->snapshot.ft6a_sample_count++;
    context->snapshot.timestamp_ns = data->timestamp_ns;
    context->snapshot.ft6a_ready_mask = 0u;
    for (channel = 0u; channel < FT6A_CHANNEL_COUNT; ++channel) {
        if (data->channel[channel].ready) {
            context->snapshot.ft6a_ready_mask |= 1u << channel;
        }
    }
    context->snapshot.fx = data->channel[FT6A_FX].value;
    context->snapshot.fy = data->channel[FT6A_FY].value;
    context->snapshot.fz = data->channel[FT6A_FZ].value;
    context->snapshot.tx = data->channel[FT6A_TX].value;
    context->snapshot.ty = data->channel[FT6A_TY].value;
    context->snapshot.tz = data->channel[FT6A_TZ].value;
}

nl_acquisition_t *nl_acquisition_create(void)
{
    nl_acquisition_t *context =
        (nl_acquisition_t *)calloc(1u, sizeof(nl_acquisition_t));
    if (context != NULL) {
        zlg_ecat_master_init(&context->master);
        context->snapshot.state = NL_ACQUISITION_STOPPED;
    }
    return context;
}

int32_t nl_acquisition_prepare(nl_acquisition_t *context, uint32_t alias, uint32_t channel, const char *eni)
{
    zlg_ecat_config_t config; int result;
    if (!context || !eni || !eni[0]) return ZLG_ECAT_ERR_ARGUMENT;
    nl_acquisition_close(context);
    memset(&context->snapshot, 0, sizeof(context->snapshot));
    memset(&context->diagnostics, 0, sizeof(context->diagnostics));
    memset(&config, 0, sizeof(config));
    config.board_alias = alias; config.channel = channel; config.eni_path = eni;
    config.enc4a_slave_index = ZLG_ECAT_SLAVE_NONE; config.ft6a_slave_index = 0u; config.diagnostic_only = 1u;
    config.enc4a_callback = on_enc4a; config.enc4a_user_data = context;
    config.ft6a_callback = on_ft6a; config.ft6a_user_data = context;
    context->ft6a_counter_seen = 0u;
    result = zlg_ecat_master_open(&context->master, &config);
    context->snapshot.state = context->master.handle && context->master.bus_started ? NL_ACQUISITION_DIAGNOSTIC : NL_ACQUISITION_ERROR;
    context->snapshot.driver_error = result;
    context->snapshot.vendor_error = context->master.last_vendor_error;
    return result;
}

int32_t nl_acquisition_get_diagnostics(nl_acquisition_t *context, nl_ecat_diagnostics_t *d)
{
    int result;
    if (!context || !d) return ZLG_ECAT_ERR_ARGUMENT;
    result = zlg_ecat_master_diagnose(&context->master, &context->diagnostics,
        context->snapshot.state == NL_ACQUISITION_DIAGNOSTIC);
    *d = context->diagnostics;
    return result;
}

int32_t nl_acquisition_request_preop(nl_acquisition_t *context)
{
    int result;
    if (!context || context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC) return ZLG_ECAT_ERR_ARGUMENT;
    result = zlg_ecat_master_request_preop(&context->master);
    context->snapshot.driver_error = result;
    context->snapshot.vendor_error = context->master.last_vendor_error;
    return result;
}

int32_t nl_acquisition_enter_op(nl_acquisition_t *context)
{
    int result;
    if (!context || context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC) return ZLG_ECAT_ERR_ARGUMENT;
    result = zlg_ecat_master_enter_op(&context->master);
    context->snapshot.driver_error = result;
    context->snapshot.vendor_error = context->master.last_vendor_error;
    if (result == 0) {
        context->snapshot.state = NL_ACQUISITION_RUNNING;
        context->snapshot.main_cycle_us = context->master.main_cycle_us;
    }
    return result;
}

int32_t nl_acquisition_open(nl_acquisition_t *context,
                            uint32_t board_alias,
                            uint32_t channel,
                            const char *eni_path_utf8)
{
    return nl_acquisition_open_configured(context, board_alias, channel,
        eni_path_utf8, 0u, NULL, NULL);
}

int32_t nl_acquisition_open_configured(nl_acquisition_t *context,
    uint32_t board_alias, uint32_t channel, const char *eni_path_utf8,
    uint32_t channel_mask, const float *sensitivity, const float *range)
{
    zlg_ecat_config_t config;
    int32_t result;
    uint32_t i;

    if (context == NULL || eni_path_utf8 == NULL || eni_path_utf8[0] == '\0' ||
        (channel_mask & ~((1u << FT6A_CHANNEL_COUNT) - 1u)) != 0u ||
        (channel_mask != 0u && (sensitivity == NULL || range == NULL))) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    memset(&config, 0, sizeof(config));
    for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
        if ((channel_mask & (1u << i)) == 0u) continue;
        if (!isfinite(sensitivity[i]) || sensitivity[i] <= 0.0f ||
            !isfinite(range[i]) || range[i] <= 0.0f)
            return ZLG_ECAT_ERR_ARGUMENT;
        config.ft6a_startup_config[i].mode = FT6A_DECOUPLING_STRUCTURAL;
        config.ft6a_startup_config[i].sensitivity = sensitivity[i];
        config.ft6a_startup_config[i].range = range[i];
    }
    config.ft6a_startup_config_mask = (uint8_t)channel_mask;
    config.board_alias = board_alias;
    config.channel = channel;
    config.eni_path = eni_path_utf8;
    config.enc4a_slave_index = ZLG_ECAT_SLAVE_NONE;
    config.ft6a_slave_index = 0u;
    config.enc4a_callback = on_enc4a;
    config.enc4a_user_data = context;
    config.ft6a_callback = on_ft6a;
    config.ft6a_user_data = context;

    nl_acquisition_close(context);
    zlg_ecat_master_init(&context->master);
    memset(&context->snapshot, 0, sizeof(context->snapshot));
    context->ft6a_counter_seen = 0u;
    result = zlg_ecat_master_open(&context->master, &config);
    if (result != ZLG_ECAT_OK) {
        context->snapshot.state = NL_ACQUISITION_ERROR;
        context->snapshot.driver_error = result;
        context->snapshot.vendor_error = context->master.last_vendor_error;
        return result;
    }

    context->snapshot.state = NL_ACQUISITION_RUNNING;
    context->snapshot.main_cycle_us = context->master.main_cycle_us;
    return ZLG_ECAT_OK;
}

int32_t nl_acquisition_poll(nl_acquisition_t *context, uint32_t timeout_ms)
{
    int32_t result;
    if (context == NULL || context->snapshot.state != NL_ACQUISITION_RUNNING) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    result = zlg_ecat_master_poll(&context->master, timeout_ms);
    if (result != ZLG_ECAT_OK) {
        context->snapshot.state = NL_ACQUISITION_ERROR;
        context->snapshot.driver_error = result;
        context->snapshot.vendor_error = context->master.last_vendor_error;
        context->snapshot.enc4a_ready_mask = 0u;
        context->snapshot.ft6a_ready_mask = 0u;
        context->snapshot.main_cycle_us = 0u;
    }
    return result;
}

int32_t nl_acquisition_get_snapshot(const nl_acquisition_t *context,
                                    nl_acquisition_snapshot_t *snapshot)
{
    if (context == NULL || snapshot == NULL) return ZLG_ECAT_ERR_ARGUMENT;
    *snapshot = context->snapshot;
    return ZLG_ECAT_OK;
}

static int diagnostic_mailbox_ready(nl_acquisition_t *context)
{
    nl_ecat_diagnostics_t d;
    if (context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC) return 1;
    memset(&d, 0, sizeof(d));
    return zlg_ecat_master_diagnose(&context->master, &d, 0) == 0 &&
        d.master_result == 0 && d.master_state == 2u &&
        d.slaves[1].state_result == 0 && d.slaves[1].state == 2u &&
        d.slaves[1].al_result == 0 && d.slaves[1].al_code == 0u;
}

int32_t nl_acquisition_read_calibration_input(nl_acquisition_t *context,
    uint32_t channel, nl_ft6a_calibration_input_t *result)
{
    ft6a_channel_config_t actual;
    int status;
    if (!result) return ZLG_ECAT_ERR_ARGUMENT;
    memset(result, 0, sizeof(*result));
    if (!context || channel >= FT6A_CHANNEL_COUNT) return ZLG_ECAT_ERR_ARGUMENT;
    if (context->snapshot.state != NL_ACQUISITION_RUNNING &&
        context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC) return ZLG_ECAT_ERR_NOT_OP;
    if (!diagnostic_mailbox_ready(context)) return ZLG_ECAT_ERR_NOT_OP;
    status = zlg_ecat_ft6a_read_channel_config(&context->master,
        (uint8_t)channel, &actual, 1000u);
    result->vendor_error = context->master.last_vendor_error;
    if (status != ZLG_ECAT_OK) return status;
    result->mode = actual.mode;
    result->sensitivity = actual.sensitivity;
    result->range = actual.range;
    memcpy(result->matrix, actual.matrix, sizeof(result->matrix));
    return ZLG_ECAT_OK;
}

int32_t nl_acquisition_read_ft6a(nl_acquisition_t *context,
    uint32_t channel, nl_ft6a_config_result_t *result)
{
    ft6a_channel_config_t actual;
    int status;
    if (result == NULL) return ZLG_ECAT_ERR_ARGUMENT;
    memset(result, 0, sizeof(*result));
    if (context == NULL || channel >= FT6A_CHANNEL_COUNT) return ZLG_ECAT_ERR_ARGUMENT;
    if (context->snapshot.state != NL_ACQUISITION_RUNNING && context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC) return ZLG_ECAT_ERR_NOT_OP;
    if (!diagnostic_mailbox_ready(context)) return ZLG_ECAT_ERR_NOT_OP;
    status = zlg_ecat_ft6a_read_channel_config(&context->master,
        (uint8_t)channel, &actual, 1000u);
    result->vendor_error = context->master.last_vendor_error;
    if (status != ZLG_ECAT_OK) return status;
    if (actual.mode != FT6A_DECOUPLING_STRUCTURAL) return ZLG_ECAT_ERR_SENSOR_MODE;
    result->sensitivity = result->previous_sensitivity = actual.sensitivity;
    result->range = result->previous_range = actual.range;
    result->readback_valid = 1u;
    return ZLG_ECAT_OK;
}

int32_t nl_acquisition_set_ft6a_structural(nl_acquisition_t *context, uint32_t channel)
{
    ft6a_channel_config_t previous;
    const uint32_t timeout_ms = 1000u;
    int status;

    if (!context || channel >= FT6A_CHANNEL_COUNT) return ZLG_ECAT_ERR_ARGUMENT;
    if (context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC ||
        !diagnostic_mailbox_ready(context)) return ZLG_ECAT_ERR_NOT_OP;

    status = zlg_ecat_ft6a_read_channel_config(&context->master, (uint8_t)channel,
        &previous, timeout_ms);
    if (status != ZLG_ECAT_OK || previous.mode == FT6A_DECOUPLING_STRUCTURAL) return status;
    if (!isfinite(previous.sensitivity) || previous.sensitivity <= 0.0f)
        return ZLG_ECAT_ERR_VERIFY;

    status = zlg_ecat_ft6a_write_channel_mode(&context->master, (uint8_t)channel,
        FT6A_DECOUPLING_STRUCTURAL, timeout_ms);
    if (status != ZLG_ECAT_OK) {
        /* A failed reply can follow an accepted mode write. */
        const int rollback = zlg_ecat_ft6a_write_channel_mode(&context->master,
            (uint8_t)channel, previous.mode, timeout_ms);
        if (rollback != ZLG_ECAT_OK) return ZLG_ECAT_ERR_VERIFY;
    }
    return status;
}

int32_t nl_acquisition_configure_ft6a(nl_acquisition_t *context,
    uint32_t channel, float sensitivity, float range,
    nl_ft6a_config_result_t *result)
{
    ft6a_channel_config_t previous, requested, actual;
    const uint32_t timeout_ms = 1000u;
    int status, read_status;
    if (result == NULL) return ZLG_ECAT_ERR_ARGUMENT;
    memset(result, 0, sizeof(*result));
    if (context == NULL || channel >= FT6A_CHANNEL_COUNT ||
        !isfinite(sensitivity) || sensitivity <= 0.0f ||
        !isfinite(range) || range <= 0.0f) return ZLG_ECAT_ERR_ARGUMENT;
    if (context->snapshot.state != NL_ACQUISITION_RUNNING && context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC)
        return ZLG_ECAT_ERR_NOT_OP;

    if (!diagnostic_mailbox_ready(context)) return ZLG_ECAT_ERR_NOT_OP;
    status = zlg_ecat_ft6a_read_channel_config(&context->master,
        (uint8_t)channel, &previous, timeout_ms);
    result->vendor_error = context->master.last_vendor_error;
    if (status != ZLG_ECAT_OK) return status;
    result->previous_sensitivity = result->sensitivity = previous.sensitivity;
    result->previous_range = result->range = previous.range;
    result->readback_valid = 1u;
    /* This screen configures independent torque sensors, not a 6x6 matrix. */
    actual = previous;
    requested = previous;
    requested.mode = FT6A_DECOUPLING_STRUCTURAL;
    requested.sensitivity = sensitivity;
    requested.range = range;
    result->changed = previous.mode != requested.mode || previous.sensitivity != sensitivity || previous.range != range;
    result->write_attempted = 1u;
    status = zlg_ecat_ft6a_apply_channel_config(&context->master,
        (uint8_t)channel, &requested, timeout_ms);
    if (status == ZLG_ECAT_OK) {
        if (!diagnostic_mailbox_ready(context)) status = ZLG_ECAT_ERR_NOT_OP;
        else status = zlg_ecat_ft6a_read_channel_config(&context->master,
            (uint8_t)channel, &actual, timeout_ms);
        if (status == ZLG_ECAT_OK && (actual.mode != requested.mode ||
            actual.sensitivity != sensitivity || actual.range != range))
            status = ZLG_ECAT_ERR_VERIFY;
    }
    result->vendor_error = context->master.last_vendor_error;
    if (status != ZLG_ECAT_OK) {
        /* A timeout may follow a successful write: restore even the first item. */
        result->rollback_status = zlg_ecat_ft6a_restore_channel_config(
            &context->master, (uint8_t)channel, &previous, timeout_ms);
        result->rollback_vendor_error = context->master.last_vendor_error;
        read_status = zlg_ecat_ft6a_read_channel_config(&context->master,
            (uint8_t)channel, &actual, timeout_ms);
        result->readback_valid = read_status == ZLG_ECAT_OK;
        if (result->rollback_status == ZLG_ECAT_OK && (read_status != ZLG_ECAT_OK ||
            actual.mode != previous.mode || actual.sensitivity != previous.sensitivity ||
            actual.range != previous.range ||
            (previous.mode == FT6A_DECOUPLING_MATRIX && memcmp(actual.matrix, previous.matrix, sizeof(actual.matrix)) != 0))) {
            result->rollback_status = read_status != ZLG_ECAT_OK
                ? read_status : ZLG_ECAT_ERR_VERIFY;
            result->rollback_vendor_error = context->master.last_vendor_error;
        }
    }
    if (result->readback_valid) {
        result->sensitivity = actual.sensitivity;
        result->range = actual.range;
    }
    context->master.discard_input = 1u;
    context->ft6a_counter_seen = 0u;
    context->snapshot.timestamp_ns = 0u;
    return status;
}

int32_t nl_acquisition_save_eeprom(nl_acquisition_t *context, nl_eeprom_result_t *out)
{
    int status, was_running;
    nl_ecat_diagnostics_t d;
    ft6a_channel_config_t before[FT6A_CHANNEL_COUNT], after;
    uint32_t channel;
    if (!out) return ZLG_ECAT_ERR_ARGUMENT;
    memset(out, 0, sizeof(*out));
    out->counter_before = out->counter_after = UINT32_MAX;
    out->load_factory_default = out->save_error = out->initialization_error = UINT32_MAX;
    out->resume_status = ZLG_ECAT_ERR_UNAVAILABLE;
    if (!context || (context->snapshot.state != NL_ACQUISITION_RUNNING && context->snapshot.state != NL_ACQUISITION_DIAGNOSTIC))
        return ZLG_ECAT_ERR_NOT_OP;
    was_running = context->snapshot.state == NL_ACQUISITION_RUNNING;
    /* Read a complete six-channel snapshot before changing bus state. */
    for (channel = 0; channel < FT6A_CHANNEL_COUNT; ++channel) {
        status = zlg_ecat_ft6a_read_channel_config(&context->master, (uint8_t)channel, &before[channel], 1000u);
        if (status != 0) { out->vendor_error = context->master.last_vendor_error; return status; }
    }
    if (context->master.pi_enabled) {
        /* Stop PDO before PREOP; no EEPROM trigger is sent if this fails. */
        status = zlg_ecat_master_pause_pdo(&context->master);
        if (status != 0) { out->vendor_error = context->master.last_vendor_error; return status; }
    }
    context->snapshot.state = NL_ACQUISITION_DIAGNOSTIC;
    context->snapshot.timestamp_ns = 0u;
    context->snapshot.ft6a_ready_mask = context->snapshot.enc4a_ready_mask = 0u;
    status = zlg_ecat_master_request_preop(&context->master);
    if (status == 0) status = zlg_ecat_master_diagnose(&context->master, &d, 1);
    if (status == 0 && (d.master_result != 0 || d.master_state != 2u ||
        d.slaves[1].state_result != 0 || d.slaves[1].state != 2u ||
        d.slaves[1].al_result != 0 || d.slaves[1].al_code != 0)) status = ZLG_ECAT_ERR_NOT_OP;
    if (status == 0) {
        for (channel = 0; channel < FT6A_CHANNEL_COUNT; ++channel) {
            status = zlg_ecat_ft6a_read_channel_config(&context->master, (uint8_t)channel, &after, 1000u);
            if (status != 0 || memcmp(&before[channel], &after, sizeof(after)) != 0) {
                if (status == 0) status = ZLG_ECAT_ERR_VERIFY;
                break;
            }
        }
    }
    if (status == 0) status = zlg_ecat_ft6a_save_eeprom(&context->master, out);
    else out->vendor_error = context->master.last_vendor_error;
    /* Do not resume automatically after an unconfirmed EEPROM outcome. */
    if (status == 0 && was_running) out->resume_status = nl_acquisition_enter_op(context);
    else if (!was_running) out->resume_status = 0;
    context->snapshot.driver_error = status != 0 ? status : out->resume_status;
    context->snapshot.vendor_error = out->vendor_error;
    context->master.discard_input = 1u;
    context->ft6a_counter_seen = 0u;
    return status;
}

void nl_acquisition_close(nl_acquisition_t *context)
{
    if (context == NULL) return;
    zlg_ecat_master_close(&context->master);
    context->snapshot.state = NL_ACQUISITION_STOPPED;
    context->snapshot.enc4a_ready_mask = 0u;
    context->snapshot.ft6a_ready_mask = 0u;
}

void nl_acquisition_destroy(nl_acquisition_t *context)
{
    if (context == NULL) return;
    nl_acquisition_close(context);
    free(context);
}
