#ifndef ECAT_ENC4A_H
#define ECAT_ENC4A_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define ENC4A_CHANNEL_COUNT 4u
#define ENC4A_INPUT_PDO_SIZE 40u

typedef struct {
    uint8_t warning;
    uint8_t error;
    uint8_t ready;
    uint8_t crc_error;
    uint8_t cycle_counter;
    uint32_t multiturn_position;
    uint32_t singleturn_position;
} enc4a_channel_data_t;

typedef struct {
    uint64_t timestamp_ns;
    enc4a_channel_data_t channel[ENC4A_CHANNEL_COUNT];
} enc4a_data_t;

typedef void (*enc4a_data_callback_t)(const enc4a_data_t *data, void *user_data);

int enc4a_parse(const uint8_t *pdo, size_t length, uint64_t timestamp_ns,
                 enc4a_data_t *output);

#ifdef __cplusplus
}
#endif

#endif
