#ifndef MOCK_PCI_ZECM_H
#define MOCK_PCI_ZECM_H

#include <stdbool.h>
#include <stdint.h>

typedef void *ECAT_HANDLE;

typedef struct {
    uint32_t u32MainCycle;
    uint32_t u32MailboxCycle;
    uint32_t u32PIOutputByteSize;
    uint32_t u32PIInputByteSize;
} ECAT_ENI_INFO;

typedef struct {
    uint32_t u32Vendor;
    uint32_t u32ProductCode;
    uint32_t u32SN;
    uint32_t u32Revision;
    uint32_t u32DevType;
    uint32_t u32Alias;
    uint32_t u32PIOutputsBitSize;
    uint32_t u32PIInputsBitSize;
    uint32_t u32Res[6];
} ECAT_SLAVE_INFO;

enum {
    PI_AREA_LOCAL_OUTPUT = 0,
    PI_AREA_LOCAL_INPUT = 1
};

enum {
    EcatStateNotSet = 0,
    EcatStateI = 1,
    EcatStateP = 2,
    EcatStateO = 8,
    EcatStateMask = 15,
    EcatStateErrorFlag = 16
};

enum {
    ECAT_S_NOITEMS = 2,
    ECAT_S_TIMEOUT = 5,
    ECAT_S_AGAIN = 9,
    ECAT_E_QUEUE_NO_ITEMS = 32881
};

int32_t EcatOpen(ECAT_HANDLE *handle, const char *board, uint32_t channel);
int32_t EcatClose(ECAT_HANDLE handle);
int32_t EcatBusRun(ECAT_HANDLE handle, const char *eni_path);
int32_t EcatBusStop(ECAT_HANDLE handle);
int32_t EcatGetEniInfo(ECAT_HANDLE handle, ECAT_ENI_INFO *info);
int32_t EcatGetSlaveCount(ECAT_HANDLE handle, uint16_t *count);
int32_t EcatGetSlaveInfo(ECAT_HANDLE handle, uint16_t index,
                         ECAT_SLAVE_INFO *info);
int32_t EcatSlavePIGetRange(ECAT_HANDLE handle, uint32_t area,
                            uint32_t index, uint32_t *offset,
                            uint32_t *length);
int32_t EcatPINMap(ECAT_HANDLE handle, uint32_t area, void **data);
int32_t EcatRequestMasterState(ECAT_HANDLE handle, uint8_t state);
int32_t EcatGetMasterState(ECAT_HANDLE handle, uint8_t *state);
int32_t EcatGetSlaveALStatusCode(ECAT_HANDLE handle, uint16_t index, uint16_t *code);
int32_t EcatGetSlaveState(ECAT_HANDLE handle, uint16_t index, uint8_t *state);
int32_t EcatPIEnable(ECAT_HANDLE handle);
int32_t EcatPIDisable(ECAT_HANDLE handle);
int32_t EcatPIInputQueuePop(ECAT_HANDLE handle, bool clear_remain,
                            uint32_t timeout_ms);
int32_t EcatCoeSDODownload(ECAT_HANDLE handle, uint16_t slave_id,
                           uint16_t index, uint8_t subindex,
                           uint32_t data_length, const void *data,
                           uint32_t timeout_ms);
int32_t EcatCoeSDOUpload(ECAT_HANDLE handle, uint16_t slave_id,
                         uint16_t index, uint8_t subindex,
                         uint32_t *data_length, void *data,
                         uint32_t timeout_ms);

#endif
