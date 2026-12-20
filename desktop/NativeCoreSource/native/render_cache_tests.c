/* Owned-memory DIBs only: no desktop, HWND, hooks or input. Tests the rendering
   contract that the native host must implement, not Explorer's live behavior. */
#include "core_render.h"
#include <stdio.h>
#include <string.h>

enum { W=640,H=400,PIXELS=W*H };
typedef struct Canvas {HDC dc;HBITMAP bitmap;HGDIOBJ original;DWORD *pixels;} Canvas;
static int create_canvas(Canvas *canvas) {
    ZeroMemory(canvas,sizeof(*canvas));canvas->dc=CreateCompatibleDC(NULL);
    BITMAPINFO info={0};info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth=W;info.bmiHeader.biHeight=-H;
    info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;info.bmiHeader.biCompression=BI_RGB;
    canvas->bitmap=CreateDIBSection(NULL,&info,DIB_RGB_COLORS,(void **)&canvas->pixels,NULL,0);
    if(!canvas->dc||!canvas->bitmap||!canvas->pixels)return 0;
    canvas->original=SelectObject(canvas->dc,canvas->bitmap);return canvas->original!=NULL&&canvas->original!=HGDI_ERROR;
}
static void destroy_canvas(Canvas *canvas) {
    if(canvas->dc&&canvas->original)SelectObject(canvas->dc,canvas->original);
    if(canvas->bitmap)DeleteObject(canvas->bitmap);if(canvas->dc)DeleteDC(canvas->dc);
}
static DWORD pattern(int x,int y){return 0x00201030^((DWORD)(x%73)<<8)^(DWORD)(y%53);}
static void reset_canvas(Canvas *canvas) {
    GdiFlush();for(int y=0;y<H;y++)for(int x=0;x<W;x++)canvas->pixels[y*W+x]=pattern(x,y);
}
static int differences(const Canvas *a,const Canvas *b) {
    GdiFlush();int result=0;
    for(int i=0;i<PIXELS;i++)if((a->pixels[i]&0xffffff)!=(b->pixels[i]&0xffffff))result++;
    return result;
}
static int within(unsigned actual,unsigned wanted){return actual+2>=wanted&&wanted+2>=actual;}
static int expected_body(DWORD actual,COLORREF color,DWORD original) {
    unsigned want_r=(GetRValue(color)*205+((original>>16)&255)*50+127)/255;
    unsigned want_g=(GetGValue(color)*205+((original>>8)&255)*50+127)/255;
    unsigned want_b=(GetBValue(color)*205+(original&255)*50+127)/255;
    return within((actual>>16)&255,want_r)&&within((actual>>8)&255,want_g)&&within(actual&255,want_b);
}
int main(void) {
    Canvas first={0},second={0};
    if(!create_canvas(&first)||!create_canvas(&second))return 2;
    NdcFrameVisual scene[2]={
        {1,{20,20,220,180},RGB(27,80,123),L"Frame cache"},
        {2,{280,100,540,330},RGB(70,61,40),L"Second frame"}
    };
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);
    ndc_paint_preview(first.dc,(NdcRect){5,5,10,10});
    /* Warm GDI's own stretched AlphaBlend/brush paths before counting. The
       renderer's DeleteObject/DeleteDC calls were also checked separately. */
    NdcFrameVisual warm_wide={99,{0,0,16385,10},RGB(20,60,100),L""};
    ndc_paint_frames(first.dc,&warm_wide,1,32);
    RECT warm_icon={60,80,92,112};HBRUSH warm_brush=CreateSolidBrush(RGB(255,0,255));
    FillRect(first.dc,&warm_icon,warm_brush);DeleteObject(warm_brush);
    ndc_render_cleanup();GdiFlush();
    DWORD handles_before=GetGuiResources(GetCurrentProcess(),GR_GDIOBJECTS);
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);GdiFlush();
    int body_ok=expected_body(first.pixels[70*W+50],scene[0].background,pattern(50,70));
    NdcRenderStats warm={0},moved={0};ndc_render_stats(&warm);
    int original_x=scene[0].client_bounds.left,original_y=scene[0].client_bounds.top;
    for(int i=0;i<240;i++) {
        int x=15+(i*17)%170,y=10+(i*11)%150;
        scene[0].client_bounds=(NdcRect){x,y,x+200,y+160};
        reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);
    }
    ndc_render_stats(&moved);
    int no_move_rebuild=moved.cache_builds==warm.cache_builds&&moved.resource_creates==warm.resource_creates;
    scene[0].client_bounds=(NdcRect){original_x,original_y,original_x+200,original_y+160};
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);GdiFlush();
    ndc_render_cleanup();reset_canvas(&second);ndc_paint_frames(second.dc,scene,2,32);
    int cold_warm_equal=differences(&first,&second)==0;

    /* The native host maps ListView logical coordinates into a DefView HDC.
       Its viewport transform must agree with physically translated geometry. */
    reset_canvas(&first);int saved=SaveDC(first.dc);SetViewportOrgEx(first.dc,17,23,NULL);
    ndc_paint_frames(first.dc,scene,2,32);RestoreDC(first.dc,saved);
    NdcFrameVisual translated[2]={scene[0],scene[1]};
    for(int i=0;i<2;i++) {
        translated[i].client_bounds.left+=17;translated[i].client_bounds.right+=17;
        translated[i].client_bounds.top+=23;translated[i].client_bounds.bottom+=23;
    }
    reset_canvas(&second);ndc_paint_frames(second.dc,translated,2,32);
    int viewport_equal=differences(&first,&second)==0;

    NdcRenderStats before_style={0},after_style={0};ndc_render_stats(&before_style);
    scene[0].background=RGB(150,30,90);lstrcpyW(scene[0].title,L"Changed title");
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);GdiFlush();ndc_render_stats(&after_style);
    int style_changed=after_style.cache_builds==before_style.cache_builds+1&&
        expected_body(first.pixels[70*W+50],scene[0].background,pattern(50,70));
    scene[0].client_bounds.right+=30;scene[0].client_bounds.bottom+=17;
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);
    NdcRenderStats resized={0};ndc_render_stats(&resized);
    int resize_rebuilt=resized.cache_builds==after_style.cache_builds+1;

    /* A retained texture may only touch the supplied dirty clip. */
    reset_canvas(&first);saved=SaveDC(first.dc);IntersectClipRect(first.dc,40,45,90,105);
    ndc_paint_frames(first.dc,scene,2,32);RestoreDC(first.dc,saved);GdiFlush();
    int outside_changed=0;
    for(int y=0;y<H;y++)for(int x=0;x<W;x++)if((x<40||x>=90||y<45||y>=105)&&
        ((first.pixels[y*W+x]&0xffffff)!=pattern(x,y)))outside_changed++;

    /* Simulated native item painting occurs after the background; retain its
       exact pixels. This does not claim a live ListView was exercised. */
    reset_canvas(&first);ndc_paint_frames(first.dc,scene,2,32);
    RECT icon={60,80,92,112};HBRUSH brush=CreateSolidBrush(RGB(255,0,255));
    FillRect(first.dc,&icon,brush);DeleteObject(brush);GdiFlush();
    int icon_preserved=(first.pixels[90*W+70]&0xffffff)==0xff00ff;

    /* An oversized logical frame takes the bounded-memory fallback. */
    NdcFrameVisual wide={3,{0,0,16385,10},RGB(20,60,100),L""};
    reset_canvas(&first);ndc_paint_frames(first.dc,&wide,1,32);GdiFlush();
    NdcRenderStats fallback={0};ndc_render_stats(&fallback);
    int fallback_ok=fallback.fallback_paints>0&&fallback.cache_bytes<=UINT64_C(64)*1024*1024&&
        ((first.pixels[3*W+10]&0xffffff)!=pattern(10,3));
    NdcFrameVisual tiny={4,{2,2,3,3},RGB(20,60,100),L""};
    reset_canvas(&first);ndc_paint_frames(first.dc,&tiny,1,32);GdiFlush();
    int tiny_exact=0;
    for(int y=0;y<H;y++)for(int x=0;x<W;x++)if((first.pixels[y*W+x]&0xffffff)!=pattern(x,y))tiny_exact++;
    ndc_paint_frames(first.dc,NULL,0,32);NdcRenderStats removed={0};ndc_render_stats(&removed);
    int removal_releases=removed.cache_entries==0&&removed.cache_bytes==0;
    ndc_render_cleanup();GdiFlush();DWORD handles_after=GetGuiResources(GetCurrentProcess(),GR_GDIOBJECTS);
    int handles_equal=handles_before==handles_after;
    printf("{\"offscreenOnly\":true,\"liveShellTested\":false,\"moveFrames\":240,"
        "\"warmBuilds\":%u,\"buildsAfterMoves\":%u,\"moveReusesCache\":%s,"
        "\"coldWarmPixelsEqual\":%s,\"bodyAlphaAnalytic\":%s,\"viewportMappingExact\":%s,"
        "\"styleChangeUpdatesPixels\":%s,\"resizeRebuilds\":%s,\"outsideClipChangedPixels\":%d,"
        "\"simulatedItemPaintPreserved\":%s,\"oversizeFallbackVisible\":%s,\"tinyChangedPixels\":%d,"
        "\"removedCacheReleased\":%s,\"gdiHandlesBefore\":%lu,\"gdiHandlesAfterCleanup\":%lu,\"gdiHandlesStable\":%s}\n",
        warm.cache_builds,moved.cache_builds,no_move_rebuild?"true":"false",cold_warm_equal?"true":"false",
        body_ok?"true":"false",viewport_equal?"true":"false",style_changed?"true":"false",resize_rebuilt?"true":"false",
        outside_changed,icon_preserved?"true":"false",fallback_ok?"true":"false",tiny_exact,
        removal_releases?"true":"false",handles_before,handles_after,handles_equal?"true":"false");
    destroy_canvas(&first);destroy_canvas(&second);
    return no_move_rebuild&&cold_warm_equal&&body_ok&&viewport_equal&&style_changed&&resize_rebuilt&&
        !outside_changed&&icon_preserved&&fallback_ok&&tiny_exact==1&&removal_releases&&handles_equal?0:1;
}
