/* Offscreen background/alpha contract test. No HWND, hook, input or Shell calls.
   The base DIB models the fresh background supplied by native background erase;
   it is not a wallpaper capture or an alternative Explorer background source. */
#include "core_render.h"
#include <stdio.h>
#include <string.h>

enum { WIDTH=640,HEIGHT=400,PIXELS=WIDTH*HEIGHT };
typedef struct Canvas {HDC dc;HBITMAP bitmap;HGDIOBJ original;DWORD *pixels;} Canvas;
static int canvas_create(Canvas *canvas) {
    ZeroMemory(canvas,sizeof(*canvas));canvas->dc=CreateCompatibleDC(NULL);
    BITMAPINFO info={0};info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth=WIDTH;info.bmiHeader.biHeight=-HEIGHT;
    info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;
    canvas->bitmap=CreateDIBSection(NULL,&info,DIB_RGB_COLORS,(void **)&canvas->pixels,NULL,0);
    if(!canvas->dc||!canvas->bitmap||!canvas->pixels)return 0;
    canvas->original=SelectObject(canvas->dc,canvas->bitmap);return 1;
}
static void canvas_destroy(Canvas *canvas) {
    if(canvas->dc&&canvas->original)SelectObject(canvas->dc,canvas->original);
    if(canvas->bitmap)DeleteObject(canvas->bitmap);
    if(canvas->dc)DeleteDC(canvas->dc);
}
static int difference(const Canvas *a,const Canvas *b) {
    GdiFlush();int changed=0;
    for(int i=0;i<PIXELS;i++)if((a->pixels[i]&0x00ffffff)!=(b->pixels[i]&0x00ffffff))changed++;
    return changed;
}
static void patterned_base(Canvas *base) {
    GdiFlush();
    for(int y=0;y<HEIGHT;y++)for(int x=0;x<WIDTH;x++) {
        DWORD checker=((x/13+y/17)&1)?0x00251b19:0x001c2933;
        base->pixels[y*WIDTH+x]=checker^((DWORD)(x%61)<<8)^(DWORD)(y%47);
    }
}
static HRGN region_for(NdcRect a,NdcRect b) {
    HRGN first=CreateRectRgn(a.left-3,a.top-3,a.right+3,a.bottom+3);
    HRGN second=CreateRectRgn(b.left-3,b.top-3,b.right+3,b.bottom+3);
    if(!first||!second){if(first)DeleteObject(first);if(second)DeleteObject(second);return NULL;}
    CombineRgn(first,first,second,RGN_OR);DeleteObject(second);return first;
}
static void paint(Canvas *target,const Canvas *base,const NdcFrameVisual *frames,int count,
                  const NdcRect *preview,HRGN dirty,int restore) {
    int saved=SaveDC(target->dc);
    if(dirty)SelectClipRgn(target->dc,dirty);
    if(restore)BitBlt(target->dc,0,0,WIDTH,HEIGHT,base->dc,0,0,SRCCOPY);
    ndc_paint_frames(target->dc,frames,count,32);
    if(preview)ndc_paint_preview(target->dc,*preview);
    RestoreDC(target->dc,saved);GdiFlush();
}
static void expected(Canvas *target,const Canvas *base,const NdcFrameVisual *frames,int count,const NdcRect *preview) {
    paint(target,base,frames,count,preview,NULL,1);
}
int main(void) {
    Canvas base={0},reference={0},dirty={0},negative={0};
    if(!canvas_create(&base)||!canvas_create(&reference)||!canvas_create(&dirty)||!canvas_create(&negative)) {
        printf("{\"error\":\"offscreen GDI unavailable\",\"win32Error\":%lu}\n",GetLastError());return 2;
    }
    patterned_base(&base);
    NdcFrameVisual frames[2]={
        {1,{40,50,300,250},RGB(36,73,89),L"Moving frame"},
        {2,{235,110,540,350},RGB(63,77,58),L"Overlapping frame"}
    };
    expected(&reference,&base,frames,2,NULL);
    expected(&negative,&base,frames,2,NULL);
    HRGN area=region_for(frames[0].client_bounds,frames[1].client_bounds);
    if(!area)return 2;
    paint(&negative,&base,frames,2,NULL,area,0);
    int negative_repeat=difference(&reference,&negative);DeleteObject(area);

    expected(&dirty,&base,frames,2,NULL);
    int failures=0,repeated=0,moved=0,resized=0,previews=0;
    /* Repeat the identical small, partial clip; unchanged alpha must not darken. */
    area=CreateRectRgn(68,73,276,198);if(!area)return 2;
    for(int i=0;i<100;i++) {
        paint(&dirty,&base,frames,2,NULL,area,1);
        if(difference(&reference,&dirty))failures++;
        repeated++;
    }
    DeleteObject(area);

    /* Negative move control retains the vacated opaque outline/alpha body. */
    expected(&negative,&base,frames,2,NULL);
    NdcRect old=frames[0].client_bounds;
    frames[0].client_bounds=(NdcRect){350,15,610,215};
    area=region_for(old,frames[0].client_bounds);if(!area)return 2;
    expected(&reference,&base,frames,2,NULL);
    paint(&negative,&base,frames,2,NULL,area,0);
    int negative_move=difference(&reference,&negative);
    paint(&dirty,&base,frames,2,NULL,area,1);
    if(difference(&reference,&dirty))failures++;
    moved++;DeleteObject(area);

    /* Disjoint and overlapping old/new regions, in both directions. */
    for(int i=0;i<180;i++) {
        old=frames[0].client_bounds;
        int x=15+(i*19)%350,y=10+(i*13)%170;
        frames[0].client_bounds=(NdcRect){x,y,x+260,y+200};
        area=region_for(old,frames[0].client_bounds);if(!area)return 2;
        expected(&reference,&base,frames,2,NULL);
        paint(&dirty,&base,frames,2,NULL,area,1);
        if(difference(&reference,&dirty))failures++;
        moved++;DeleteObject(area);
    }
    NdcRect before_resize=frames[0].client_bounds;
    /* Narrow/tiny frames, title clipping, edge crossings and changing bitmap
       dimensions must erase their previous footprint exactly. */
    for(int i=0;i<90;i++) {
        old=frames[0].client_bounds;
        int x=-25+(i*11)%230,y=-13+(i*7)%160;
        int width=(i%9)?25+(i*17)%330:1;
        int height=(i%11)?10+(i*13)%230:1;
        frames[0].client_bounds=(NdcRect){x,y,x+width,y+height};
        area=region_for(old,frames[0].client_bounds);if(!area)return 2;
        expected(&reference,&base,frames,2,NULL);
        paint(&dirty,&base,frames,2,NULL,area,1);
        if(difference(&reference,&dirty))failures++;
        resized++;DeleteObject(area);
    }
    old=frames[0].client_bounds;frames[0].client_bounds=before_resize;
    area=region_for(old,before_resize);if(!area)return 2;
    expected(&reference,&base,frames,2,NULL);paint(&dirty,&base,frames,2,NULL,area,1);
    int geometry_cancel_ok=difference(&reference,&dirty)==0;DeleteObject(area);
    /* Creation preview also needs its previous dashed outline erased. */
    NdcRect prior={5,5,6,6};
    for(int i=0;i<100;i++) {
        int x=10+(i*23)%450,y=10+(i*11)%280;
        NdcRect preview={x,y,x+((i%3)?80:1),y+((i%7)?40:1)};
        area=region_for(prior,preview);if(!area)return 2;
        expected(&reference,&base,frames,2,&preview);
        paint(&dirty,&base,frames,2,&preview,area,1);
        if(difference(&reference,&dirty))failures++;
        previews++;prior=preview;DeleteObject(area);
    }
    /* Cancellation removes preview, deletion removes only the removed frame. */
    area=region_for(prior,prior);if(!area)return 2;
    expected(&reference,&base,frames,2,NULL);paint(&dirty,&base,frames,2,NULL,area,1);
    int cancel_ok=difference(&reference,&dirty)==0;DeleteObject(area);
    area=region_for(frames[1].client_bounds,frames[1].client_bounds);if(!area)return 2;
    expected(&reference,&base,frames,1,NULL);paint(&dirty,&base,frames,1,NULL,area,1);
    int delete_ok=difference(&reference,&dirty)==0;DeleteObject(area);
    expected(&reference,&base,NULL,0,NULL);paint(&dirty,&base,NULL,0,NULL,NULL,1);
    int detach_ok=difference(&reference,&dirty)==0;

    printf("{\"offscreenOnly\":true,\"nativeShellPipelineTested\":false,"
        "\"negativeWithoutEraseRepeatedChangedPixels\":%d,\"negativeWithoutEraseMoveChangedPixels\":%d,"
        "\"samePartialClipPaints\":%d,\"oldNewRegionMoves\":%d,\"oldNewRegionResizes\":%d,\"previewMoves\":%d,"
        "\"restoredReferenceMismatches\":%d,\"previewCancelExact\":%s,"
        "\"geometryCancelExact\":%s,\"frameDeleteExact\":%s,\"detachBackgroundExact\":%s}\n",
        negative_repeat,negative_move,repeated,moved,resized,previews,failures,
        cancel_ok?"true":"false",geometry_cancel_ok?"true":"false",delete_ok?"true":"false",detach_ok?"true":"false");
    ndc_render_cleanup();canvas_destroy(&base);canvas_destroy(&reference);
    canvas_destroy(&dirty);canvas_destroy(&negative);
    return negative_repeat>0&&negative_move>0&&!failures&&cancel_ok&&geometry_cancel_ok&&delete_ok&&detach_ok?0:1;
}
