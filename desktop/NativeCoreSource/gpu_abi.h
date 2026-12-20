#ifndef YUE_DESKTOP_GPU_ABI_H
#define YUE_DESKTOP_GPU_ABI_H
#include <stdint.h>
#define YUE_GPU_MAGIC 0x59475031u
#define YUE_GPU_ABI 1u
#define YUE_GPU_MAP_BYTES 512u
#define YUE_GPU_MAP_PREFIX L"Local\\YueNativeDesktopCore.Gpu."
#pragma pack(push,1)
typedef struct YueGpuShared {
    uint32_t magic,abi;
    int32_t hostPid;
    volatile int32_t sequence;
    uint8_t status[496];
} YueGpuShared;
#pragma pack(pop)
#endif
