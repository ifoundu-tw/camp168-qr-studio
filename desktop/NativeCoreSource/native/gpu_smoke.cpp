/* Hardware-only hidden own-process probe. No Explorer, hook or input. */
#include "core_gpu.h"
#include <objbase.h>
#include <stdio.h>
#include <string.h>

static void json_string(const WCHAR *value) {
    char text[768]={};WideCharToMultiByte(CP_UTF8,0,value,-1,text,(int)sizeof(text),nullptr,nullptr);
    putchar('"');
    for(const unsigned char *p=(const unsigned char *)text;*p;p++) {
        if(*p=='"'||*p=='\\')putchar('\\');
        if(*p>=32)putchar(*p);
    }
    putchar('"');
}
static int nonzero(const uint32_t *pixels,UINT width,RECT area) {
    int count=0;for(LONG y=area.top;y<area.bottom;y++)for(LONG x=area.left;x<area.right;x++)
        if(pixels[(size_t)y*width+(size_t)x])count++;
    return count;
}
int main(void) {
    CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    HWND foreground=GetForegroundWindow();HINSTANCE module=GetModuleHandleW(nullptr);
    HWND parent=CreateWindowExW(WS_EX_NOACTIVATE,L"STATIC",L"",WS_OVERLAPPED,0,0,640,400,nullptr,nullptr,module,nullptr);
    HWND view=CreateWindowExW(0,L"STATIC",L"",WS_CHILD,0,0,640,400,parent,nullptr,module,nullptr);
    HRESULT result=ndc_gpu_initialize(module,parent,view,TRUE,FALSE);
    NdcGpuStatus status={};ndc_gpu_status(&status);
    if(FAILED(result)) {
        printf("{\"hardwareOnly\":true,\"hiddenOwnProcess\":true,\"initializationResult\":%ld,\"adapter\":",(long)result);
        json_string(status.adapter);printf("}\n");ndc_gpu_cleanup();DestroyWindow(parent);CoUninitialize();return 2;
    }
    size_t bytes=(size_t)status.width*status.height*4;
    uint32_t *first=(uint32_t *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes);
    uint32_t *current=(uint32_t *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes);
    if(!first||!current)return 2;
    ndc_gpu_enable_readback(TRUE);
    NdcFrameVisual frame={1,{20,30,180,150},RGB(36,73,89),L"GPU hardware"};
    RECT hole={50,70,82,102};int failures=0;
    result=ndc_gpu_render(&frame,1,32,nullptr,&hole,1);
    if(SUCCEEDED(result))result=ndc_gpu_read_pixels(first,status.width,status.height);
    if(FAILED(result))failures++;
    int alpha_body=(first[(size_t)110*status.width+110]>>24)!=0;
    int transparent_hole=nonzero(first,status.width,hole)==0;
    HRGN actual=CreateRectRgn(0,0,0,0);
    int region_ok=GetWindowRgn((HWND)status.window,actual)!=ERROR&&
        PtInRegion(actual,110,110)&&!PtInRegion(actual,60,80)&&!PtInRegion(actual,300,300);
    DeleteObject(actual);
    for(int i=0;i<40;i++) {
        result=ndc_gpu_render(&frame,1,32,nullptr,&hole,1);
        if(SUCCEEDED(result))result=ndc_gpu_read_pixels(current,status.width,status.height);
        if(FAILED(result)||memcmp(first,current,bytes)!=0)failures++;
    }
    frame.client_bounds={280,140,460,300};
    result=ndc_gpu_render(&frame,1,32,nullptr,&hole,1);
    if(SUCCEEDED(result))result=ndc_gpu_read_pixels(current,status.width,status.height);
    RECT old={20,30,180,150};int vacated_clear=SUCCEEDED(result)&&nonzero(current,status.width,old)==0;
    frame.client_bounds={210,80,211,81};
    result=ndc_gpu_render(&frame,1,32,nullptr,nullptr,0);
    if(SUCCEEDED(result))result=ndc_gpu_read_pixels(current,status.width,status.height);
    int tiny_exact=SUCCEEDED(result)&&current[(size_t)80*status.width+210]!=0&&
        current[(size_t)80*status.width+209]==0&&current[(size_t)81*status.width+210]==0;
    result=ndc_gpu_render(nullptr,0,32,nullptr,nullptr,0);
    if(SUCCEEDED(result))result=ndc_gpu_read_pixels(current,status.width,status.height);
    RECT all={0,0,(LONG)status.width,(LONG)status.height};
    int empty_clear=SUCCEEDED(result)&&nonzero(current,status.width,all)==0;
    ndc_gpu_status(&status);BOOL clean=ndc_gpu_cleanup();
    int no_activation=foreground==GetForegroundWindow();
    printf("{\"hardwareOnly\":true,\"hiddenOwnProcess\":true,\"explorerTouched\":false,\"adapter\":");
    json_string(status.adapter);
    printf(",\"hardware\":%s,\"featureLevel\":%u,\"vendorId\":%u,\"deviceId\":%u,"
        "\"initializationResult\":%d,\"lastResult\":%d,\"removedReason\":%d,"
        "\"presents\":%u,\"transparentClears\":%u,\"repeatedFrames\":40,\"mismatches\":%d,"
        "\"bodyHasAlpha\":%s,\"iconHoleTransparent\":%s,\"actualWindowRegionCorrect\":%s,"
        "\"vacatedFramePixelsClear\":%s,\"onePixelFrameExact\":%s,\"emptySurfaceClear\":%s,"
        "\"windowAndClassCleanup\":%s,\"noActivation\":%s}\n",
        status.hardware?"true":"false",status.feature_level,status.vendor_id,status.device_id,
        status.initialization_result,status.last_result,status.removed_reason,status.presents,status.clears,failures,
        alpha_body?"true":"false",transparent_hole?"true":"false",region_ok?"true":"false",
        vacated_clear?"true":"false",tiny_exact?"true":"false",empty_clear?"true":"false",
        clean?"true":"false",no_activation?"true":"false");
    HeapFree(GetProcessHeap(),0,first);HeapFree(GetProcessHeap(),0,current);
    DestroyWindow(parent);CoUninitialize();
    return !failures&&alpha_body&&transparent_hole&&region_ok&&vacated_clear&&tiny_exact&&empty_clear&&clean&&no_activation?0:1;
}
