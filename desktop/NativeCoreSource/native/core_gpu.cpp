#define WIN32_LEAN_AND_MEAN
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include "core_gpu.h"
#include <d3d11.h>
#include <dxgi1_2.h>
#include <d2d1_1.h>
#include <dwrite.h>
#include <dcomp.h>
#include <string.h>

template<class T> static void release(T *&value) {if(value){value->Release();value=nullptr;}}
static const WCHAR GPU_CLASS[]=L"Yue.NativeDesktopCore.GpuSurface.v1";
static void (*callback_enter)(void),(*callback_leave)(void);
static LONG operation_depth;
static bool cleanup_requested;
struct GpuOperation {
    GpuOperation(){operation_depth++;}
    ~GpuOperation(){operation_depth--;}
};
static struct GpuState {
    HINSTANCE module;HWND window,parent,list_view;ATOM window_class;
    bool visible,overlay,shown,positioned;
    POINT origin;
    ID3D11Device *d3d;ID3D11DeviceContext *d3d_context;IDXGIDevice *dxgi;
    IDXGIAdapter *adapter;IDXGIFactory2 *dxgi_factory;IDXGISwapChain1 *swap;
    ID2D1Factory1 *d2d_factory;ID2D1Device *d2d_device;ID2D1DeviceContext *draw;
    ID2D1Bitmap1 *bitmap;ID2D1SolidColorBrush *brush;
    IDWriteFactory *write_factory;IDWriteTextFormat *text;
    IDCompositionDevice *composition;IDCompositionTarget *target;IDCompositionVisual *visual;
    ID3D11Texture2D *readback;
    bool readback_enabled;
    DWORD ui_thread;HRGN region;
    NdcGpuStatus status;
} gpu;

static LRESULT gpu_message(HWND window,UINT message,WPARAM wp,LPARAM lp) {
    if(message==WM_NCDESTROY&&gpu.window==window) {
        gpu.window=nullptr;gpu.status.window=0;gpu.shown=false;gpu.status.active=0;
    }
    if(message==WM_NCHITTEST)return HTTRANSPARENT;
    if(message==WM_MOUSEACTIVATE)return MA_NOACTIVATE;
    if(message==WM_ERASEBKGND)return 1;
    if(message==WM_PAINT){PAINTSTRUCT paint;BeginPaint(window,&paint);EndPaint(window,&paint);return 0;}
    return DefWindowProcW(window,message,wp,lp);
}
static LRESULT CALLBACK gpu_window(HWND window,UINT message,WPARAM wp,LPARAM lp) {
    if(callback_enter)callback_enter();
    LRESULT result=gpu_message(window,message,wp,lp);
    if(callback_leave)callback_leave();
    return result;
}
extern "C" void ndc_gpu_lifetime_callbacks(void (*enter)(void),void (*leave)(void)) {
    callback_enter=enter;callback_leave=leave;
}
static HRESULT recorded(HRESULT result) {
    gpu.status.last_result=(int32_t)result;
    if(FAILED(result)) {
        if(gpu.d3d)gpu.status.removed_reason=(int32_t)gpu.d3d->GetDeviceRemovedReason();
        if(IsWindow(gpu.window))ShowWindow(gpu.window,SW_HIDE);
        gpu.shown=false;
    }
    return result;
}
static D2D1_COLOR_F color(COLORREF rgb,float alpha) {
    D2D1_COLOR_F result={(float)GetRValue(rgb)/255.0f,(float)GetGValue(rgb)/255.0f,
        (float)GetBValue(rgb)/255.0f,alpha};return result;
}
static D2D1_RECT_F rectangle(NdcRect value) {
    D2D1_RECT_F result={(float)value.left,(float)value.top,(float)value.right,(float)value.bottom};return result;
}
static HRESULT target_bitmap(void) {
    IDXGISurface *surface=nullptr;
    HRESULT result=gpu.swap->GetBuffer(0,__uuidof(IDXGISurface),(void **)&surface);
    if(SUCCEEDED(result)) {
        D2D1_BITMAP_PROPERTIES1 properties={};
        properties.pixelFormat.format=DXGI_FORMAT_B8G8R8A8_UNORM;
        properties.pixelFormat.alphaMode=D2D1_ALPHA_MODE_PREMULTIPLIED;
        properties.dpiX=96;properties.dpiY=96;
        properties.bitmapOptions=D2D1_BITMAP_OPTIONS_TARGET|D2D1_BITMAP_OPTIONS_CANNOT_DRAW;
        result=gpu.draw->CreateBitmapFromDxgiSurface(surface,&properties,&gpu.bitmap);
    }
    release(surface);
    if(SUCCEEDED(result))gpu.draw->SetTarget(gpu.bitmap);
    return result;
}
static HRESULT layout_surface(void) {
    if(!IsWindow(gpu.window)||!IsWindow(gpu.list_view))return HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    RECT bounds;if(!GetClientRect(gpu.list_view,&bounds))return HRESULT_FROM_WIN32(GetLastError());
    POINT origin={0,0};MapWindowPoints(gpu.list_view,gpu.parent,&origin,1);
    UINT width=(UINT)(bounds.right>0?bounds.right:1),height=(UINT)(bounds.bottom>0?bounds.bottom:1);
    if(!gpu.positioned||origin.x!=gpu.origin.x||origin.y!=gpu.origin.y||width!=gpu.status.width||height!=gpu.status.height) {
        if(!SetWindowPos(gpu.window,gpu.overlay?HWND_TOP:gpu.list_view,origin.x,origin.y,(int)width,(int)height,
            SWP_NOACTIVATE))return HRESULT_FROM_WIN32(GetLastError());
        gpu.positioned=true;gpu.origin=origin;
    }
    if(width==gpu.status.width&&height==gpu.status.height)return S_OK;
    gpu.draw->SetTarget(nullptr);release(gpu.bitmap);release(gpu.readback);
    HRESULT result=gpu.swap->ResizeBuffers(0,width,height,DXGI_FORMAT_UNKNOWN,0);
    if(SUCCEEDED(result))result=target_bitmap();
    if(SUCCEEDED(result)){gpu.status.width=width;gpu.status.height=height;}
    return result;
}
extern "C" BOOL ndc_gpu_cleanup(void) {
    gpu.status.active=0;
    if(operation_depth){cleanup_requested=true;return FALSE;}
    cleanup_requested=false;
    if((gpu.window||gpu.window_class)&&gpu.ui_thread!=GetCurrentThreadId())return FALSE;
    if(IsWindow(gpu.window)) {
        WCHAR name[96]={};DWORD owner=0;
        DWORD thread=GetWindowThreadProcessId(gpu.window,&owner);
        GetClassNameW(gpu.window,name,96);
        if(owner!=GetCurrentProcessId()||thread!=gpu.ui_thread||lstrcmpW(name,GPU_CLASS)!=0||
            (HINSTANCE)GetWindowLongPtrW(gpu.window,GWLP_HINSTANCE)!=gpu.module)return FALSE;
        DestroyWindow(gpu.window);
    }
    if(IsWindow(gpu.window))return FALSE;
    gpu.window=nullptr;gpu.status.window=0;
    if(gpu.window_class) {
        if(!UnregisterClassW(GPU_CLASS,gpu.module)) {
            WNDCLASSEXW existing={};existing.cbSize=sizeof(existing);
            SetLastError(ERROR_SUCCESS);
            if(GetClassInfoExW(gpu.module,GPU_CLASS,&existing)||GetLastError()!=ERROR_CLASS_DOES_NOT_EXIST)return FALSE;
        }
        gpu.window_class=0;
    }
    if(gpu.target)gpu.target->SetRoot(nullptr);
    if(gpu.visual)gpu.visual->SetContent(nullptr);
    if(gpu.composition)gpu.composition->Commit();
    if(gpu.draw)gpu.draw->SetTarget(nullptr);
    release(gpu.readback);release(gpu.text);release(gpu.write_factory);release(gpu.brush);release(gpu.bitmap);
    release(gpu.draw);release(gpu.d2d_device);release(gpu.d2d_factory);
    release(gpu.visual);release(gpu.target);release(gpu.composition);release(gpu.swap);
    release(gpu.dxgi_factory);release(gpu.adapter);release(gpu.dxgi);
    release(gpu.d3d_context);release(gpu.d3d);
    if(gpu.region)DeleteObject(gpu.region);
    gpu.region=nullptr;return TRUE;
}
extern "C" HRESULT ndc_gpu_initialize(HINSTANCE module,HWND parent,HWND list_view,BOOL overlay,BOOL visible) {
    if(gpu.status.active)return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
    if(!ndc_gpu_cleanup())return HRESULT_FROM_WIN32(ERROR_BUSY);
    ZeroMemory(&gpu,sizeof(gpu));gpu.ui_thread=GetCurrentThreadId();operation_depth++;
    gpu.module=module;gpu.parent=parent;gpu.list_view=list_view;gpu.overlay=overlay!=FALSE;gpu.visible=visible!=FALSE;
    gpu.status.overlay=overlay?1u:0u;
    DWORD owner=0,list_owner=0;DWORD thread=GetWindowThreadProcessId(parent,&owner);
    DWORD list_thread=GetWindowThreadProcessId(list_view,&list_owner);
    HRESULT result=(IsWindow(parent)&&IsWindow(list_view)&&owner==GetCurrentProcessId()&&
        list_owner==owner&&thread==GetCurrentThreadId()&&list_thread==thread&&GetParent(list_view)==parent)?S_OK:E_ACCESSDENIED;
    D3D_FEATURE_LEVEL level={};
    if(SUCCEEDED(result))result=D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,D3D11_SDK_VERSION,&gpu.d3d,&level,&gpu.d3d_context);
    gpu.status.feature_level=(uint32_t)level;
    if(SUCCEEDED(result))result=gpu.d3d->QueryInterface(__uuidof(IDXGIDevice),(void **)&gpu.dxgi);
    if(SUCCEEDED(result))result=gpu.dxgi->GetAdapter(&gpu.adapter);
    if(SUCCEEDED(result)) {
        DXGI_ADAPTER_DESC description={};result=gpu.adapter->GetDesc(&description);
        if(SUCCEEDED(result)) {
            gpu.status.vendor_id=description.VendorId;gpu.status.device_id=description.DeviceId;
            CopyMemory(gpu.status.adapter,description.Description,sizeof(gpu.status.adapter));
            gpu.status.adapter[127]=0;
            /* Microsoft Basic Render Driver is never advertised as hardware. */
            if(description.VendorId==0x1414&&description.DeviceId==0x008c)result=DXGI_ERROR_UNSUPPORTED;
            else gpu.status.hardware=1;
        }
    }
    if(SUCCEEDED(result))result=gpu.adapter->GetParent(__uuidof(IDXGIFactory2),(void **)&gpu.dxgi_factory);
    D2D1_FACTORY_OPTIONS factory_options={};
    if(SUCCEEDED(result))result=D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED,
        __uuidof(ID2D1Factory1),&factory_options,(void **)&gpu.d2d_factory);
    if(SUCCEEDED(result))result=gpu.d2d_factory->CreateDevice(gpu.dxgi,&gpu.d2d_device);
    if(SUCCEEDED(result))result=gpu.d2d_device->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE,&gpu.draw);
    if(SUCCEEDED(result)) {
        D2D1_COLOR_F white={1,1,1,1};result=gpu.draw->CreateSolidColorBrush(white,&gpu.brush);
    }
    if(SUCCEEDED(result))result=DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED,__uuidof(IDWriteFactory),
        (IUnknown **)&gpu.write_factory);
    if(SUCCEEDED(result))result=gpu.write_factory->CreateTextFormat(L"Segoe UI",nullptr,DWRITE_FONT_WEIGHT_NORMAL,
        DWRITE_FONT_STYLE_NORMAL,DWRITE_FONT_STRETCH_NORMAL,13.0f,L"zh-tw",&gpu.text);
    if(SUCCEEDED(result)) {
        gpu.text->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        gpu.text->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        WNDCLASSEXW window_class={};window_class.cbSize=sizeof(window_class);
        window_class.hInstance=module;window_class.lpfnWndProc=gpu_window;window_class.lpszClassName=GPU_CLASS;
        gpu.window_class=RegisterClassExW(&window_class);
        if(!gpu.window_class)result=HRESULT_FROM_WIN32(GetLastError());
    }
    if(SUCCEEDED(result)) {
        gpu.window=CreateWindowExW(WS_EX_NOREDIRECTIONBITMAP|WS_EX_TRANSPARENT|WS_EX_NOACTIVATE,
            GPU_CLASS,L"",WS_CHILD|WS_CLIPSIBLINGS,0,0,1,1,parent,nullptr,module,nullptr);
        if(!gpu.window)result=HRESULT_FROM_WIN32(GetLastError());
        else gpu.status.window=(uintptr_t)gpu.window;
    }
    if(SUCCEEDED(result)) {
        RECT bounds;GetClientRect(list_view,&bounds);
        DXGI_SWAP_CHAIN_DESC1 description={};
        description.Width=(UINT)(bounds.right>0?bounds.right:1);description.Height=(UINT)(bounds.bottom>0?bounds.bottom:1);
        description.Format=DXGI_FORMAT_B8G8R8A8_UNORM;description.SampleDesc.Count=1;
        description.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;description.BufferCount=2;
        description.Scaling=DXGI_SCALING_STRETCH;description.SwapEffect=DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        description.AlphaMode=DXGI_ALPHA_MODE_PREMULTIPLIED;
        result=gpu.dxgi_factory->CreateSwapChainForComposition(gpu.d3d,&description,nullptr,&gpu.swap);
        if(SUCCEEDED(result)) {gpu.status.width=description.Width;gpu.status.height=description.Height;}
    }
    if(SUCCEEDED(result))result=target_bitmap();
    if(SUCCEEDED(result))result=DCompositionCreateDevice(gpu.dxgi,__uuidof(IDCompositionDevice),(void **)&gpu.composition);
    if(SUCCEEDED(result))result=gpu.composition->CreateTargetForHwnd(gpu.window,TRUE,&gpu.target);
    if(SUCCEEDED(result))result=gpu.composition->CreateVisual(&gpu.visual);
    if(SUCCEEDED(result))result=gpu.visual->SetContent(gpu.swap);
    if(SUCCEEDED(result))result=gpu.target->SetRoot(gpu.visual);
    if(SUCCEEDED(result))result=gpu.composition->Commit();
    if(SUCCEEDED(result))result=layout_surface();
    if(cleanup_requested)result=E_ABORT;
    gpu.status.initialization_result=(int32_t)result;recorded(result);
    if(SUCCEEDED(result))gpu.status.active=1;
    operation_depth--;
    if(FAILED(result))ndc_gpu_cleanup();
    return result;
}
extern "C" BOOL ndc_gpu_active(void){return gpu.status.active?TRUE:FALSE;}
extern "C" void ndc_gpu_status(NdcGpuStatus *status){if(status)*status=gpu.status;}
extern "C" void ndc_gpu_fail(HRESULT result){recorded(result);ndc_gpu_cleanup();}
extern "C" void ndc_gpu_enable_readback(BOOL enabled){gpu.readback_enabled=enabled!=FALSE;}
static HRESULT window_region(const NdcFrameVisual *frames,int count,const NdcRect *preview,
    const RECT *holes,int hole_count,const NdcInsertionMarker *marker) {
    HRGN region=CreateRectRgn(0,0,0,0),part=CreateRectRgn(0,0,0,0);
    if(!region||!part){if(region)DeleteObject(region);if(part)DeleteObject(part);return E_OUTOFMEMORY;}
    int combined=SIMPLEREGION;
    for(int i=0;i<count;i++) {
        NdcRect r=frames[i].client_bounds;
        if(!SetRectRgn(part,r.left,r.top,r.right,r.bottom)||CombineRgn(region,region,part,RGN_OR)==ERROR)combined=ERROR;
    }
    if(preview) {
        if(!SetRectRgn(part,preview->left,preview->top,preview->right,preview->bottom)||
            CombineRgn(region,region,part,RGN_OR)==ERROR)combined=ERROR;
    }
    for(int i=0;i<hole_count;i++) {
        const RECT &r=holes[i];
        if(!SetRectRgn(part,r.left,r.top,r.right,r.bottom)||CombineRgn(region,region,part,RGN_DIFF)==ERROR)combined=ERROR;
    }
    if(marker&&marker->active) {
        if(!SetRectRgn(part,marker->x-8,marker->top-4,marker->x+9,marker->bottom+5)||
            CombineRgn(region,region,part,RGN_OR)==ERROR)combined=ERROR;
    }
    DeleteObject(part);
    if(combined==ERROR){DeleteObject(region);return E_FAIL;}
    if(gpu.region&&EqualRgn(gpu.region,region)){DeleteObject(region);return S_OK;}
    HRGN owned=CreateRectRgn(0,0,0,0);
    if(!owned||CombineRgn(owned,region,nullptr,RGN_COPY)==ERROR) {
        if(owned)DeleteObject(owned);DeleteObject(region);return E_OUTOFMEMORY;
    }
    if(!SetWindowRgn(gpu.window,owned,TRUE)) {
        DWORD error=GetLastError();DeleteObject(owned);DeleteObject(region);
        return HRESULT_FROM_WIN32(error?error:ERROR_GEN_FAILURE);
    }
    if(gpu.region)DeleteObject(gpu.region);
    gpu.region=region;return S_OK;
}
static HRESULT capture_backbuffer(void) {
    ID3D11Texture2D *source=nullptr;
    HRESULT result=gpu.swap->GetBuffer(0,__uuidof(ID3D11Texture2D),(void **)&source);
    if(SUCCEEDED(result)&&!gpu.readback) {
        D3D11_TEXTURE2D_DESC description={};source->GetDesc(&description);
        description.Usage=D3D11_USAGE_STAGING;description.BindFlags=0;
        description.CPUAccessFlags=D3D11_CPU_ACCESS_READ;description.MiscFlags=0;
        result=gpu.d3d->CreateTexture2D(&description,nullptr,&gpu.readback);
    }
    if(SUCCEEDED(result))gpu.d3d_context->CopyResource(gpu.readback,source);
    release(source);return result;
}
extern "C" HRESULT ndc_gpu_render(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count) {
    return ndc_gpu_render_insertion(frames,count,title_height,preview,holes,hole_count,nullptr);
}
static void insertion_lines(const NdcInsertionMarker *marker,float width) {
    float x=(float)marker->x+.5f,top=(float)marker->top+.5f,bottom=(float)marker->bottom+.5f;
    gpu.draw->DrawLine(D2D1::Point2F(x,top),D2D1::Point2F(x,bottom),gpu.brush,width);
    gpu.draw->DrawLine(D2D1::Point2F(x-5,top),D2D1::Point2F(x+5,top),gpu.brush,width);
    gpu.draw->DrawLine(D2D1::Point2F(x-5,bottom),D2D1::Point2F(x+5,bottom),gpu.brush,width);
}
extern "C" HRESULT ndc_gpu_render_insertion(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count,const NdcInsertionMarker *marker) {
    return ndc_gpu_render_viewport(frames,count,title_height,preview,holes,hole_count,marker,nullptr,0);
}
extern "C" HRESULT ndc_gpu_render_viewport(const NdcFrameVisual *frames,int count,int title_height,
    const NdcRect *preview,const RECT *holes,int hole_count,const NdcInsertionMarker *marker,const NdcViewport *viewports,int viewport_count) {
    if(viewport_count<0||(!viewports&&viewport_count))return E_INVALIDARG;
    if(!gpu.status.active)return recorded(E_UNEXPECTED);
    if(operation_depth)return HRESULT_FROM_WIN32(ERROR_BUSY);
    GpuOperation operation;
    LARGE_INTEGER frequency,started,finished;QueryPerformanceFrequency(&frequency);QueryPerformanceCounter(&started);
    HRESULT result=layout_surface();if(FAILED(result))return recorded(result);
    gpu.draw->BeginDraw();gpu.draw->SetDpi(96,96);
    D2D1_COLOR_F clear={0,0,0,0};gpu.draw->Clear(clear);gpu.status.clears++;
    gpu.draw->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
    gpu.draw->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    for(int i=0;i<count;i++) {
        NdcRect bounds=frames[i].client_bounds;
        if(bounds.right<=bounds.left||bounds.bottom<=bounds.top)continue;
        D2D1_RECT_F body=rectangle(bounds);
        D2D1_RECT_F title=body;title.bottom=title.top+(float)title_height;
        if(title.bottom>body.bottom)title.bottom=body.bottom;
        unsigned alpha=frames[i].background_alpha>255?255:frames[i].background_alpha;
        if(alpha) {
            D2D1_RECT_F lower=body;lower.top=title.bottom;
            gpu.brush->SetColor(color(frames[i].background,(float)alpha/255.0f));gpu.draw->FillRectangle(lower,gpu.brush);
            gpu.brush->SetColor(color(RGB(12,31,39),(float)alpha/255.0f));gpu.draw->FillRectangle(title,gpu.brush);
        } else {
            gpu.brush->SetColor(color(frames[i].background,205.0f/255.0f));gpu.draw->FillRectangle(body,gpu.brush);
            gpu.brush->SetColor(color(RGB(12,31,39),235.0f/255.0f));gpu.draw->FillRectangle(title,gpu.brush);
        }
        gpu.brush->SetColor(color(RGB(155,214,231),1));
        D2D1_RECT_F outline={body.left+0.5f,body.top+0.5f,body.right-0.5f,body.bottom-0.5f};
        if(outline.right>=outline.left&&outline.bottom>=outline.top)gpu.draw->DrawRectangle(outline,gpu.brush,1);
        if(title.right-title.left>20) {
            title.left+=11;title.right-=9;gpu.brush->SetColor(color(RGB(255,255,255),1));
            size_t length=0;while(length<96&&frames[i].title[length])length++;
            gpu.draw->DrawTextW(frames[i].title,(UINT32)length,gpu.text,title,gpu.brush,D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
    }
    if(preview) {
        gpu.brush->SetColor(color(RGB(79,225,255),1));D2D1_RECT_F bounds=rectangle(*preview);
        bounds.left+=0.5f;bounds.top+=0.5f;bounds.right-=0.5f;bounds.bottom-=0.5f;
        if(bounds.right>=bounds.left&&bounds.bottom>=bounds.top)gpu.draw->DrawRectangle(bounds,gpu.brush,1);
    }
    /* An above-ListView prototype may preserve native icons through explicit
       transparent holes. It never renders or duplicates a desktop icon. */
    gpu.draw->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_COPY);gpu.brush->SetColor(clear);
    for(int i=0;i<hole_count;i++) {
        D2D1_RECT_F hole={(float)holes[i].left,(float)holes[i].top,(float)holes[i].right,(float)holes[i].bottom};
        if(hole.right>hole.left&&hole.bottom>hole.top)gpu.draw->FillRectangle(hole,gpu.brush);
    }
    gpu.status.holes=(uint32_t)(hole_count>0?hole_count:0);
    gpu.draw->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_SOURCE_OVER);
    for(int i=0;i<viewport_count;i++)if(viewports[i].overflow){
        gpu.brush->SetColor(color(RGB(16,24,38),1));gpu.draw->FillRectangle(rectangle(viewports[i].track),gpu.brush);
        gpu.brush->SetColor(color(RGB(224,239,255),1));gpu.draw->FillRectangle(rectangle(viewports[i].thumb),gpu.brush);
        gpu.brush->SetColor(color(RGB(0,0,0),1));gpu.draw->DrawRectangle(rectangle(viewports[i].thumb),gpu.brush,1);
    }
    if(marker&&marker->active) {
        gpu.brush->SetColor(color(RGB(0,0,0),1));insertion_lines(marker,5);
        gpu.brush->SetColor(color(RGB(255,239,65),1));insertion_lines(marker,3);
    }
    result=gpu.draw->EndDraw();
    if(SUCCEEDED(result)&&gpu.readback_enabled)result=capture_backbuffer();
    if(SUCCEEDED(result))result=window_region(frames,count,preview,holes,hole_count,marker);
    if(SUCCEEDED(result)&&(!gpu.status.active||cleanup_requested))result=E_ABORT;
    if(SUCCEEDED(result))result=gpu.swap->Present(0,0);
    if(SUCCEEDED(result)){gpu.status.presents++;result=gpu.composition->Commit();}
    if(SUCCEEDED(result)&&(!gpu.status.active||cleanup_requested))result=E_ABORT;
    if(SUCCEEDED(result)&&gpu.visible&&!gpu.shown) {
        if(!SetWindowPos(gpu.window,gpu.overlay?HWND_TOP:gpu.list_view,0,0,0,0,
            SWP_NOACTIVATE|SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW))result=HRESULT_FROM_WIN32(GetLastError());
        else if(gpu.status.active&&!cleanup_requested)gpu.shown=true;
        else result=E_ABORT;
    }
    QueryPerformanceCounter(&finished);
    if(frequency.QuadPart>0)gpu.status.last_submit_us=(uint64_t)((finished.QuadPart-started.QuadPart)*1000000/frequency.QuadPart);
    return recorded(result);
}
extern "C" HRESULT ndc_gpu_read_pixels(uint32_t *pixels,uint32_t width,uint32_t height) {
    if(!gpu.status.active||!pixels||width!=gpu.status.width||height!=gpu.status.height)return E_INVALIDARG;
    if(operation_depth)return HRESULT_FROM_WIN32(ERROR_BUSY);
    GpuOperation operation;
    if(!gpu.readback_enabled||!gpu.readback)return E_UNEXPECTED;
    HRESULT result=S_OK;
    if(SUCCEEDED(result)) {
        D3D11_MAPPED_SUBRESOURCE mapping={};
        result=gpu.d3d_context->Map(gpu.readback,0,D3D11_MAP_READ,0,&mapping);
        if(SUCCEEDED(result)) {
            for(uint32_t row=0;row<height;row++)CopyMemory(pixels+(size_t)row*width,
                (BYTE *)mapping.pData+(size_t)row*mapping.RowPitch,(size_t)width*4);
            gpu.d3d_context->Unmap(gpu.readback,0);
        }
    }
    return recorded(result);
}
