#include "core_render.h"
#include <limits.h>
#include <string.h>

/* Original artwork. Retained premultiplied DIBs contain the frame only, never
   wallpaper or native icon pixels. Moving changes only the destination. */
enum { FRAME_SLOTS=40, SOLID_SLOTS=8, MAX_AXIS=16384 };
static const uint64_t MAX_CACHE_BYTES=UINT64_C(64)*1024*1024;
typedef struct FrameCache {
    HDC dc;HBITMAP bitmap;HGDIOBJ original;DWORD *pixels;
    uint32_t id,used,background_alpha;int width,height,title_height;
    COLORREF color;WCHAR title[96];uint64_t bytes;
} FrameCache;
typedef struct SolidSource {
    HDC dc;HBITMAP bitmap;HGDIOBJ original;COLORREF color;uint32_t used;
} SolidSource;
static struct {
    FrameCache frames[FRAME_SLOTS];SolidSource solids[SOLID_SLOTS];
    HBRUSH outline;HPEN preview,insertion_border,insertion_core;HFONT font;int font_height;
    uint32_t clock;NdcRenderStats stats;
} cache;

static RECT rect_of(NdcRect value) {
    RECT r={value.left,value.top,value.right,value.bottom};return r;
}
static int valid_object(HGDIOBJ value){return value&&value!=HGDI_ERROR;}
static unsigned mul255(unsigned value,unsigned alpha){return (value*alpha+127)/255;}
static DWORD premultiplied(COLORREF color,unsigned alpha) {
    return (alpha<<24)|(mul255(GetRValue(color),alpha)<<16)|
           (mul255(GetGValue(color),alpha)<<8)|mul255(GetBValue(color),alpha);
}
static DWORD over(DWORD destination,DWORD source) {
    unsigned inverse=255-(source>>24);
    unsigned a=(source>>24)+mul255(destination>>24,inverse);
    unsigned r=((source>>16)&255)+mul255((destination>>16)&255,inverse);
    unsigned g=((source>>8)&255)+mul255((destination>>8)&255,inverse);
    unsigned b=(source&255)+mul255(destination&255,inverse);
    return (a<<24)|(r<<16)|(g<<8)|b;
}
static void release_frame(FrameCache *frame) {
    if(frame->dc&&valid_object(frame->original))SelectObject(frame->dc,frame->original);
    if(frame->bitmap)DeleteObject(frame->bitmap);
    if(frame->dc)DeleteDC(frame->dc);
    if(frame->bytes<=cache.stats.cache_bytes)cache.stats.cache_bytes-=frame->bytes;
    if(frame->dc&&cache.stats.cache_entries)cache.stats.cache_entries--;
    ZeroMemory(frame,sizeof(*frame));
}
static void release_source(SolidSource *source) {
    if(source->dc&&valid_object(source->original))SelectObject(source->dc,source->original);
    if(source->bitmap)DeleteObject(source->bitmap);
    if(source->dc)DeleteDC(source->dc);
    ZeroMemory(source,sizeof(*source));
}
static HBITMAP create_dib(HDC reference,int width,int height,DWORD **pixels) {
    BITMAPINFO info={0};info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth=width;info.bmiHeader.biHeight=-height;
    info.bmiHeader.biPlanes=1;info.bmiHeader.biBitCount=32;info.bmiHeader.biCompression=BI_RGB;
    return CreateDIBSection(reference,&info,DIB_RGB_COLORS,(void **)pixels,NULL,0);
}
static HFONT title_font(int height) {
    if(cache.font&&cache.font_height==height)return cache.font;
    if(cache.font){DeleteObject(cache.font);cache.font=NULL;}
    LOGFONTW description={0};
    HFONT stock=(HFONT)GetStockObject(DEFAULT_GUI_FONT);
    if(!GetObjectW(stock,sizeof(description),&description))return stock;
    description.lfHeight=-MulDiv(13,height,32);
    if(description.lfHeight>-8)description.lfHeight=-8;
    description.lfQuality=ANTIALIASED_QUALITY;
    cache.font=CreateFontIndirectW(&description);cache.font_height=height;
    if(cache.font){cache.stats.resource_creates++;return cache.font;}
    cache.stats.resource_failures++;return stock;
}
static void normalize_title(WCHAR result[96],const WCHAR source[96]) {
    CopyMemory(result,source,95*sizeof(WCHAR));result[95]=0;
    for(int i=0;i<95;i++)if(!result[i]){ZeroMemory(result+i,(96-i)*sizeof(WCHAR));break;}
}
static void draw_text_coverage(FrameCache *frame,HDC reference,int band_height) {
    if(frame->width<=20||band_height<=0||!frame->title[0])return;
    HDC glyph=CreateCompatibleDC(reference);DWORD *pixels=NULL;
    HBITMAP bitmap=glyph?create_dib(reference,frame->width,band_height,&pixels):NULL;
    if(!glyph||!bitmap||!pixels) {
        if(bitmap)DeleteObject(bitmap);if(glyph)DeleteDC(glyph);
        cache.stats.resource_failures++;return;
    }
    HGDIOBJ original=SelectObject(glyph,bitmap);
    if(!valid_object(original)){DeleteObject(bitmap);DeleteDC(glyph);cache.stats.resource_failures++;return;}
    cache.stats.resource_creates+=2;
    ZeroMemory(pixels,(size_t)frame->width*(size_t)band_height*sizeof(DWORD));
    HGDIOBJ prior_font=SelectObject(glyph,title_font(frame->title_height));
    SetBkMode(glyph,TRANSPARENT);SetTextColor(glyph,RGB(255,255,255));
    RECT text={11,0,frame->width-9,band_height};
    DrawTextW(glyph,frame->title,-1,&text,DT_SINGLELINE|DT_VCENTER|DT_END_ELLIPSIS|DT_NOPREFIX);
    GdiFlush();
    for(int y=0;y<band_height;y++)for(int x=0;x<frame->width;x++) {
        DWORD pixel=pixels[(size_t)y*frame->width+x];
        unsigned coverage=(((pixel>>16)&255)+((pixel>>8)&255)+(pixel&255)+1)/3;
        if(coverage) {
            DWORD white=(coverage<<24)|(coverage<<16)|(coverage<<8)|coverage;
            DWORD *target=&frame->pixels[(size_t)y*frame->width+x];*target=over(*target,white);
        }
    }
    if(valid_object(prior_font))SelectObject(glyph,prior_font);
    SelectObject(glyph,original);DeleteObject(bitmap);DeleteDC(glyph);
}
static FrameCache *oldest_frame(const FrameCache *exclude) {
    FrameCache *oldest=NULL;
    for(int i=0;i<FRAME_SLOTS;i++)if(cache.frames[i].dc&& &cache.frames[i]!=exclude&&
        (!oldest||cache.frames[i].used<oldest->used))oldest=&cache.frames[i];
    return oldest;
}
static FrameCache *get_frame(HDC reference,const NdcFrameVisual *visual,int title_height) {
    int64_t width=(int64_t)visual->client_bounds.right-visual->client_bounds.left;
    int64_t height=(int64_t)visual->client_bounds.bottom-visual->client_bounds.top;
    if(width<=0||height<=0||width>MAX_AXIS||height>MAX_AXIS)return NULL;
    uint64_t bytes=(uint64_t)width*(uint64_t)height*4;
    if(bytes>MAX_CACHE_BYTES)return NULL;
    WCHAR title[96];normalize_title(title,visual->title);
    FrameCache *slot=NULL;
    for(int i=0;i<FRAME_SLOTS;i++)if(cache.frames[i].dc&&cache.frames[i].id==visual->id) {
        slot=&cache.frames[i];break;
    }
    if(slot&&slot->width==width&&slot->height==height&&slot->color==visual->background&&
        slot->background_alpha==visual->background_alpha&&
        slot->title_height==title_height&&!memcmp(slot->title,title,sizeof(title))) {
        slot->used=++cache.clock;cache.stats.cache_hits++;return slot;
    }
    if(slot){GdiFlush();release_frame(slot);}
    if(!slot)for(int i=0;i<FRAME_SLOTS;i++)if(!cache.frames[i].dc){slot=&cache.frames[i];break;}
    if(!slot){slot=oldest_frame(NULL);if(!slot)return NULL;GdiFlush();release_frame(slot);cache.stats.cache_evictions++;}
    while(cache.stats.cache_bytes+bytes>MAX_CACHE_BYTES) {
        FrameCache *oldest=oldest_frame(slot);if(!oldest)return NULL;
        GdiFlush();release_frame(oldest);cache.stats.cache_evictions++;
    }
    HDC memory=CreateCompatibleDC(reference);DWORD *pixels=NULL;
    HBITMAP bitmap=memory?create_dib(reference,(int)width,(int)height,&pixels):NULL;
    if(!memory||!bitmap||!pixels) {
        if(bitmap)DeleteObject(bitmap);if(memory)DeleteDC(memory);cache.stats.resource_failures++;return NULL;
    }
    HGDIOBJ original=SelectObject(memory,bitmap);
    if(!valid_object(original)){DeleteObject(bitmap);DeleteDC(memory);cache.stats.resource_failures++;return NULL;}
    slot->dc=memory;slot->bitmap=bitmap;slot->original=original;slot->pixels=pixels;
    slot->id=visual->id;slot->used=++cache.clock;slot->width=(int)width;slot->height=(int)height;
    slot->title_height=title_height;slot->color=visual->background;slot->bytes=bytes;
    slot->background_alpha=visual->background_alpha;
    CopyMemory(slot->title,title,sizeof(title));
    cache.stats.cache_bytes+=bytes;cache.stats.cache_entries++;cache.stats.resource_creates+=2;
    int band=title_height<slot->height?title_height:slot->height;
    unsigned alpha=visual->background_alpha>255?255:visual->background_alpha;
    DWORD body=premultiplied(visual->background,alpha?alpha:205),border=premultiplied(RGB(155,214,231),255);
    DWORD title_color=premultiplied(RGB(12,31,39),alpha?alpha:235);
    for(int y=0;y<slot->height;y++)for(int x=0;x<slot->width;x++) {
        int edge=x==0||y==0||x==slot->width-1||y==slot->height-1;
        DWORD value=edge?border:body;
        /* Explicit alpha is a single layer in each band: over(body,title)
           would compound 10% into 19%. Glyphs and the border stay opaque. */
        slot->pixels[(size_t)y*slot->width+x]=alpha?(edge?border:(y<band?title_color:body)):
            (y<band?over(value,title_color):value);
    }
    draw_text_coverage(slot,reference,band);cache.stats.cache_builds++;return slot;
}
static HDC solid_source(HDC reference,COLORREF color) {
    SolidSource *slot=NULL;
    for(int i=0;i<SOLID_SLOTS;i++) {
        SolidSource *source=&cache.solids[i];
        if(source->dc&&source->color==color){source->used=++cache.clock;return source->dc;}
        if(!slot||!source->dc||(slot->dc&&source->used<slot->used))slot=source;
    }
    if(slot->dc){GdiFlush();release_source(slot);}
    HDC memory=CreateCompatibleDC(reference);DWORD *pixel=NULL;
    HBITMAP bitmap=memory?create_dib(reference,1,1,&pixel):NULL;
    if(!memory||!bitmap||!pixel){if(bitmap)DeleteObject(bitmap);if(memory)DeleteDC(memory);return NULL;}
    HGDIOBJ original=SelectObject(memory,bitmap);
    if(!valid_object(original)){DeleteObject(bitmap);DeleteDC(memory);return NULL;}
    *pixel=premultiplied(color,255);slot->original=original;slot->dc=memory;slot->bitmap=bitmap;
    slot->color=color;slot->used=++cache.clock;cache.stats.resource_creates+=2;return memory;
}
static void blend_fill(HDC target,RECT rectangle,COLORREF color,BYTE alpha) {
    if(rectangle.right<=rectangle.left||rectangle.bottom<=rectangle.top)return;
    HDC source=solid_source(target,color);if(!source){cache.stats.resource_failures++;return;}
    BLENDFUNCTION blend={AC_SRC_OVER,0,alpha,0};
    AlphaBlend(target,rectangle.left,rectangle.top,rectangle.right-rectangle.left,
               rectangle.bottom-rectangle.top,source,0,0,1,1,blend);
}
static void paint_uncached(HDC dc,const NdcFrameVisual *frame,int title_height) {
    RECT body=rect_of(frame->client_bounds);
    RECT title=body;int64_t bottom=(int64_t)title.top+title_height;
    title.bottom=bottom<body.bottom?(LONG)bottom:body.bottom;
    unsigned alpha=frame->background_alpha>255?255:frame->background_alpha;
    if(!cache.outline){cache.outline=CreateSolidBrush(RGB(155,214,231));if(cache.outline)cache.stats.resource_creates++;}
    if(alpha) {
        RECT lower=body;lower.top=title.bottom;
        blend_fill(dc,lower,frame->background,(BYTE)alpha);
        blend_fill(dc,title,RGB(12,31,39),(BYTE)alpha);
        if(cache.outline)FrameRect(dc,&body,cache.outline);
    } else {
        blend_fill(dc,body,frame->background,205);
        if(cache.outline)FrameRect(dc,&body,cache.outline);
        blend_fill(dc,title,RGB(12,31,39),235);
    }
    if(title.right-title.left>20&&title.bottom>title.top) {
        title.left+=11;title.right-=9;WCHAR text[96];normalize_title(text,frame->title);
        SelectObject(dc,title_font(title_height));DrawTextW(dc,text,-1,&title,DT_SINGLELINE|DT_VCENTER|DT_END_ELLIPSIS|DT_NOPREFIX);
    }
    cache.stats.fallback_paints++;
}
uint32_t ndc_render_resource_creates(void){return cache.stats.resource_creates;}
void ndc_render_stats(NdcRenderStats *result){if(result)*result=cache.stats;}
void ndc_render_cleanup(void) {
    GdiFlush();for(int i=0;i<FRAME_SLOTS;i++)release_frame(&cache.frames[i]);
    for(int i=0;i<SOLID_SLOTS;i++)release_source(&cache.solids[i]);
    if(cache.outline)DeleteObject(cache.outline);if(cache.preview)DeleteObject(cache.preview);
    if(cache.insertion_border)DeleteObject(cache.insertion_border);if(cache.insertion_core)DeleteObject(cache.insertion_core);
    if(cache.font)DeleteObject(cache.font);ZeroMemory(&cache,sizeof(cache));
}
void ndc_paint_frames(HDC dc,const NdcFrameVisual *frames,int count,int title_height) {
    if(!dc||count<0||(!frames&&count))return;
    if(title_height<1)title_height=1;if(title_height>512)title_height=512;
    int saved=SaveDC(dc);if(!saved)return;
    SetBkMode(dc,TRANSPARENT);SetTextColor(dc,RGB(255,255,255));
    for(int i=0;i<FRAME_SLOTS;i++)if(cache.frames[i].dc) {
        int present=0;for(int j=0;j<count;j++)if(cache.frames[i].id==frames[j].id){present=1;break;}
        if(!present){GdiFlush();release_frame(&cache.frames[i]);}
    }
    for(int i=0;i<count;i++) {
        RECT body=rect_of(frames[i].client_bounds);
        if((int64_t)body.right-body.left>INT_MAX||(int64_t)body.bottom-body.top>INT_MAX)continue;
        if(body.right<=body.left||body.bottom<=body.top||!RectVisible(dc,&body))continue;
        FrameCache *frame=get_frame(dc,&frames[i],title_height);
        if(frame) {
            BLENDFUNCTION blend={AC_SRC_OVER,0,255,AC_SRC_ALPHA};
            if(AlphaBlend(dc,body.left,body.top,frame->width,frame->height,
                frame->dc,0,0,frame->width,frame->height,blend))cache.stats.composites++;
            else {cache.stats.resource_failures++;paint_uncached(dc,&frames[i],title_height);}
        }else paint_uncached(dc,&frames[i],title_height);
    }
    RestoreDC(dc,saved);
}
void ndc_paint_preview(HDC dc,NdcRect bounds) {
    int saved=SaveDC(dc);if(!saved)return;
    if(!cache.preview){cache.preview=CreatePen(PS_DASH,1,RGB(79,225,255));if(cache.preview)cache.stats.resource_creates++;}
    if(cache.preview)SelectObject(dc,cache.preview);
    SelectObject(dc,GetStockObject(NULL_BRUSH));Rectangle(dc,bounds.left,bounds.top,bounds.right,bounds.bottom);
    RestoreDC(dc,saved);
}
static void insertion_strokes(HDC dc,const NdcInsertionMarker *marker) {
    MoveToEx(dc,marker->x,marker->top,NULL);LineTo(dc,marker->x,marker->bottom+1);
    MoveToEx(dc,marker->x-5,marker->top,NULL);LineTo(dc,marker->x+6,marker->top);
    MoveToEx(dc,marker->x-5,marker->bottom,NULL);LineTo(dc,marker->x+6,marker->bottom);
}
void ndc_paint_insertion(HDC dc,const NdcInsertionMarker *marker) {
    if(!dc||!marker||!marker->active)return;
    int saved=SaveDC(dc);if(!saved)return;
    if(!cache.insertion_border){cache.insertion_border=CreatePen(PS_SOLID,5,RGB(0,0,0));if(cache.insertion_border)cache.stats.resource_creates++;}
    if(!cache.insertion_core){cache.insertion_core=CreatePen(PS_SOLID,3,RGB(255,239,65));if(cache.insertion_core)cache.stats.resource_creates++;}
    if(cache.insertion_border){SelectObject(dc,cache.insertion_border);insertion_strokes(dc,marker);}
    if(cache.insertion_core){SelectObject(dc,cache.insertion_core);insertion_strokes(dc,marker);}
    RestoreDC(dc,saved);
}
void ndc_paint_scrollbar(HDC dc,const NdcViewport *v){
    if(!dc||!v||!v->overflow)return;int saved=SaveDC(dc);if(!saved)return;
    RECT track=rect_of(v->track),thumb=rect_of(v->thumb);HBRUSH brush=(HBRUSH)GetStockObject(DC_BRUSH);
    SetDCBrushColor(dc,RGB(16,24,38));FillRect(dc,&track,brush);
    SetDCBrushColor(dc,RGB(224,239,255));FillRect(dc,&thumb,brush);FrameRect(dc,&thumb,(HBRUSH)GetStockObject(BLACK_BRUSH));RestoreDC(dc,saved);
}
