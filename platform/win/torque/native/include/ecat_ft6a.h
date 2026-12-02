#ifndef ECAT_FT6A_H
#define ECAT_FT6A_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define FT6A_CHANNEL_COUNT 6u
#define FT6A_INPUT_PDO_SIZE 36u

enum {
    FT6A_FX = 0,
    FT6A_FY,
    FT6A_FZ,
    FT6A_TX,
    FT6A_TY,
    FT6A_TZ
};

enum {
    FT6A_DECOUPLING_STRUCTURAL = 0,
    FT6A_DECOUPLING_MATRIX = 1
};

typedef struct {
    uint8_t mode;
    float sensitivity;
    float matrix[FT6A_CHANNEL_COUNT];
    float range;
} ft6a_channel_config_t;

typedef struct {
    uint8_t ready;
    uint8_t cycle_counter;
    float value;
} ft6a_channel_data_t;

typedef struct {
    uint64_t timestamp_ns;
    ft6a_channel_data_t channel[FT6A_CHANNEL_COUNT];
} ft6a_data_t;

typedef void (*ft6a_data_callback_t)(const ft6a_data_t *data, void *user_data);

int ft6a_parse(const uint8_t *pdo, size_t length, uint64_t timestamp_ns,
                ft6a_data_t *output);

#ifdef __cplusplus
}
#endif

#endif
