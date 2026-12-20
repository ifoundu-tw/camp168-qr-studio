#ifndef YUE_CORE_RENDER_H
#define YUE_CORE_RENDER_H
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include "core_geometry.h"

typedef struct NdcFrameVisual {
    uint32_t id;
    NdcRect client_bounds;
    COLORREF background;
    WCHAR title[96];
    uint32_t background_alpha; /* 0: legacy R2 body/title; otherwise direct background alpha. */
} NdcFrameVisual;

/* Caller supplies a freshly restored background HDC, on the desktop UI thread.
   Only frames are cached; screen/wallpaper/icon pixels are never captured. */
void ndc_paint_frames(HDC dc,const NdcFrameVisual *frames,int count,int title_height);
void ndc_paint_preview(HDC dc,NdcRect bounds);
void ndc_paint_insertion(HDC dc,const NdcInsertionMarker *marker);
void ndc_paint_scrollbar(HDC dc,const NdcViewport *viewport);
uint32_t ndc_render_resource_creates(void);
typedef struct NdcRenderStats {
    uint32_t cache_builds,cache_hits,cache_evictions,composites;
    uint32_t fallback_paints,resource_failures,cache_entries,resource_creates;
    uint64_t cache_bytes;
} NdcRenderStats;
void ndc_render_stats(NdcRenderStats *result);
void ndc_render_cleanup(void);
#endif
