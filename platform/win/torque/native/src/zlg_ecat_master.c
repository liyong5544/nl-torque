#include "zlg_ecat_master.h"

#include <math.h>
#include <stdio.h>
#include <string.h>
#include <time.h>

#include "pci_zecm.h"

#define FT6A_STARTUP_SDO_TIMEOUT_MS 3000u

#ifdef _WIN32
#include <windows.h>
#else
#include <unistd.h>
#endif

static void sleep_ms(uint32_t milliseconds)
{
#ifdef _WIN32
    Sleep(milliseconds);
#else
    usleep((useconds_t)milliseconds * 1000u);
#endif
}

static uint64_t monotonic_time_ns(void)
{
#ifdef _WIN32
    LARGE_INTEGER frequency;
    LARGE_INTEGER counter;
    uint64_t seconds;
    uint64_t remainder;

    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&counter);
    seconds = (uint64_t)counter.QuadPart / (uint64_t)frequency.QuadPart;
    remainder = (uint64_t)counter.QuadPart % (uint64_t)frequency.QuadPart;
    return seconds * 1000000000ULL
         + remainder * 1000000000ULL / (uint64_t)frequency.QuadPart;
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (uint64_t)now.tv_sec * 1000000000ULL + (uint64_t)now.tv_nsec;
#endif
}

static int vendor_call(zlg_ecat_master_t *master, int32_t result)
{
    master->last_vendor_error = result;
    return result == 0 ? ZLG_ECAT_OK : ZLG_ECAT_ERR_VENDOR_API;
}

static uint16_t ft6a_channel_sdo_index(uint8_t channel)
{
    return (uint16_t)(0x8000u + (uint16_t)channel * 0x10u);
}

static int ft6a_sdo_read(zlg_ecat_master_t *master, uint16_t index,
                         uint8_t subindex, void *data, uint32_t data_size,
                         uint32_t timeout_ms)
{
    uint32_t read_size = data_size;
    int32_t result = EcatCoeSDOUpload((ECAT_HANDLE)master->handle,
                                      master->ft6a_slave_index,
                                      index, subindex, &read_size, data,
                                      timeout_ms);
    if (vendor_call(master, result) != ZLG_ECAT_OK) {
        return ZLG_ECAT_ERR_VENDOR_API;
    }
    return read_size == data_size ? ZLG_ECAT_OK : ZLG_ECAT_ERR_VERIFY;
}

static int ft6a_sdo_write(zlg_ecat_master_t *master, uint16_t index,
                          uint8_t subindex, const void *data,
                          uint32_t data_size, uint32_t timeout_ms)
{
    int32_t result;
    result = EcatCoeSDODownload((ECAT_HANDLE)master->handle,
                                master->ft6a_slave_index, index, subindex,
                                data_size, data, timeout_ms);
    return vendor_call(master, result);
}

static int ft6a_sdo_write_u8_verified(zlg_ecat_master_t *master,
                                      uint16_t index, uint8_t subindex,
                                      uint8_t value, uint32_t timeout_ms)
{
    uint8_t readback = 0u;
    int status = ft6a_sdo_write(master, index, subindex, &value,
                                sizeof(value), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    status = ft6a_sdo_read(master, index, subindex, &readback,
                           sizeof(readback), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    return readback == value ? ZLG_ECAT_OK : ZLG_ECAT_ERR_VERIFY;
}

static int ft6a_sdo_write_float_verified(zlg_ecat_master_t *master,
                                         uint16_t index, uint8_t subindex,
                                         float value, uint32_t timeout_ms)
{
    float readback = 0.0f;
    float difference;
    float scale;
    int status = ft6a_sdo_write(master, index, subindex, &value,
                                sizeof(value), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    status = ft6a_sdo_read(master, index, subindex, &readback,
                           sizeof(readback), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    if (!isfinite(readback)) {
        return ZLG_ECAT_ERR_VERIFY;
    }
    difference = readback - value;
    if (difference < 0.0f) difference = -difference;
    scale = value < 0.0f ? -value : value;
    if (scale < 1.0f) scale = 1.0f;
    return difference <= 1.0e-6f * scale
        ? ZLG_ECAT_OK : ZLG_ECAT_ERR_VERIFY;
}

static int claim_master_ownership(zlg_ecat_master_t *master,
                                  uint32_t board_alias, uint32_t channel)
{
#ifdef _WIN32
    char name[96];
    HANDLE mutex;
    snprintf(name, sizeof(name), "Local\\NlZlgEthercatMaster_%u_%u",
             board_alias, channel);
    mutex = CreateMutexA(NULL, TRUE, name);
    if (mutex == NULL) {
        master->last_vendor_error = (int32_t)GetLastError();
        return ZLG_ECAT_ERR_BUSY;
    }
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        CloseHandle(mutex);
        return ZLG_ECAT_ERR_BUSY;
    }
    master->ownership_mutex = mutex;
#else
    (void)master;
    (void)board_alias;
    (void)channel;
#endif
    return ZLG_ECAT_OK;
}

static int configure_slave(zlg_ecat_master_t *master, uint16_t slave_index,
                           uint32_t product_code, uint32_t pdo_size,
                           uint32_t *pdo_offset)
{
    ECAT_SLAVE_INFO info;
    uint32_t length = 0;
    int32_t result;
    uint32_t attempt;

    result = -1;
    for (attempt = 0u; attempt < 10u; ++attempt) {
        memset(&info, 0, sizeof(info));
        result = EcatGetSlaveInfo((ECAT_HANDLE)master->handle, slave_index,
                                  &info);
        if (vendor_call(master, result) == ZLG_ECAT_OK) {
            break;
        }
        if (master->last_vendor_error != 32794 &&
            master->last_vendor_error != 32829) {
            break;
        }
        sleep_ms(300u);
    }
    if (result != 0) {
        fprintf(stderr,
                "EtherCAT slave %u EcatGetSlaveInfo failed after %u attempts: vendor=%ld\n",
                (unsigned)slave_index, (unsigned)(attempt + 1u),
                (long)master->last_vendor_error);
        return ZLG_ECAT_ERR_VENDOR_API;
    }
    if (info.u32Vendor != ZLG_ECAT_VENDOR_ID ||
        info.u32ProductCode != product_code) {
        return ZLG_ECAT_ERR_SLAVE;
    }

    result = -1;
    for (attempt = 0u; attempt < 10u; ++attempt) {
        length = 0u;
        result = EcatSlavePIGetRange((ECAT_HANDLE)master->handle,
                                     PI_AREA_LOCAL_INPUT, slave_index,
                                     pdo_offset, &length);
        if (vendor_call(master, result) == ZLG_ECAT_OK) {
            break;
        }
        if (master->last_vendor_error != 32794 &&
            master->last_vendor_error != 32829) {
            break;
        }
        sleep_ms(300u);
    }
    if (result != 0) {
        fprintf(stderr,
                "EtherCAT slave %u EcatSlavePIGetRange failed after %u attempts: vendor=%ld\n",
                (unsigned)slave_index, (unsigned)(attempt + 1u),
                (long)master->last_vendor_error);
        return ZLG_ECAT_ERR_VENDOR_API;
    }
    if (length != pdo_size || *pdo_offset > master->input_pi_size ||
        length > master->input_pi_size - *pdo_offset) {
        return ZLG_ECAT_ERR_PDO_LAYOUT;
    }

    return ZLG_ECAT_OK;
}

/* An OP master alone does not prove that either configured slave is OP. */
static int check_operational(zlg_ecat_master_t *master)
{
    uint8_t state;
    uint16_t indexes[2] = { master->enc4a_slave_index, master->ft6a_slave_index };
    unsigned i;
    if (vendor_call(master, EcatGetMasterState((ECAT_HANDLE)master->handle,
                                              &state)) != ZLG_ECAT_OK)
        return ZLG_ECAT_ERR_VENDOR_API;
    if ((state & (EcatStateMask | EcatStateErrorFlag)) != EcatStateO)
        return ZLG_ECAT_ERR_NOT_OP;
    for (i = 0; i < 2u; ++i) {
        if (indexes[i] == ZLG_ECAT_SLAVE_NONE) continue;
        if (vendor_call(master, EcatGetSlaveState((ECAT_HANDLE)master->handle,
                                                indexes[i], &state)) != ZLG_ECAT_OK)
            return ZLG_ECAT_ERR_VENDOR_API;
        if ((state & (EcatStateMask | EcatStateErrorFlag)) != EcatStateO)
            return ZLG_ECAT_ERR_NOT_OP;
    }
    return ZLG_ECAT_OK;
}

static int wait_for_state(zlg_ecat_master_t *master, uint8_t requested_state,
                          uint32_t timeout_ms)
{
    uint32_t elapsed_ms = 0;
    uint8_t state = EcatStateNotSet;
    int32_t result;

    result = EcatRequestMasterState((ECAT_HANDLE)master->handle,
                                    requested_state);
    if (vendor_call(master, result) != ZLG_ECAT_OK) {
        return ZLG_ECAT_ERR_VENDOR_API;
    }

    while (elapsed_ms <= timeout_ms) {
        result = EcatGetMasterState((ECAT_HANDLE)master->handle, &state);
        if (vendor_call(master, result) != ZLG_ECAT_OK) {
            return ZLG_ECAT_ERR_VENDOR_API;
        }
        if ((state & EcatStateMask) == requested_state &&
            (state & EcatStateErrorFlag) == 0) {
            if (requested_state != EcatStateO) return ZLG_ECAT_OK;
            result = check_operational(master);
            if (result != ZLG_ECAT_ERR_NOT_OP) return result;
        }
        sleep_ms(100u);
        elapsed_ms += 100u;
    }

    return ZLG_ECAT_ERR_OP_TIMEOUT;
}

void zlg_ecat_master_init(zlg_ecat_master_t *master)
{
    if (master != NULL) {
        memset(master, 0, sizeof(*master));
    }
}

int zlg_ecat_master_open(zlg_ecat_master_t *master,
                         const zlg_ecat_config_t *config)
{
    ECAT_ENI_INFO eni_info;
    uint16_t slave_count = 0;
    char board_name[32];
    uint8_t channel;
    int result;

    if (master == NULL || config == NULL || config->eni_path == NULL ||
        config->eni_path[0] == '\0' ||
        config->enc4a_slave_index == config->ft6a_slave_index ||
        (config->ft6a_startup_config_mask &
         (uint8_t)~((1u << FT6A_CHANNEL_COUNT) - 1u)) != 0u) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    zlg_ecat_master_init(master);
    master->enc4a_slave_index = config->enc4a_slave_index;
    master->ft6a_slave_index = config->ft6a_slave_index;
    master->enc4a_callback = config->enc4a_callback;
    master->enc4a_user_data = config->enc4a_user_data;
    master->ft6a_callback = config->ft6a_callback;
    master->ft6a_user_data = config->ft6a_user_data;

    result = claim_master_ownership(master, config->board_alias,
                                    config->channel);
    if (result != ZLG_ECAT_OK) {
        return result;
    }

    snprintf(board_name, sizeof(board_name), "AL%u", config->board_alias);
    result = vendor_call(master,
                         EcatOpen((ECAT_HANDLE *)&master->handle, board_name,
                                  config->channel));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatOpen failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }

    result = vendor_call(master,
                         EcatBusRun((ECAT_HANDLE)master->handle,
                                    config->eni_path));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatBusRun failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }
    master->bus_started = 1u;

    memset(&eni_info, 0, sizeof(eni_info));
    result = vendor_call(master,
                         EcatGetEniInfo((ECAT_HANDLE)master->handle, &eni_info));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatGetEniInfo failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }
    master->input_pi_size = eni_info.u32PIInputByteSize;
    master->main_cycle_us = eni_info.u32MainCycle;
    if (master->main_cycle_us == 0u || master->input_pi_size == 0u) {
        zlg_ecat_master_close(master);
        return ZLG_ECAT_ERR_PDO_LAYOUT;
    }

    result = vendor_call(master,
                         EcatGetSlaveCount((ECAT_HANDLE)master->handle,
                                           &slave_count));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatGetSlaveCount failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }
    if ((config->enc4a_slave_index != ZLG_ECAT_SLAVE_NONE &&
         config->enc4a_slave_index >= slave_count) ||
        config->ft6a_slave_index >= slave_count) {
        zlg_ecat_master_close(master);
        return ZLG_ECAT_ERR_SLAVE;
    }

    /* Diagnostics keep the handle even when Pre-OP fails, so AL status remains readable. */
    if (config->diagnostic_only)
        return wait_for_state(master, EcatStateP, config->op_timeout_ms == 0u ? 10000u : config->op_timeout_ms);

    /* Start the state machine before identity/mailbox access on a cold bus. */
    result = wait_for_state(master, config->ft6a_startup_config_mask == 0u
                            ? EcatStateO : EcatStateP,
                            config->op_timeout_ms == 0u ? 10000u : config->op_timeout_ms);
    if (result != ZLG_ECAT_OK) {
        zlg_ecat_master_close(master);
        return result;
    }

    result = config->enc4a_slave_index == ZLG_ECAT_SLAVE_NONE ? ZLG_ECAT_OK :
        configure_slave(master, config->enc4a_slave_index,
                        ENC4A_PRODUCT_CODE, ENC4A_INPUT_PDO_SIZE,
                        &master->enc4a_offset);
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage configure ENC4A failed: driver=%d vendor=%ld\n",
                result, (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }
    result = configure_slave(master, config->ft6a_slave_index,
                             FT6A_PRODUCT_CODE, FT6A_INPUT_PDO_SIZE,
                             &master->ft6a_offset);
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage configure FT6A failed: driver=%d vendor=%ld\n",
                result, (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }

    for (channel = 0u; channel < FT6A_CHANNEL_COUNT; ++channel) {
        if ((config->ft6a_startup_config_mask & (uint8_t)(1u << channel)) == 0u)
            continue;
        result = ZLG_ECAT_OK;
        if (config->ft6a_startup_config[channel].mode == FT6A_DECOUPLING_STRUCTURAL) {
            uint8_t mode = 0u;
            result = ft6a_sdo_read(master, ft6a_channel_sdo_index(channel),
                1u, &mode, sizeof(mode), FT6A_STARTUP_SDO_TIMEOUT_MS);
            if (result == ZLG_ECAT_OK && mode != FT6A_DECOUPLING_STRUCTURAL)
                result = ZLG_ECAT_ERR_SENSOR_MODE;
        }
        if (result == ZLG_ECAT_OK)
            result = zlg_ecat_ft6a_apply_channel_config(
                master, channel, &config->ft6a_startup_config[channel],
                FT6A_STARTUP_SDO_TIMEOUT_MS);
        if (result != ZLG_ECAT_OK) {
            /* 0x801A means INVALID_WC, not proof that a parameter is read-only. */
            fprintf(stderr, "FT6A CH%u startup configuration failed: driver=%d vendor=%ld\n",
                    (unsigned)channel, result, (long)master->last_vendor_error);
            zlg_ecat_master_close(master);
            return result;
        }
    }

    result = vendor_call(master,
                         EcatPINMap((ECAT_HANDLE)master->handle,
                                    PI_AREA_LOCAL_INPUT,
                                    (void **)&master->input_pi));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatPINMap failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }

    if (config->ft6a_startup_config_mask != 0u) {
        result = wait_for_state(master, EcatStateO,
                                config->op_timeout_ms == 0u
                                    ? 10000u : config->op_timeout_ms);
        if (result != ZLG_ECAT_OK) {
            fprintf(stderr, "EtherCAT stage request OP failed: driver=%d vendor=%ld\n",
                    result, (long)master->last_vendor_error);
            zlg_ecat_master_close(master);
            return result;
        }
    }

    result = vendor_call(master, EcatPIEnable((ECAT_HANDLE)master->handle));
    if (result != ZLG_ECAT_OK) {
        fprintf(stderr, "EtherCAT stage EcatPIEnable failed: vendor=%ld\n",
                (long)master->last_vendor_error);
        zlg_ecat_master_close(master);
        return result;
    }
    master->pi_enabled = 1u;
    master->last_pdo_ns = monotonic_time_ns();
    master->last_state_check_ns = master->last_pdo_ns;
    return ZLG_ECAT_OK;
}

int zlg_ecat_master_diagnose(zlg_ecat_master_t *master, nl_ecat_diagnostics_t *d, int read_parameters)
{
    uint8_t state = 0; uint16_t al = 0;
    uint16_t indices[2]; unsigned i;
    if (!master || !master->handle || !d) return ZLG_ECAT_ERR_ARGUMENT;
    indices[0] = master->enc4a_slave_index; indices[1] = master->ft6a_slave_index;
    d->master_result = EcatGetMasterState((ECAT_HANDLE)master->handle, &state);
    d->master_state = state;
    for (i = 0; i < 2u; ++i) {
        if (indices[i] == ZLG_ECAT_SLAVE_NONE) {
            memset(&d->slaves[i], 0, sizeof(d->slaves[i]));
            d->slaves[i].state_result = ZLG_ECAT_ERR_UNAVAILABLE;
            d->slaves[i].al_result = ZLG_ECAT_ERR_UNAVAILABLE;
            continue;
        }
        state = 0; al = 0;
        d->slaves[i].state_result = EcatGetSlaveState((ECAT_HANDLE)master->handle, indices[i], &state);
        d->slaves[i].state = state;
        d->slaves[i].al_result = EcatGetSlaveALStatusCode((ECAT_HANDLE)master->handle, indices[i], &al);
        d->slaves[i].al_code = al;
    }
    if (read_parameters) for (i = 0; i < FT6A_CHANNEL_COUNT; ++i) {
        ft6a_channel_config_t c;
        memset(&c, 0, sizeof(c));
        memset(&d->channels[i], 0, sizeof(d->channels[i]));
        d->channels[i].result = ZLG_ECAT_ERR_NOT_OP;
        /* Do not issue mailbox commands until the relevant slave has actually reached Pre-OP. */
        if (d->slaves[1].state_result != 0 || d->slaves[1].state != EcatStateP ||
            d->slaves[1].al_result != 0 || d->slaves[1].al_code != 0) continue;
        d->channels[i].result = zlg_ecat_ft6a_read_channel_config(master, (uint8_t)i, &c, 200u);
        d->channels[i].vendor_error = master->last_vendor_error;
        if (d->channels[i].result == 0 || d->channels[i].result == ZLG_ECAT_ERR_VERIFY) {
            d->channels[i].mode = c.mode;
            d->channels[i].sensitivity = c.sensitivity;
            d->channels[i].range = c.range;
        }
    }
    return ZLG_ECAT_OK;
}

int zlg_ecat_master_request_preop(zlg_ecat_master_t *master)
{
    if (!master || !master->handle) return ZLG_ECAT_ERR_ARGUMENT;
    return wait_for_state(master, EcatStateP, 10000u);
}

int zlg_ecat_master_enter_op(zlg_ecat_master_t *master)
{
    nl_ecat_diagnostics_t d; unsigned i; int result;
    if (!master || !master->handle) return ZLG_ECAT_ERR_ARGUMENT;
    memset(&d, 0, sizeof(d));
    result = zlg_ecat_master_diagnose(master, &d, 1);
    if (result != 0) return result;
    if (d.master_result != 0 || d.master_state != EcatStateP) return ZLG_ECAT_ERR_NOT_OP;
    for (i = 0; i < 2u; ++i)
        if (!(i == 0u && master->enc4a_slave_index == ZLG_ECAT_SLAVE_NONE) &&
            (d.slaves[i].state_result != 0 || d.slaves[i].al_result != 0 ||
            d.slaves[i].state != EcatStateP || d.slaves[i].al_code != 0)) return ZLG_ECAT_ERR_NOT_OP;
    for (i = 0; i < FT6A_CHANNEL_COUNT; ++i)
        /* A validated matrix configuration can stream the same raw PDOs.
           Keep the device's mode and coefficients; scalar calibration writes
           remain guarded separately by the acquisition adapter. */
        if (d.channels[i].result != 0 ||
            (d.channels[i].mode != FT6A_DECOUPLING_STRUCTURAL &&
             d.channels[i].mode != FT6A_DECOUPLING_MATRIX))
            return d.channels[i].result != 0 ? d.channels[i].result : ZLG_ECAT_ERR_SENSOR_MODE;
    result = master->enc4a_slave_index == ZLG_ECAT_SLAVE_NONE ? ZLG_ECAT_OK :
        configure_slave(master, master->enc4a_slave_index, ENC4A_PRODUCT_CODE, ENC4A_INPUT_PDO_SIZE, &master->enc4a_offset);
    if (result != 0) return result;
    result = configure_slave(master, master->ft6a_slave_index, FT6A_PRODUCT_CODE, FT6A_INPUT_PDO_SIZE, &master->ft6a_offset);
    if (result != 0) return result;
    result = vendor_call(master, EcatPINMap((ECAT_HANDLE)master->handle, PI_AREA_LOCAL_INPUT, (void **)&master->input_pi));
    if (result != 0) return result;
    result = wait_for_state(master, EcatStateO, 10000u);
    if (result != 0) return result; /* Caller retains this diagnostic session on failure. */
    result = vendor_call(master, EcatPIEnable((ECAT_HANDLE)master->handle));
    if (result != 0) return result;
    master->pi_enabled = 1u;
    master->last_pdo_ns = master->last_state_check_ns = monotonic_time_ns();
    return ZLG_ECAT_OK;
}

int zlg_ecat_master_poll(zlg_ecat_master_t *master, uint32_t timeout_ms)
{
    const uint8_t *enc4a_pdo;
    const uint8_t *ft6a_pdo;
    uint64_t timestamp_ns;
    int32_t vendor_result;
    int status;

    if (master == NULL || master->handle == NULL ||
        master->pi_enabled == 0u || master->input_pi == NULL) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    timestamp_ns = monotonic_time_ns();
    /* Do not issue state queries at the PDO sample rate. */
    if (timestamp_ns - master->last_state_check_ns >= 250000000ull) {
        master->last_state_check_ns = timestamp_ns;
        status = check_operational(master);
        if (status != ZLG_ECAT_OK) return status;
    }
    vendor_result = EcatPIInputQueuePop((ECAT_HANDLE)master->handle,
                                        master->discard_input != 0u, timeout_ms);
    if (vendor_result == ECAT_S_NOITEMS ||
        vendor_result == ECAT_S_TIMEOUT ||
        vendor_result == ECAT_S_AGAIN ||
        vendor_result == ECAT_E_QUEUE_NO_ITEMS) {
        master->last_vendor_error = vendor_result;
        if (monotonic_time_ns() - master->last_pdo_ns >= 2000000000ull)
            return ZLG_ECAT_ERR_DATA_TIMEOUT;
        return ZLG_ECAT_OK;
    }
    if (vendor_call(master, vendor_result) != ZLG_ECAT_OK) {
        return ZLG_ECAT_ERR_VENDOR_API;
    }

    master->discard_input = 0u;
    timestamp_ns = monotonic_time_ns();
    master->last_pdo_ns = timestamp_ns;
    enc4a_pdo = master->enc4a_slave_index == ZLG_ECAT_SLAVE_NONE ? NULL :
        master->input_pi + master->enc4a_offset;
    ft6a_pdo = master->input_pi + master->ft6a_offset;

    if (enc4a_pdo != NULL) {
        enc4a_data_t data;
        if (enc4a_parse(enc4a_pdo, ENC4A_INPUT_PDO_SIZE,
                        timestamp_ns, &data) != 0) {
            return ZLG_ECAT_ERR_PDO_LAYOUT;
        }
        master->enc4a_seen = 1u;
        if (master->enc4a_callback != NULL) {
            master->enc4a_callback(&data, master->enc4a_user_data);
        }
    }

    {
        ft6a_data_t data;
        if (ft6a_parse(ft6a_pdo, FT6A_INPUT_PDO_SIZE,
                       timestamp_ns, &data) != 0) {
            return ZLG_ECAT_ERR_PDO_LAYOUT;
        }
        master->ft6a_seen = 1u;
        if (master->ft6a_callback != NULL) {
            master->ft6a_callback(&data, master->ft6a_user_data);
        }
    }

    return ZLG_ECAT_OK;
}

int zlg_ecat_ft6a_read_channel_config(zlg_ecat_master_t *master,
                                      uint8_t channel,
                                      ft6a_channel_config_t *config,
                                      uint32_t timeout_ms)
{
    ft6a_channel_config_t value;
    uint16_t index;
    uint8_t i;
    int status;

    if (master == NULL || master->handle == NULL || config == NULL ||
        channel >= FT6A_CHANNEL_COUNT) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    memset(&value, 0, sizeof(value));
    index = ft6a_channel_sdo_index(channel);
    status = ft6a_sdo_read(master, index, 1u, &value.mode,
                           sizeof(value.mode), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    status = ft6a_sdo_read(master, index, 3u, &value.sensitivity,
                           sizeof(value.sensitivity), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
        status = ft6a_sdo_read(master, index, (uint8_t)(4u + i),
                               &value.matrix[i], sizeof(value.matrix[i]),
                               timeout_ms);
        if (status != ZLG_ECAT_OK) {
            return status;
        }
    }
    status = ft6a_sdo_read(master, index, 10u, &value.range,
                           sizeof(value.range), timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    *config = value; /* Retain raw values even when validation fails. */
    if ((value.mode != FT6A_DECOUPLING_STRUCTURAL &&
         value.mode != FT6A_DECOUPLING_MATRIX) ||
        !isfinite(value.range) || value.range <= 0.0f ||
        (value.mode == FT6A_DECOUPLING_STRUCTURAL &&
         (!isfinite(value.sensitivity) || value.sensitivity <= 0.0f))) {
        return ZLG_ECAT_ERR_VERIFY;
    }
    if (value.mode == FT6A_DECOUPLING_MATRIX) {
        for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
            if (!isfinite(value.matrix[i])) {
                return ZLG_ECAT_ERR_VERIFY;
            }
        }
    }
    *config = value;
    return ZLG_ECAT_OK;
}

int zlg_ecat_ft6a_apply_channel_config(zlg_ecat_master_t *master,
                                       uint8_t channel,
                                       const ft6a_channel_config_t *config,
                                       uint32_t timeout_ms)
{
    uint16_t index;
    uint8_t i;
    int status;

    if (master == NULL || master->handle == NULL || config == NULL ||
        channel >= FT6A_CHANNEL_COUNT ||
        (config->mode != FT6A_DECOUPLING_STRUCTURAL &&
         config->mode != FT6A_DECOUPLING_MATRIX) ||
        !isfinite(config->range) || config->range <= 0.0f ||
        (config->mode == FT6A_DECOUPLING_STRUCTURAL &&
         (!isfinite(config->sensitivity) || config->sensitivity <= 0.0f))) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }
    if (config->mode == FT6A_DECOUPLING_MATRIX) {
        for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
            if (!isfinite(config->matrix[i])) {
                return ZLG_ECAT_ERR_ARGUMENT;
            }
        }
    }

    index = ft6a_channel_sdo_index(channel);
    if (config->mode == FT6A_DECOUPLING_STRUCTURAL) {
        status = ft6a_sdo_write_float_verified(master, index, 3u,
                                                config->sensitivity,
                                                timeout_ms);
        if (status != ZLG_ECAT_OK) {
            return status;
        }
    } else {
        for (i = 0u; i < FT6A_CHANNEL_COUNT; ++i) {
            status = ft6a_sdo_write_float_verified(master, index,
                                                    (uint8_t)(4u + i),
                                                    config->matrix[i],
                                                    timeout_ms);
            if (status != ZLG_ECAT_OK) {
                return status;
            }
        }
    }
    status = ft6a_sdo_write_float_verified(master, index, 10u,
                                            config->range, timeout_ms);
    if (status != ZLG_ECAT_OK) {
        return status;
    }
    return zlg_ecat_ft6a_write_channel_mode(master, channel, config->mode, timeout_ms);
}

int zlg_ecat_ft6a_write_channel_mode(zlg_ecat_master_t *master, uint8_t channel,
                                     uint8_t mode, uint32_t timeout_ms)
{
    if (master == NULL || master->handle == NULL || channel >= FT6A_CHANNEL_COUNT ||
        (mode != FT6A_DECOUPLING_STRUCTURAL && mode != FT6A_DECOUPLING_MATRIX))
        return ZLG_ECAT_ERR_ARGUMENT;

    return ft6a_sdo_write_u8_verified(master, ft6a_channel_sdo_index(channel), 1u,
                                      mode, timeout_ms);
}

/* Restore the complete previous input after a failed structural-mode save. */
int zlg_ecat_ft6a_restore_channel_config(zlg_ecat_master_t *master, uint8_t channel,
    const ft6a_channel_config_t *config, uint32_t timeout_ms)
{
    int status;
    if (master == NULL || config == NULL || channel >= FT6A_CHANNEL_COUNT) return ZLG_ECAT_ERR_ARGUMENT;
    if (config->mode == FT6A_DECOUPLING_MATRIX) {
        status = ft6a_sdo_write_float_verified(master, ft6a_channel_sdo_index(channel),
            3u, config->sensitivity, timeout_ms);
        if (status != ZLG_ECAT_OK) return status;
    }
    return zlg_ecat_ft6a_apply_channel_config(master, channel, config, timeout_ms);
}

/* Manual 10.2/11.7: PREOP only, whole card, finite-life storage.
 * No trigger retries: a lost SDO reply may follow an accepted flash write. */
int zlg_ecat_master_pause_pdo(zlg_ecat_master_t *master)
{
    int result;
    if (!master || !master->handle) return ZLG_ECAT_ERR_ARGUMENT;
    result = vendor_call(master, EcatPIDisable((ECAT_HANDLE)master->handle));
    if (result == 0) master->pi_enabled = 0u;
    return result;
}

int zlg_ecat_ft6a_save_eeprom(zlg_ecat_master_t *master, nl_eeprom_result_t *out)
{
    uint16_t before, after;
    uint8_t state, slave, request, factory, error, init;
    uint32_t password = 0x12345678u, locked = 0u;
    uint64_t started;
    int status, cleanup;
    const uint32_t timeout = 1000u;
    if (!master || !master->handle || !out) return ZLG_ECAT_ERR_ARGUMENT;
    status = vendor_call(master, EcatGetMasterState((ECAT_HANDLE)master->handle, &state));
    if (status != 0) return status;
    status = vendor_call(master, EcatGetSlaveState((ECAT_HANDLE)master->handle, master->ft6a_slave_index, &slave));
    if (status != 0) return status;
    if (state != EcatStateP || slave != EcatStateP) return ZLG_ECAT_ERR_NOT_OP;
    status = ft6a_sdo_read(master, 0xF008u, 2u, &before, sizeof(before), timeout);
    if (status != 0) return status;
    out->counter_before = before;
    status = ft6a_sdo_read(master, 0xF008u, 4u, &request, sizeof(request), timeout);
    if (status != 0) return status;
    if (request != 0u) return ZLG_ECAT_ERR_BUSY; /* Never retrigger an in-progress/unknown save. */
    status = ft6a_sdo_read(master, 0xF008u, 6u, &init, sizeof(init), timeout);
    if (status != 0) return status;
    out->initialization_error = init;
    if (init != 0u) return ZLG_ECAT_ERR_VERIFY;
    status = ft6a_sdo_write(master, 0xF008u, 1u, &password, sizeof(password), timeout);
    if (status != 0) goto lock_code;
    /* Include the user-config boot selection before the save edge. */
    status = ft6a_sdo_write_u8_verified(master, 0xF008u, 3u, 0u, timeout);
    if (status != 0) goto lock_code;
    out->load_factory_default = 0u;
    request = 1u;
    out->attempted = 1u; /* Set BEFORE the write, including timeout/uncertain replies. */
    status = ft6a_sdo_write(master, 0xF008u, 4u, &request, sizeof(request), timeout);
    if (status != 0) goto lock_code;
    started = monotonic_time_ns();
    do {
        status = ft6a_sdo_read(master, 0xF008u, 5u, &error, sizeof(error), timeout);
        if (status != 0) goto lock_code;
        out->save_error = error;
        status = ft6a_sdo_read(master, 0xF008u, 6u, &init, sizeof(init), timeout);
        if (status != 0) goto lock_code;
        out->initialization_error = init;
        if (error != 0u || init != 0u) { status = ZLG_ECAT_ERR_VERIFY; goto lock_code; }
        status = ft6a_sdo_read(master, 0xF008u, 2u, &after, sizeof(after), timeout);
        if (status != 0) goto lock_code;
        out->counter_after = after;
        if (after != before) break;
        sleep_ms(20u);
    } while (monotonic_time_ns() - started < 5000000000ull);
    if (after == before) { status = ZLG_ECAT_ERR_VERIFY; goto lock_code; }
    status = ft6a_sdo_read(master, 0xF008u, 5u, &error, sizeof(error), timeout);
    if (status != 0) goto lock_code;
    out->save_error = error;
    status = ft6a_sdo_read(master, 0xF008u, 6u, &init, sizeof(init), timeout);
    if (status != 0) goto lock_code;
    out->initialization_error = init;
    if (error != 0u || init != 0u) { status = ZLG_ECAT_ERR_VERIFY; goto lock_code; }
    status = ft6a_sdo_read(master, 0xF008u, 3u, &factory, sizeof(factory), timeout);
    if (status != 0) goto lock_code;
    out->load_factory_default = factory;
    if (factory != 0u) { status = ZLG_ECAT_ERR_VERIFY; goto lock_code; }
    out->saved = 1u;
    /* Rearm only AFTER verified completion; FALSE cannot trigger another save. */
    status = ft6a_sdo_write_u8_verified(master, 0xF008u, 4u, 0u, timeout);
lock_code:
    out->vendor_error = master->last_vendor_error;
    /* An uncertain trigger may still be executing: leave its controls untouched. */
    if (!out->attempted || out->saved) {
        cleanup = ft6a_sdo_write(master, 0xF008u, 1u, &locked, sizeof(locked), timeout);
        if (status == 0 && cleanup != 0) { status = cleanup; out->vendor_error = master->last_vendor_error; }
    }
    return status;
}

int zlg_ecat_ft6a_zero_channel(zlg_ecat_master_t *master,
                               uint8_t channel, uint32_t timeout_ms)
{
    uint8_t asserted = 1u;
    uint8_t deasserted = 0u;
    uint8_t readback = 0u;
    uint16_t index;
    int32_t first_vendor_error;
    int first_status;
    int second_status;

    if (master == NULL || master->handle == NULL ||
        channel >= FT6A_CHANNEL_COUNT) {
        return ZLG_ECAT_ERR_ARGUMENT;
    }

    index = ft6a_channel_sdo_index(channel);
    first_status = ft6a_sdo_write(master, index, 2u, &asserted,
                                  sizeof(asserted), timeout_ms);
    if (first_status == ZLG_ECAT_OK) {
        first_status = ft6a_sdo_read(master, index, 2u, &readback,
                                     sizeof(readback), timeout_ms);
    }
    if (first_status == ZLG_ECAT_OK && readback != 0u && readback != 1u) {
        first_status = ZLG_ECAT_ERR_VERIFY;
    }
    first_vendor_error = master->last_vendor_error;
    second_status = ft6a_sdo_write_u8_verified(master, index, 2u, deasserted,
                                               timeout_ms);
    if (first_status != ZLG_ECAT_OK) {
        master->last_vendor_error = first_vendor_error;
        return first_status;
    }
    return second_status;
}

void zlg_ecat_master_close(zlg_ecat_master_t *master)
{
    int32_t last_vendor_error;
#ifdef _WIN32
    HANDLE ownership_mutex;
#endif

    if (master == NULL) {
        return;
    }
    last_vendor_error = master->last_vendor_error;
#ifdef _WIN32
    ownership_mutex = (HANDLE)master->ownership_mutex;
#endif
    if (master->pi_enabled && master->handle != NULL) {
        EcatPIDisable((ECAT_HANDLE)master->handle);
    }
    if (master->bus_started && master->handle != NULL) {
        EcatBusStop((ECAT_HANDLE)master->handle);
    }
    if (master->handle != NULL) {
        EcatClose((ECAT_HANDLE)master->handle);
    }
#ifdef _WIN32
    if (ownership_mutex != NULL) {
        ReleaseMutex(ownership_mutex);
        CloseHandle(ownership_mutex);
    }
#endif
    zlg_ecat_master_init(master);
    master->last_vendor_error = last_vendor_error;
}
