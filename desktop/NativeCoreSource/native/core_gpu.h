#ifndef YUE_CORE_GPU_H
#define YUE_CORE_GPU_H
#include "core_render.h"
#ifdef __cplusplus
extern "C" {
#endif
typedef struct NdcGpuStatus {
    uint32_t active,hardware,feature_level,vendor_id,device_id;
    int32_t initialization_result,last_result,removed_reason;
    uint32_t width,height,presents,clears,holes,overlay;
    uint64_t last_submit_us;
    WCHAR adapter[128];
    uintptr_t window;
} NdcGpuStatus;
HRESULT ndc_gpu_initialize(HINSTANCE module,HWND parent,HWND list_view,BOOL overlay,BOOL visible);
HRESULT ndc_gpu_render(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count);
HRESULT ndc_gpu_render_insertion(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count,const NdcInsertionMarker *marker);
HRESULT ndc_gpu_render_viewport(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count,const NdcInsertionMarker *marker,const NdcViewport *viewports,int viewport_count);
BOOL ndc_gpu_active(void);
void ndc_gpu_status(NdcGpuStatus *status);
BOOL ndc_gpu_cleanup(void);
void ndc_gpu_lifetime_callbacks(void (*enter)(void),void (*leave)(void));
void ndc_gpu_enable_readback(BOOL enabled);
void ndc_gpu_fail(HRESULT result);
/* Explicit diagnostic only: GPU texture -> CPU staging copy. Not normal paint. */
HRESULT ndc_gpu_read_pixels(uint32_t *pixels,uint32_t width,uint32_t height);
#ifdef __cplusplus
}
#endif
#endif
