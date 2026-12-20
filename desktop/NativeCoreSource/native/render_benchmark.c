/* Offscreen only. No HWND creation, hooks, input, desktop or Shell changes. */
#include "core_render.h"
#include <stdio.h>
#include <string.h>

typedef struct Canvas {HDC dc;HBITMAP bitmap;HGDIOBJ original;DWORD *pixels;} Canvas;
static int canvas_create(Canvas *canvas) {
    ZeroMemory(canvas,sizeof(*canvas));canvas->dc=CreateCompatibleDC(NULL);
    BITMAPINFO info={0};info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth=1280;info.bmiHeader.biHeight=-720;info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;
    canvas->bitmap=CreateDIBSection(NULL,&info,DIB_RGB_COLORS,(void **)&canvas->pixels,NULL,0);
    if(!canvas->dc||!canvas->bitmap)return 0;
    canvas->original=SelectObject(canvas->dc,canvas->bitmap);return 1;
}
static void canvas_reset(Canvas *canvas) {
    GdiFlush();for(int i=0;i<1280*720;i++)canvas->pixels[i]=0x002D2520;
}
static void canvas_destroy(Canvas *canvas) {
    if(canvas->dc&&canvas->original)SelectObject(canvas->dc,canvas->original);
    if(canvas->bitmap)DeleteObject(canvas->bitmap);if(canvas->dc)DeleteDC(canvas->dc);
}
/* Compare the same original artwork with cold rebuilds versus retained DIBs.
   Background restoration is included for both, so repeated alpha is valid. */
static double benchmark(Canvas *canvas,const NdcFrameVisual *frames,int cached,int dirty,int loops) {
    LARGE_INTEGER frequency,start,end;QueryPerformanceFrequency(&frequency);
    int saved=SaveDC(canvas->dc);
    if(dirty)IntersectClipRect(canvas->dc,15,15,200,130);
    SetDCBrushColor(canvas->dc,RGB(32,37,45));RECT complete={0,0,1280,720};
    QueryPerformanceCounter(&start);
    for(int i=0;i<loops;i++) {
        FillRect(canvas->dc,&complete,(HBRUSH)GetStockObject(DC_BRUSH));
        if(!cached)ndc_render_cleanup();
        ndc_paint_frames(canvas->dc,frames,3,32);
        GdiFlush();
    }
    QueryPerformanceCounter(&end);RestoreDC(canvas->dc,saved);
    return (double)(end.QuadPart-start.QuadPart)*1000000.0/(double)frequency.QuadPart/(double)loops;
}
int main(void) {
    Canvas reference={0},optimized={0};
    if(!canvas_create(&reference)||!canvas_create(&optimized)) {
        printf("{\"error\":\"offscreen GDI unavailable\",\"win32Error\":%lu}\n",GetLastError());return 2;
    }
    NdcFrameVisual frames[3]={
        {1,{20,20,380,260},RGB(36,73,89),L"Frame one"},
        {2,{420,40,740,320},RGB(48,69,80),L"Frame two"},
        {3,{100,350,550,530},RGB(53,74,91),L"Frame three"}
    };
    canvas_reset(&reference);canvas_reset(&optimized);
    ndc_paint_frames(reference.dc,frames,3,32);GdiFlush();ndc_render_cleanup();
    ndc_paint_frames(optimized.dc,frames,3,32);GdiFlush();
    int equal=memcmp(reference.pixels,optimized.pixels,1280*720*sizeof(DWORD))==0;
    /* Prime full/complex-clip paths before accounting, because GDI creates
       per-thread clip/font caches lazily on their first use. */
    const int loops=400;
    double baseline=benchmark(&reference,frames,0,0,loops);
    double baseline_dirty=benchmark(&reference,frames,0,1,loops);
    benchmark(&optimized,frames,1,0,20);benchmark(&optimized,frames,1,1,20);
    uint32_t warm_creates=ndc_render_resource_creates();
    DWORD handles_warm=GetGuiResources(GetCurrentProcess(),GR_GDIOBJECTS);
    double cached=benchmark(&optimized,frames,1,0,loops);
    double cached_dirty=benchmark(&optimized,frames,1,1,loops);
    uint32_t after_creates=ndc_render_resource_creates();
    DWORD handles_after=GetGuiResources(GetCurrentProcess(),GR_GDIOBJECTS);
    ndc_render_cleanup();DWORD handles_clean=GetGuiResources(GetCurrentProcess(),GR_GDIOBJECTS);
    printf("{\"offscreenOnly\":true,\"iterationsPerCase\":%d,\"warmupPaints\":40,\"pixelEquality\":%s,"
        "\"coldRebuildFullUs\":%.3f,\"cachedFullUs\":%.3f,\"coldRebuildDirtyUs\":%.3f,\"cachedDirtyUs\":%.3f,"
        "\"cacheResourcesAfterWarmup\":%u,\"cacheResourcesAfter800RetainedPaints\":%u,"
        "\"gdiHandlesWarm\":%lu,\"gdiHandlesAfter\":%lu,\"gdiHandlesAfterCacheCleanup\":%lu}\n",
        loops,equal?"true":"false",baseline,cached,baseline_dirty,cached_dirty,
        warm_creates,after_creates,handles_warm,handles_after,handles_clean);
    canvas_destroy(&reference);canvas_destroy(&optimized);
    return equal&&warm_creates==after_creates&&handles_warm==handles_after?0:1;
}
