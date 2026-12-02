#ifndef SENSOR_CONNECTION_H
#define SENSOR_CONNECTION_H

#include "ecat_enc4a.h"
#include "ecat_ft6a.h"

typedef enum {
    SENSOR_DISCONNECTED = 0,
    SENSOR_WAITING,
    SENSOR_READY,
    SENSOR_WARNING,
    SENSOR_ERROR
} sensor_connection_state_t;

static inline sensor_connection_state_t enc4a_connection_state(
    int master_running, int sensor_seen, const enc4a_channel_data_t *channel)
{
    if (!master_running || !sensor_seen) return SENSOR_DISCONNECTED;
    if (channel->error || channel->crc_error) return SENSOR_ERROR;
    if (channel->warning) return SENSOR_WARNING;
    return channel->ready ? SENSOR_READY : SENSOR_WAITING;
}

static inline sensor_connection_state_t ft6a_connection_state(
    int master_running, int sensor_seen, const ft6a_channel_data_t *channel)
{
    if (!master_running || !sensor_seen) return SENSOR_DISCONNECTED;
    return channel->ready ? SENSOR_READY : SENSOR_WAITING;
}

#endif
