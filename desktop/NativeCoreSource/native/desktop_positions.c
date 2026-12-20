#define COBJMACROS
#define UNICODE
#define _UNICODE
#include <windows.h>
#include <commctrl.h>
#include <exdisp.h>
#include <servprov.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <stdint.h>
#include "desktop_positions.h"

static const GUID clsid_shell_windows={0x9ba05972,0xf6a8,0x11cf,{0xa4,0x42,0,0xa0,0xc9,0x0a,0x8f,0x39}};
static const GUID iid_shell_windows={0x85cb6900,0x4d95,0x11cf,{0x96,0x0c,0,0x80,0xc7,0xf4,0xee,0x85}};
static const GUID iid_service_provider={0x6d5140c1,0x7436,0x11ce,{0x80,0x34,0,0xaa,0,0x60,0x09,0xfa}};
static const GUID sid_top_browser={0x4c96be40,0x915c,0x11cf,{0x99,0xd3,0,0xaa,0,0x4a,0xe8,0x37}};
static const GUID iid_shell_browser={0x000214e2,0,0,{0xc0,0,0,0,0,0,0,0x46}};
static const GUID iid_folder_view={0xcde725b0,0xccc9,0x4519,{0x91,0x7e,0x32,0x5d,0x72,0xfa,0xb4,0xce}};
static const GUID iid_folder_view2={0x1af3a467,0x214f,0x4298,{0x90,0x8e,0x06,0xb0,0x3e,0x0b,0x39,0xf9}};

void ndc_positions_close(NdcDesktopPositions *s) {
    if(!s)return;
    if(s->view2)IFolderView2_Release((IFolderView2 *)s->view2);
    if(s->view)IFolderView_Release((IFolderView *)s->view);
    ZeroMemory(s,sizeof(*s));
}
HRESULT ndc_positions_open(NdcDesktopPositions *s,HWND def_view,HWND list_view) {
    if(!s||GetParent(list_view)!=def_view||GetWindowThreadProcessId(list_view,NULL)!=GetCurrentThreadId())return E_INVALIDARG;
    IShellWindows *windows=NULL;IDispatch *dispatch=NULL;IServiceProvider *provider=NULL;
    IShellBrowser *browser=NULL;IShellView *shell_view=NULL;IFolderView *view=NULL;IFolderView2 *view2=NULL;
    VARIANT location,root;VariantInit(&location);VariantInit(&root);V_VT(&location)=VT_I4;V_I4(&location)=0;
    LONG ignored=0;HWND actual=NULL;
    HRESULT hr=CoCreateInstance(&clsid_shell_windows,NULL,CLSCTX_LOCAL_SERVER,&iid_shell_windows,(void **)&windows);
    if(SUCCEEDED(hr))hr=IShellWindows_FindWindowSW(windows,&location,&root,8,&ignored,1,&dispatch);
    if(SUCCEEDED(hr)&&!dispatch)hr=E_NOINTERFACE;
    if(SUCCEEDED(hr))hr=IDispatch_QueryInterface(dispatch,&iid_service_provider,(void **)&provider);
    if(SUCCEEDED(hr))hr=IServiceProvider_QueryService(provider,&sid_top_browser,&iid_shell_browser,(void **)&browser);
    if(SUCCEEDED(hr))hr=IShellBrowser_QueryActiveShellView(browser,&shell_view);
    if(SUCCEEDED(hr))hr=IShellView_GetWindow(shell_view,&actual);
    if(SUCCEEDED(hr)&&actual!=def_view&&!IsChild(actual,list_view))hr=HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);
    if(SUCCEEDED(hr))hr=IShellView_QueryInterface(shell_view,&iid_folder_view,(void **)&view);
    if(SUCCEEDED(hr))hr=IShellView_QueryInterface(shell_view,&iid_folder_view2,(void **)&view2);
    if(SUCCEEDED(hr)) { ndc_positions_close(s);s->view=view;s->view2=view2;s->def_view=def_view;s->list_view=list_view;s->thread=GetCurrentThreadId();view=NULL;view2=NULL; }
    if(view2)IFolderView2_Release(view2);
    if(view)IFolderView_Release(view);
    if(shell_view)IShellView_Release(shell_view);
    if(browser)IShellBrowser_Release(browser);
    if(provider)IServiceProvider_Release(provider);
    if(dispatch)IDispatch_Release(dispatch);
    if(windows)IShellWindows_Release(windows);
    return hr;
}
static uint64_t item_hash(const YueItem *item) {
    return (uint64_t)(uint32_t)item->reserved[0]|((uint64_t)(uint32_t)item->reserved[1]<<32);
}
static uint64_t pidl_hash(PCUIDLIST_RELATIVE pidl) {
    UINT size=ILGetSize(pidl);const unsigned char *bytes=(const unsigned char *)pidl;
    uint64_t hash=UINT64_C(14695981039346656037);
    for(UINT i=0;i<size;i++){hash^=bytes[i];hash*=UINT64_C(1099511628211);}
    return hash;
}
HRESULT ndc_positions_apply_guarded(NdcDesktopPositions *s,const YueItem *planned,int count,
    const YueItem *previous,int previous_count,int *applied_count,
    BOOL (*still_current)(void *),void *context) {
    if(applied_count)*applied_count=0;
    if(!s||!s->view||!s->view2||GetCurrentThreadId()!=s->thread||!IsWindow(s->list_view)||
       GetParent(s->list_view)!=s->def_view||count<0||count>YUE_MAX_ITEMS||
       previous_count<0||previous_count>YUE_MAX_ITEMS||(count&&!planned)||(previous_count&&!previous))return E_INVALIDARG;
    IFolderView *view=(IFolderView *)s->view;IFolderView2 *view2=(IFolderView2 *)s->view2;
    DWORD flags=0;int total=0;HRESULT hr=IFolderView2_GetCurrentFolderFlags(view2,&flags);
    if(SUCCEEDED(hr)&&(flags&5))hr=HRESULT_FROM_WIN32(ERROR_INVALID_STATE);
    if(SUCCEEDED(hr))hr=IFolderView_ItemCount(view,SVGIO_ALLVIEW,&total);
    if(SUCCEEDED(hr)&&(total!=count||ListView_GetItemCount(s->list_view)!=count))hr=HRESULT_FROM_WIN32(ERROR_RETRY);
    if(FAILED(hr))return hr;
    PITEMID_CHILD *pidls=(PITEMID_CHILD *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,(SIZE_T)(count?count:1)*sizeof(*pidls));
    POINT *points=(POINT *)HeapAlloc(GetProcessHeap(),0,(SIZE_T)(count?count:1)*sizeof(*points));
    if(!pidls||!points){if(pidls)HeapFree(GetProcessHeap(),0,pidls);if(points)HeapFree(GetProcessHeap(),0,points);return E_OUTOFMEMORY;}
    int selected=0;
    for(int i=0;SUCCEEDED(hr)&&i<count;i++)if(planned[i].flags&1) {
        const YueItem *item=&planned[i],*old=NULL;
        if(item->index<0||item->index>=count||!item_hash(item)){hr=E_INVALIDARG;break;}
        for(int j=0;j<i;j++)if((planned[j].flags&1)&&planned[j].index==item->index){hr=E_INVALIDARG;break;}
        for(int j=0;j<previous_count;j++)if(previous[j].index==item->index&&item_hash(&previous[j])==item_hash(item)){old=&previous[j];break;}
        if(FAILED(hr))break;
        if(!old){hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}
        hr=IFolderView_Item(view,item->index,&pidls[selected]);
        if(SUCCEEDED(hr)&&(!pidls[selected]||pidl_hash(pidls[selected])!=item_hash(item)))hr=HRESULT_FROM_WIN32(ERROR_RETRY);
        if(FAILED(hr))break;
        POINT before={0};hr=IFolderView_GetItemPosition(view,pidls[selected],&before);
        if(SUCCEEDED(hr)&&(before.x!=old->x||before.y!=old->y))hr=HRESULT_FROM_WIN32(ERROR_RETRY);
        if(FAILED(hr))break;
        points[selected].x=item->x;points[selected].y=item->y;selected++;
    }
    if(SUCCEEDED(hr)&&still_current&&!still_current(context))hr=E_ABORT;
    if(SUCCEEDED(hr)&&selected)hr=IFolderView_SelectAndPositionItems(view,(UINT)selected,(PCUITEMID_CHILD_ARRAY)pidls,points,0xc0000080u);
    if(SUCCEEDED(hr))for(int i=0;i<selected;i++) {
        POINT actual={0};hr=IFolderView_GetItemPosition(view,pidls[i],&actual);
        if(FAILED(hr))break;
        if(actual.x!=points[i].x||actual.y!=points[i].y){hr=HRESULT_FROM_WIN32(ERROR_PARTIAL_COPY);break;}
    }
    for(int i=0;i<count;i++)if(pidls[i])CoTaskMemFree(pidls[i]);
    HeapFree(GetProcessHeap(),0,pidls);HeapFree(GetProcessHeap(),0,points);
    if(SUCCEEDED(hr)&&applied_count)*applied_count=selected;
    return hr;
}
HRESULT ndc_positions_apply(NdcDesktopPositions *s,const YueItem *planned,int count,
    const YueItem *previous,int previous_count,int *applied_count) {
    return ndc_positions_apply_guarded(s,planned,count,previous,previous_count,applied_count,NULL,NULL);
}
