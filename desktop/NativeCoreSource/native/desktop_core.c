#define WIN32_LEAN_AND_MEAN
#define UNICODE
#define _UNICODE
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <windows.h>
#include <windowsx.h>
#include <commctrl.h>
#include <stdint.h>
#include <string.h>
#include "../core_abi.h"
#include "core_geometry.h"
#include "core_render.h"
#include "core_gpu.h"
#include "desktop_positions.h"
#include "core_visibility.h"
#include "../gpu_abi.h"

#ifndef YUE_DIAG_QUERY_REDRAW
#define YUE_DIAG_QUERY_REDRAW 8
#endif
#ifndef YUE_TRACE_REDRAW_COUNTS
#define YUE_TRACE_REDRAW_COUNTS 8
#endif
#ifndef YUE_TRACE_REDRAW_STYLE
#define YUE_TRACE_REDRAW_STYLE 9
#endif
#ifndef YUE_FLAG_GPU
#define YUE_FLAG_GPU 2
#endif
#ifndef YUE_DIAG_QUERY_GPU
#define YUE_DIAG_QUERY_GPU 9
#endif
#ifndef YUE_FLAG_BOOTSTRAP_REMOVED
#define YUE_FLAG_BOOTSTRAP_REMOVED 4
#endif
#ifndef YUE_FLAG_BATCH_PENDING
#define YUE_FLAG_BATCH_PENDING 8
#endif
#ifndef YUE_CMD_APPLY_BATCH
#define YUE_CMD_APPLY_BATCH 4
#endif
#ifndef YUE_DIAG_CANCEL_GESTURE
#define YUE_DIAG_CANCEL_GESTURE 10
#endif

_Static_assert(sizeof(YueHeader)==192,"header ABI");
_Static_assert(sizeof(YueGroup)==192,"group ABI");
_Static_assert(sizeof(YueItem)==32,"item ABI");
_Static_assert(sizeof(YueEvent)==64,"event ABI");
_Static_assert(sizeof(YueShared)==75968,"shared ABI");
_Static_assert(sizeof(NdcGpuStatus)==328,"GPU status ABI");
_Static_assert(sizeof(YueGpuShared)==512,"GPU shared ABI");

enum { GESTURE_NONE, GESTURE_RIGHT_PENDING, GESTURE_CREATE, GESTURE_GEOMETRY, GESTURE_SCROLL };
enum { MIN_WIDTH=1, MIN_HEIGHT=1, HOST_TIMEOUT_MS=5000 };
enum { PERF_LAST_US,PERF_MAX_US,PERF_RENDER_CALLS,PERF_RESOURCE_CREATES,PERF_DIRTY_INVALIDATES,PERF_FULL_INVALIDATES };
static const WCHAR OWNER_PROPERTY[]=L"Yue.NativeDesktopCore.Owner.v1";
typedef struct IconDragState {
    UINT_PTR timer;
    unsigned generation,timer_generation;
    int active,valid,cancelled,source_index,source_button,selected_count,remaining_count,group_count,in_original;
    int snapshot_sequence,spacing_x,spacing_y;
    HWND view;
    int selected[YUE_MAX_ITEMS];
    YueGroup groups[YUE_MAX_GROUPS];
    NdcInsertionItem remaining[YUE_MAX_ITEMS];
    int logical_remaining[YUE_MAX_GROUPS];
    NdcInsertionMarker marker;
} IconDragState;

typedef struct CoreState {
    HANDLE mapping,host_process,detached_event,ack_event;
    HMODULE lifetime_reference;
    YueShared *shared;
    HWND def_view,list_view,barrier_window,host_window;
    DWORD ui_thread;
    volatile LONG attached,fail_open,detaching;
    UINT_PTR timer;
    int32_t snapshot_sequence;
    int32_t rejected_sequence;
    int group_count,item_count;
    YueGroup groups[YUE_MAX_GROUPS];
    YueItem items[YUE_MAX_ITEMS];
    int gesture,drag_group,drag_hit,diagnostic_drag;
    POINT down;
    UINT ignore_button_up;
    int suppress_context;
    NdcRect original,preview;
    int refresh_pending;
    int pending_geometry,pending_geometry_group,pending_geometry_index;
    NdcRect pending_geometry_bounds;
    int applying_batch,committing_batch,position_fault;
    NdcDesktopPositions positions;
    NdcVisibility visibility;
    ULONGLONG last_geometry_event;
    LARGE_INTEGER qpc_frequency;
    int sync_pending,sync_group,sync_anchor_index;
    POINT sync_anchor_start;
    NdcRect sync_origin,sync_desired;
    HMENU popup_menu;
    UINT_PTR popup_timer;
    int popup_active,popup_diagnostic,popup_entered,popup_confirmed,popup_auto_cancelled,popup_evidence;
    ULONGLONG popup_started;
    NdcRect popup_bounds;
    int paint_depth,clip_count,background_depth;
    HDC background_dcs[16];
    int erase_count,parent_print_count,parent_erase_count;
    HANDLE gpu_mapping;YueGpuShared *gpu_shared;
    RECT *gpu_holes;int gpu_hole_capacity,gpu_queued,gpu_rendering;
    uint64_t gpu_signature;int gpu_presented;
    struct {HDC dc;int saved,depth;DWORD_PTR item;} clips[64];
    IconDragState icon_drag;
    int scroll_group,scroll_grab,scroll_requested_group,scroll_requested_row,wheel_remainder;
    ULONGLONG scroll_requested_at;
} CoreState;

static HMODULE g_module;
static CoreState g;
static volatile LONG g_callback_depth;
static volatile LONG g_closing;
static UINT g_bootstrap_message,g_command_message,g_items_message,g_gpu_message;
static LRESULT CALLBACK list_subclass(HWND,UINT,WPARAM,LPARAM,UINT_PTR,DWORD_PTR);
static LRESULT CALLBACK parent_subclass(HWND,UINT,WPARAM,LPARAM,UINT_PTR,DWORD_PTR);
static void detach_ui(DWORD);
static void repaint_rect(NdcRect);
static void repaint_transition(NdcRect,NdcRect);
static void sync_display_geometry(BOOL);
static void popup_timer_tick(void);
static void gpu_schedule(void);
static void gpu_publish_status(void);
static void gpu_present(void);
static BOOL stable_snapshot(void);
static void icon_drag_stop(void);
static void icon_drag_tick(void);
static void visibility_publish(void);

static NdcRect group_rect(const YueGroup *group) {
    NdcRect r={group->x,group->y,group->x+group->width,group->y+group->height};return r;
}
static int title_height(void) {
    UINT dpi=g.list_view?GetDpiForWindow(g.list_view):96;
    return MulDiv(32,dpi?dpi:96,96);
}
static int scrollbar_width(void){typedef int(WINAPI *GetMetrics)(int,UINT);static GetMetrics metrics;
    static int loaded;if(!loaded){metrics=(GetMetrics)(void *)GetProcAddress(GetModuleHandleW(L"user32.dll"),"GetSystemMetricsForDpi");loaded=1;}
    UINT dpi=GetDpiForWindow(g.list_view);if(!dpi)dpi=96;return ndc_viewport_scrollbar_width(metrics?metrics(SM_CXVSCROLL,dpi):MulDiv(17,dpi,96));
}
static void group_viewport(int index,NdcViewport *view){
    *view=(NdcViewport){0};if(index<0||index>=g.group_count)return;int members=0;for(int i=0;i<g.item_count;i++)if(g.items[i].groupId==g.groups[index].id)members++;
    DWORD spacing=(DWORD)SendMessageW(g.list_view,LVM_GETITEMSPACING,FALSE,0);
    ndc_viewport_layout(group_rect(&g.groups[index]),title_height(),LOWORD(spacing),HIWORD(spacing),scrollbar_width(),members,g.groups[index].reserved[1],view);
}
static void paint_scrollbars(HDC dc){for(int i=0;i<g.group_count;i++){NdcViewport view;group_viewport(i,&view);ndc_paint_scrollbar(dc,&view);}}
static int find_group(int32_t id) {
    for(int i=0;i<g.group_count;i++)if(g.groups[i].id==id)return i;
    return -1;
}
static BOOL rect_equal(NdcRect a,NdcRect b) {
    return a.left==b.left&&a.top==b.top&&a.right==b.right&&a.bottom==b.bottom;
}
static void perf_increment(int field) {
    if(g.shared)InterlockedIncrement((volatile LONG *)&g.shared->header.reservedTail[field]);
}
static void repaint_rect(NdcRect bounds) {
    if(!IsWindow(g.list_view)||bounds.right<=bounds.left||bounds.bottom<=bounds.top)return;
    if(ndc_gpu_active()){gpu_schedule();return;}
    RECT rectangle={bounds.left-3,bounds.top-3,bounds.right+3,bounds.bottom+3};
    RECT client,clipped;GetClientRect(g.list_view,&client);
    if(IntersectRect(&clipped,&rectangle,&client)) {
        /* Alpha overlays require the real Shell background on every dirty
           paint. FALSE erasure reuses the previous composited pixels, so the
           old frame survives moves and repeated paints darken the new one.
           Leave the erase/paint work asynchronous and owned by the ListView;
           in transparent mode it obtains its background from its parent. */
        RedrawWindow(g.list_view,&clipped,NULL,RDW_INVALIDATE|RDW_ERASE|RDW_NOCHILDREN);
        perf_increment(PERF_DIRTY_INVALIDATES);
    }
}
static void repaint_transition(NdcRect before,NdcRect after) {
    if(rect_equal(before,after))return;
    repaint_rect(before);repaint_rect(after);
}
static void sync_begin(int index) {
    /* Positions and frame now commit together in APPLY_BATCH after the host's
       durable PREPARE. Never chase one asynchronously moved anchor. */
    g.sync_pending=0;g.sync_group=g.groups[index].id;
}
static void sync_display_geometry(BOOL invalidate) {
    (void)invalidate;
}
static BOOL group_visual_equal(const YueGroup *a,const YueGroup *b) {
    return a->id==b->id&&a->x==b->x&&a->y==b->y&&a->width==b->width&&a->height==b->height&&
        a->color==b->color&&a->reserved[0]==b->reserved[0]&&a->reserved[1]==b->reserved[1]&&lstrcmpW(a->title,b->title)==0;
}
static void restore_clips_at_depth(int depth) {
    while(g.clip_count>0&&g.clips[g.clip_count-1].depth>=depth) {
        int index=--g.clip_count;
        RestoreDC(g.clips[index].dc,g.clips[index].saved);
    }
}
static void restore_item_dc(HDC dc,DWORD_PTR item) {
    if(g.clip_count<=0)return;
    int index=g.clip_count-1;
    if(g.clips[index].depth==g.paint_depth&&g.clips[index].dc==dc&&g.clips[index].item==item) {
        RestoreDC(dc,g.clips[index].saved);g.clip_count--;
    }
}
static BOOL event_publish_detail(int type,int group,NdcRect rect,int index,int buttons,int insertion,int insertion_index,int snapshot) {
    YueShared *shared=g.shared;
    if(!shared)return FALSE;
    LONG written=InterlockedCompareExchange((volatile LONG *)&shared->header.eventWrite,0,0);
    LONG read=InterlockedCompareExchange((volatile LONG *)&shared->header.eventRead,0,0);
    if((uint32_t)(written-read)>=YUE_EVENT_CAPACITY) {
        InterlockedExchange((volatile LONG *)&shared->header.lastError,ERROR_BUFFER_OVERFLOW);
        return FALSE;
    }
    YueEvent event={0};event.type=type;event.groupId=group;
    event.x=rect.left;event.y=rect.top;event.width=rect.right-rect.left;event.height=rect.bottom-rect.top;
    event.index=index;event.buttons=buttons;
    if(insertion){event.reserved[0]=1;event.reserved[1]=insertion_index;event.reserved[2]=snapshot;}
    YueEvent *slot=&shared->events[(uint32_t)written%YUE_EVENT_CAPACITY];
    CopyMemory(slot,&event,sizeof(event));MemoryBarrier();
    InterlockedExchange((volatile LONG *)&slot->sequence,written+1);MemoryBarrier();
    InterlockedExchange((volatile LONG *)&shared->header.eventWrite,written+1);
    if(IsWindow(g.host_window))PostMessageW(g.host_window,WM_NULL,0,0);
    return TRUE;
}
static BOOL event_publish(int type,int group,NdcRect rect,int index,int buttons) {
    return event_publish_detail(type,group,rect,index,buttons,0,0,0);
}
static BOOL layout_locked(void) {
    return g.shared&&(InterlockedCompareExchange((volatile LONG *)&g.shared->header.flags,0,0)&YUE_FLAG_GLOBAL_LAYOUT_LOCKED)!=0;
}
static int group_at(POINT point){for(int i=g.group_count-1;i>=0;i--)if(ndc_rect_contains(group_rect(&g.groups[i]),point.x,point.y))return i;return -1;}
static BOOL scroll_request(int index,int row){
    if(index<0||index>=g.group_count)return FALSE;NdcViewport view;group_viewport(index,&view);if(!view.overflow)return FALSE;
    if(row<0)row=0;if(row>view.max_row)row=view.max_row;int id=g.groups[index].id;ULONGLONG now=GetTickCount64();
    if(g.scroll_requested_group==id&&g.scroll_requested_row==row&&now-g.scroll_requested_at<250)return TRUE;
    NdcRect none={0};if(!event_publish(YUE_EVENT_SCROLL,id,none,row,0))return FALSE;
    g.scroll_requested_group=id;g.scroll_requested_row=row;g.scroll_requested_at=now;return TRUE;
}
static void icon_drag_marker(NdcInsertionMarker marker) {
    IconDragState *drag=&g.icon_drag;
    if(memcmp(&drag->marker,&marker,sizeof(marker))==0)return;
    NdcRect before=ndc_insertion_bounds(&drag->marker),after=ndc_insertion_bounds(&marker);
    drag->marker=marker;repaint_transition(before,after);
}
static void icon_drag_hide(void) {icon_drag_marker((NdcInsertionMarker){0});}
static void icon_drag_stop(void) {
    IconDragState *drag=&g.icon_drag;icon_drag_hide();
    if(drag->timer&&IsWindow(drag->view))KillTimer(drag->view,drag->timer);
    drag->timer=0;drag->active=drag->valid=0;drag->generation++;
    if(g.shared)InterlockedAnd((volatile LONG *)&g.shared->header.flags,~YUE_FLAG_ICON_DRAG_ACTIVE);
}
static BOOL icon_drag_selected(int index) {
    for(int i=0;i<g.icon_drag.selected_count;i++)if(g.icon_drag.selected[i]==index)return TRUE;
    return FALSE;
}
static BOOL icon_drag_resolve(POINT point,NdcInsertionMarker *marker) {
    IconDragState *drag=&g.icon_drag;*marker=(NdcInsertionMarker){0};
    if(!drag->active||!drag->valid||drag->cancelled||!g.shared||
       InterlockedCompareExchange((volatile LONG *)&g.shared->header.sequence,0,0)!=drag->snapshot_sequence)return FALSE;
    for(int group=drag->group_count-1;group>=0;group--) {
        YueGroup *frame=&drag->groups[group];NdcRect bounds=group_rect(frame);
        if(!ndc_rect_contains(bounds,point.x,point.y))continue;
        NdcInsertionItem target[YUE_MAX_ITEMS];int count=0;
        for(int i=0;i<drag->remaining_count;i++)if(drag->remaining[i].group_id==frame->id)target[count++]=drag->remaining[i];
        NdcViewport viewport;ndc_viewport_layout(bounds,title_height(),drag->spacing_x,drag->spacing_y,scrollbar_width(),drag->logical_remaining[group],0,&viewport);
        if(!viewport.columns||!viewport.rows)return FALSE;
        bounds.right-=scrollbar_width();
        int sx=drag->spacing_x<60?60:drag->spacing_x,sy=drag->spacing_y<65?65:drag->spacing_y;
        BOOL resolved=ndc_insertion_resolve(target,count,bounds,frame->id,title_height(),sx,sy,point.x,point.y,marker);
        if(resolved){int64_t logical=(int64_t)frame->reserved[1]*viewport.columns+marker->index;
            marker->index=logical>drag->logical_remaining[group]?drag->logical_remaining[group]:(int)logical;}
        return resolved;
    }
    return FALSE;
}
static BOOL icon_drag_begin(int source,UINT code) {
    IconDragState *drag=&g.icon_drag;
    if(drag->active)return FALSE;
    drag->generation++;drag->active=1;drag->valid=0;drag->cancelled=0;
    drag->source_index=source;drag->source_button=code==LVN_BEGINRDRAG?VK_RBUTTON:VK_LBUTTON;
    drag->view=g.list_view;drag->selected_count=drag->remaining_count=drag->group_count=0;
    ZeroMemory(drag->logical_remaining,sizeof(drag->logical_remaining));
    InterlockedOr((volatile LONG *)&g.shared->header.flags,YUE_FLAG_ICON_DRAG_ACTIVE);
    int count=ListView_GetItemCount(g.list_view);
    if(count<0||count>YUE_MAX_ITEMS||source<0||source>=count)return TRUE;
    if(!stable_snapshot())return TRUE;
    drag->snapshot_sequence=g.snapshot_sequence;
    drag->group_count=g.group_count;CopyMemory(drag->groups,g.groups,(SIZE_T)g.group_count*sizeof(YueGroup));
    for(int index=ListView_GetNextItem(g.list_view,-1,LVNI_SELECTED);index>=0;index=ListView_GetNextItem(g.list_view,index,LVNI_SELECTED)) {
        if(drag->selected_count>=YUE_MAX_ITEMS)return TRUE;
        drag->selected[drag->selected_count++]=index;
    }
    if(!icon_drag_selected(source))drag->selected[drag->selected_count++]=source;
    for(int i=0;i<g.item_count;i++) {
        YueItem *item=&g.items[i];if(item->groupId<=0||icon_drag_selected(item->index))continue;
        int group=find_group(item->groupId);if(group>=0)drag->logical_remaining[group]++;
        if(item->flags&YUE_ITEM_VIEW_HIDDEN)continue;
        POINT position;
        if(item->index<0||item->index>=count||!ListView_GetItemPosition(g.list_view,item->index,&position))return TRUE;
        drag->remaining[drag->remaining_count++]=(NdcInsertionItem){item->index,item->groupId,position.x,position.y};
    }
    ndc_insertion_sort(drag->remaining,drag->remaining_count);
    DWORD spacing=(DWORD)SendMessageW(g.list_view,LVM_GETITEMSPACING,FALSE,0);
    drag->spacing_x=LOWORD(spacing);drag->spacing_y=HIWORD(spacing);
    if(drag->spacing_x<1)drag->spacing_x=GetSystemMetrics(SM_CXICONSPACING);
    if(drag->spacing_y<1)drag->spacing_y=GetSystemMetrics(SM_CYICONSPACING);
    drag->valid=1;drag->timer_generation=drag->generation;
    UINT_PTR identity=(UINT_PTR)&g.icon_drag+((UINT_PTR)drag->generation<<4);
    drag->timer=SetTimer(g.list_view,identity,20,NULL);
    if(!drag->timer)drag->valid=0;
    return TRUE;
}
static void icon_drag_tick(void) {
    IconDragState *drag=&g.icon_drag;
    if(!drag->active||drag->timer_generation!=drag->generation)return;
    if(!g.attached||g.fail_open||!IsWindow(drag->view)||GetParent(drag->view)!=g.def_view||!IsWindow(g.def_view)) {
        icon_drag_stop();return;
    }
    if(g.host_process&&(WaitForSingleObject(g.host_process,0)!=WAIT_TIMEOUT||!g.shared||
       g.shared->header.heartbeat>GetTickCount64()||GetTickCount64()-g.shared->header.heartbeat>HOST_TIMEOUT_MS)) {
        icon_drag_stop();return;
    }
    if(GetAsyncKeyState(VK_ESCAPE)&0x8000)drag->cancelled=1;
    if(drag->cancelled||!(GetAsyncKeyState(drag->source_button)&0x8000)){icon_drag_hide();return;}
    POINT point;NdcInsertionMarker marker={0};
    if(GetCursorPos(&point)&&ScreenToClient(drag->view,&point))icon_drag_resolve(point,&marker);
    icon_drag_marker(marker);
}
static void items_changed(void) {
    NdcRect none={0};event_publish(YUE_EVENT_ITEMS_CHANGED,0,none,-1,0);
}
static BOOL geometry_emit(int group,NdcRect bounds,int index,int buttons) {
    if(!g.shared)return FALSE;
    LONG written=InterlockedCompareExchange((volatile LONG *)&g.shared->header.eventWrite,0,0);
    LONG read=InterlockedCompareExchange((volatile LONG *)&g.shared->header.eventRead,0,0);
    uint32_t queued=(uint32_t)(written-read);
    /* Pointer updates are replaceable requests. Reserve capacity for release
       and cancellation without ever overwriting a slot being read by host. */
    if(buttons&&queued>=YUE_EVENT_CAPACITY-2)return TRUE;
    if(!buttons&&queued>=YUE_EVENT_CAPACITY) {
        g.pending_geometry=1;g.pending_geometry_group=group;g.pending_geometry_index=index;
        g.pending_geometry_bounds=bounds;
        if(g.timer)SetTimer(g.list_view,g.timer,16,NULL);
        return TRUE;
    }
    return event_publish(YUE_EVENT_GEOMETRY,group,bounds,index,buttons);
}
static void geometry_flush(void) {
    if(!g.pending_geometry||!g.shared)return;
    if(layout_locked()){g.pending_geometry=0;if(g.timer)SetTimer(g.list_view,g.timer,250,NULL);return;}
    LONG written=InterlockedCompareExchange((volatile LONG *)&g.shared->header.eventWrite,0,0);
    LONG read=InterlockedCompareExchange((volatile LONG *)&g.shared->header.eventRead,0,0);
    if((uint32_t)(written-read)>=YUE_EVENT_CAPACITY)return;
    if(event_publish(YUE_EVENT_GEOMETRY,g.pending_geometry_group,g.pending_geometry_bounds,g.pending_geometry_index,0)) {
        g.pending_geometry=0;
        if(g.timer)SetTimer(g.list_view,g.timer,250,NULL);
    }
}
static void gesture_trace(int stage,int detail,NdcRect bounds) {
    event_publish(YUE_EVENT_GESTURE_TRACE,0,bounds,stage,detail);
}
static void popup_active(BOOL active) {
    g.popup_active=active;
    if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.reserved,active?1:0);
}
static void popup_kill_timer(void) {
    if(g.popup_timer&&IsWindow(g.list_view))KillTimer(g.list_view,g.popup_timer);
    g.popup_timer=0;
}
typedef struct PopupWindowSearch {HMENU expected;HWND found;} PopupWindowSearch;
static BOOL CALLBACK popup_window(HWND window,LPARAM context) {
    PopupWindowSearch *search=(PopupWindowSearch *)context;
    if(IsWindowVisible(window)) {
        WCHAR name[32]={0};GetClassNameW(window,name,32);
        if(lstrcmpW(name,L"#32768")==0) {
            MENUBARINFO info={0};info.cbSize=sizeof(info);
            if(GetMenuBarInfo(window,OBJID_CLIENT,0,&info)&&info.hMenu==search->expected) {
                search->found=window;return FALSE;
            }
        }
    }
    return TRUE;
}
static HWND owned_popup_window(void) {
    PopupWindowSearch search={g.popup_menu,NULL};
    if(search.expected)EnumThreadWindows(g.ui_thread,popup_window,(LPARAM)&search);
    return search.found;
}
static void popup_timer_tick(void) {
    if(!g.popup_active||!g.popup_menu)return;
    HWND owned=owned_popup_window();
    if(owned)g.popup_evidence|=8;
    if(IsMenu(g.popup_menu))g.popup_evidence|=16;
    if(!g.popup_confirmed&&IsMenu(g.popup_menu)) {
        GUITHREADINFO info={0};info.cbSize=sizeof(info);
        MENUINFO menu={0};menu.cbSize=sizeof(menu);menu.fMask=MIM_STYLE;
        if(GetGUIThreadInfo(g.ui_thread,&info)) {
            g.popup_evidence|=2;
            if(info.flags&GUI_INMENUMODE)g.popup_evidence|=4;
            if(info.flags&GUI_POPUPMENUMODE)g.popup_evidence|=64;
            if(info.hwndMenuOwner==g.list_view||info.hwndMenuOwner==g.def_view||
               GetAncestor(info.hwndMenuOwner,GA_ROOT)==g.barrier_window)g.popup_evidence|=32;
            if((info.flags&GUI_INMENUMODE)&&owned&&GetMenuInfo(g.popup_menu,&menu)) {
                /* TPM_NONOTIFY need not deliver owner entry notifications.
                   Bind the actual visible popup HWND to our HMENU instead. */
                g.popup_entered=1;g.popup_confirmed=1;
                gesture_trace(YUE_TRACE_MENU_VISIBLE,(int)info.flags,g.popup_bounds);
            }
        }
    }
    if(g.popup_diagnostic&&owned&&GetTickCount64()-g.popup_started>=700) {
        /* Window-message timer, never a TIMERPROC. It can end only the menu
           synchronously owned by this controller's active TrackPopupMenu. */
        g.popup_auto_cancelled=1;EndMenu();
    } else if(!g.popup_diagnostic&&g.popup_confirmed)popup_kill_timer();
}
static BOOL stable_snapshot(void) {
    if(!g.shared)return FALSE;
    if(!g.committing_batch&&(g.shared->header.flags&YUE_FLAG_BATCH_PENDING))return FALSE;
    LONG sequence=InterlockedCompareExchange((volatile LONG *)&g.shared->header.sequence,0,0);
    if(sequence==g.rejected_sequence)return FALSE;
    if(sequence==g.snapshot_sequence)return TRUE;
    struct {YueGroup groups[YUE_MAX_GROUPS];YueItem items[YUE_MAX_ITEMS];} snapshot;
    for(int attempt=0;attempt<3;attempt++) {
        LONG before=InterlockedCompareExchange((volatile LONG *)&g.shared->header.sequence,0,0);
        if(before&1)continue;
        LONG groups=g.shared->header.groupCount,items=g.shared->header.itemCount;
        if(groups<0||groups>YUE_MAX_GROUPS||items<0||items>YUE_MAX_ITEMS) {
            InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_INVALID_DATA);return FALSE;
        }
        CopyMemory(snapshot.groups,g.shared->groups,(SIZE_T)groups*sizeof(YueGroup));
        CopyMemory(snapshot.items,g.shared->items,(SIZE_T)items*sizeof(YueItem));MemoryBarrier();
        LONG after=InterlockedCompareExchange((volatile LONG *)&g.shared->header.sequence,0,0);
        if(before!=after||(after&1))continue;
        for(LONG i=0;i<groups;i++) {
            YueGroup *value=&snapshot.groups[i];
            if(value->id<=0||value->width<1||value->height<1||value->width>100000||value->height>100000||
               value->x < -100000||value->x>100000||value->y < -100000||value->y>100000||
               (value->reserved[0]!=0&&(value->reserved[0]<26||value->reserved[0]>255))||value->reserved[1]<0||value->reserved[1]>YUE_MAX_ITEMS) {
                InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_INVALID_DATA);return FALSE;
            }
            value->title[79]=0;
        }
        YueGroup previous[YUE_MAX_GROUPS];int previous_count=g.group_count;
        CopyMemory(previous,g.groups,(SIZE_T)previous_count*sizeof(YueGroup));
        BOOL dirty_previous[YUE_MAX_GROUPS]={0},dirty_current[YUE_MAX_GROUPS]={0};
        int item_limit=g.item_count>items?g.item_count:items;
        for(int item=0;item<item_limit;item++) {
            if(item<g.item_count&&item<items&&memcmp(&g.items[item],&snapshot.items[item],sizeof(YueItem))==0)continue;
            if(item<g.item_count)for(int i=0;i<previous_count;i++)if(previous[i].id==g.items[item].groupId)dirty_previous[i]=TRUE;
            if(item<items)for(int i=0;i<groups;i++)if(snapshot.groups[i].id==snapshot.items[item].groupId)dirty_current[i]=TRUE;
        }
        g.group_count=groups;g.item_count=items;
        CopyMemory(g.groups,snapshot.groups,(SIZE_T)groups*sizeof(YueGroup));
        CopyMemory(g.items,snapshot.items,(SIZE_T)items*sizeof(YueItem));g.snapshot_sequence=after;
        /* Incoming actual/committed bounds are authoritative even during a
           gesture. g.preview may be a newer unjournaled pointer request. */
        for(int old=0;old<previous_count;old++) {
            int current=find_group(previous[old].id);
            if(current<0||!group_visual_equal(&previous[old],&g.groups[current])) {
                dirty_previous[old]=TRUE;if(current>=0)dirty_current[current]=TRUE;
            }
        }
        for(int current=0;current<groups;current++) {
            BOOL existed=FALSE;
            for(int old=0;old<previous_count;old++)if(previous[old].id==g.groups[current].id){existed=TRUE;break;}
            if(!existed)dirty_current[current]=TRUE;
        }
        for(int old=0;old<previous_count;old++)if(dirty_previous[old])repaint_rect(group_rect(&previous[old]));
        for(int current=0;current<groups;current++)if(dirty_current[current])repaint_rect(group_rect(&g.groups[current]));
        if(!g.applying_batch)g.position_fault=0;
        return TRUE;
    }
    return FALSE;
}
static void repaint(void) {
    if(ndc_gpu_active()){gpu_schedule();return;}
    if(IsWindow(g.list_view)) {
        RedrawWindow(g.list_view,NULL,NULL,RDW_INVALIDATE|RDW_ERASE|RDW_NOCHILDREN);
        perf_increment(PERF_FULL_INVALIDATES);
    }
}
static void paint_background(HDC dc) {
    /* The owned composition surface is the only frame renderer in GPU mode.
       In particular, never composite frames into the Shell's backing HDC. */
    if(ndc_gpu_active()||g.gpu_rendering||g.applying_batch)return;
    LARGE_INTEGER started,finished;QueryPerformanceCounter(&started);
    sync_display_geometry(TRUE);
    NdcFrameVisual frames[YUE_MAX_GROUPS];
    for(int i=0;i<g.group_count;i++) {
        frames[i].id=(uint32_t)g.groups[i].id;frames[i].client_bounds=group_rect(&g.groups[i]);
        frames[i].background=g.groups[i].color;
        frames[i].background_alpha=(uint32_t)g.groups[i].reserved[0];
        ZeroMemory(frames[i].title,sizeof(frames[i].title));
        CopyMemory(frames[i].title,g.groups[i].title,sizeof(g.groups[i].title));
    }
    ndc_paint_frames(dc,frames,g.group_count,title_height());
    paint_scrollbars(dc);
    if(g.gesture==GESTURE_CREATE)ndc_paint_preview(dc,g.preview);
    ndc_paint_insertion(dc,&g.icon_drag.marker);
    QueryPerformanceCounter(&finished);
    if(g.shared&&g.qpc_frequency.QuadPart>0) {
        LONGLONG elapsed=(finished.QuadPart-started.QuadPart)*1000000/g.qpc_frequency.QuadPart;
        LONG us=elapsed>0x7fffffff?0x7fffffff:(LONG)elapsed;
        InterlockedExchange((volatile LONG *)&g.shared->header.reservedTail[PERF_LAST_US],us);
        LONG max=g.shared->header.reservedTail[PERF_MAX_US];
        if(us>max)InterlockedExchange((volatile LONG *)&g.shared->header.reservedTail[PERF_MAX_US],us);
        InterlockedExchange((volatile LONG *)&g.shared->header.reservedTail[PERF_RESOURCE_CREATES],(LONG)ndc_render_resource_creates());
        perf_increment(PERF_RENDER_CALLS);
    }
}
static void gpu_callback_enter(void){InterlockedIncrement(&g_callback_depth);}
static void gpu_callback_leave(void){InterlockedDecrement(&g_callback_depth);}
static void gpu_publish_status(void) {
    if(!g.gpu_shared)return;
    NdcGpuStatus status;ndc_gpu_status(&status);
    InterlockedIncrement((volatile LONG *)&g.gpu_shared->sequence);MemoryBarrier();
    CopyMemory(g.gpu_shared->status,&status,sizeof(status));MemoryBarrier();
    InterlockedIncrement((volatile LONG *)&g.gpu_shared->sequence);
}
static void gpu_schedule(void) {
    if(!g.attached||g.fail_open||!ndc_gpu_active()||g.gpu_queued)return;
    g.gpu_queued=1;
    if(!PostMessageW(g.list_view,g_gpu_message,0,0))g.gpu_queued=0;
}
static uint64_t gpu_hash(uint64_t hash,const void *data,size_t length) {
    const unsigned char *bytes=(const unsigned char *)data;
    for(size_t i=0;i<length;i++){hash^=bytes[i];hash*=UINT64_C(1099511628211);}
    return hash;
}
static void gpu_present(void) {
    g.gpu_queued=0;
    if(g.gpu_rendering||g.fail_open||!g.attached||!ndc_gpu_active())return;
    g.gpu_rendering=1;sync_display_geometry(FALSE);
    NdcFrameVisual frames[YUE_MAX_GROUPS];ZeroMemory(frames,sizeof(frames));
    for(int i=0;i<g.group_count;i++) {
        frames[i].id=(uint32_t)g.groups[i].id;frames[i].client_bounds=group_rect(&g.groups[i]);
        frames[i].background=g.groups[i].color;frames[i].background_alpha=(uint32_t)g.groups[i].reserved[0];
        CopyMemory(frames[i].title,g.groups[i].title,sizeof(g.groups[i].title));
    }
    HRESULT result=S_OK;int count=ListView_GetItemCount(g.list_view),holes=0;
    if(count<0||count>100000)result=E_INVALIDARG;
    if(SUCCEEDED(result)&&count+1>g.gpu_hole_capacity) {
        SIZE_T bytes=(SIZE_T)(count+1)*sizeof(RECT);
        RECT *allocated=g.gpu_holes?(RECT *)HeapReAlloc(GetProcessHeap(),0,g.gpu_holes,bytes):
            (RECT *)HeapAlloc(GetProcessHeap(),0,bytes);
        if(!allocated)result=E_OUTOFMEMORY;
        else {g.gpu_holes=allocated;g.gpu_hole_capacity=count+1;}
    }
    for(int i=0;SUCCEEDED(result)&&i<count;i++) {
        RECT bounds;
        if(!ListView_GetItemRect(g.list_view,i,&bounds,LVIR_BOUNDS)){result=E_FAIL;break;}
        InflateRect(&bounds,4,4);g.gpu_holes[holes++]=bounds;
    }
    HWND editing=ListView_GetEditControl(g.list_view);
    if(SUCCEEDED(result)&&IsWindow(editing)&&IsWindowVisible(editing)) {
        RECT bounds;
        if(!GetWindowRect(editing,&bounds))result=E_FAIL;
        else {MapWindowPoints(NULL,g.list_view,(POINT *)&bounds,2);InflateRect(&bounds,4,4);g.gpu_holes[holes++]=bounds;}
    }
    NdcRect *preview=g.gesture==GESTURE_CREATE?&g.preview:NULL;
    uint64_t signature=UINT64_C(1469598103934665603);
    signature=gpu_hash(signature,&g.group_count,sizeof(g.group_count));
    signature=gpu_hash(signature,frames,(size_t)g.group_count*sizeof(NdcFrameVisual));
    signature=gpu_hash(signature,&holes,sizeof(holes));
    if(holes)signature=gpu_hash(signature,g.gpu_holes,(size_t)holes*sizeof(RECT));
    BOOL has_preview=preview!=NULL;signature=gpu_hash(signature,&has_preview,sizeof(has_preview));
    if(preview)signature=gpu_hash(signature,preview,sizeof(*preview));
    signature=gpu_hash(signature,&g.icon_drag.marker,sizeof(g.icon_drag.marker));
    NdcViewport viewports[YUE_MAX_GROUPS];for(int i=0;i<g.group_count;i++)group_viewport(i,&viewports[i]);
    signature=gpu_hash(signature,viewports,(size_t)g.group_count*sizeof(NdcViewport));
    RECT client={0};POINT origin={0};GetClientRect(g.list_view,&client);MapWindowPoints(g.list_view,g.def_view,&origin,1);
    signature=gpu_hash(signature,&client,sizeof(client));signature=gpu_hash(signature,&origin,sizeof(origin));
    if(SUCCEEDED(result)&&(!g.gpu_presented||signature!=g.gpu_signature)) {
        result=ndc_gpu_render_viewport(frames,g.group_count,title_height(),preview,g.gpu_holes,holes,&g.icon_drag.marker,viewports,g.group_count);
        if(SUCCEEDED(result)){g.gpu_signature=signature;g.gpu_presented=1;perf_increment(PERF_RENDER_CALLS);}
    }
    g.gpu_rendering=0;
    if(FAILED(result)&&!g.fail_open){ndc_gpu_fail(result);repaint();}
    gpu_publish_status();
    if(g.fail_open)detach_ui(ERROR_TIMEOUT);
}
static int group_for_item(int index) {
    for(int i=0;i<g.item_count;i++)if(g.items[i].index==index)return find_group(g.items[i].groupId);
    return -1;
}
static void clip_item(HDC dc,DWORD_PTR index) {
    restore_clips_at_depth(g.paint_depth);
    if(g.position_fault||g.applying_batch)return;
    int group=group_for_item((int)index);
    if(group<0)return;
    NdcRect bounds=group_rect(&g.groups[group]);
    int width=bounds.right-bounds.left,height=bounds.bottom-bounds.top;
    int horizontal_padding=width>6?3:0,bottom_padding=height>6?3:0;
    int title=title_height();if(title>height)title=height;
    bounds.left+=horizontal_padding;bounds.right-=horizontal_padding;
    bounds.top+=title;bounds.bottom-=bottom_padding;
    if(bounds.right<=bounds.left||bounds.bottom<=bounds.top)return;
    RECT actual;
    if(!ListView_GetItemRect(g.list_view,(int)index,&actual,LVIR_BOUNDS)||
       actual.left<bounds.left||actual.top<bounds.top||actual.right>bounds.right||actual.bottom>bounds.bottom)return;
    if(g.clip_count>=64)return;
    int saved=SaveDC(dc);
    if(!saved)return;
    IntersectClipRect(dc,bounds.left,bounds.top,bounds.right,bounds.bottom);
    g.clips[g.clip_count].dc=dc;g.clips[g.clip_count].saved=saved;
    g.clips[g.clip_count].item=index;g.clips[g.clip_count].depth=g.paint_depth;
    g.clip_count++;
}
static void gesture_end(BOOL cancel) {
    int old=g.gesture;
    NdcRect old_preview=g.preview;
    g.gesture=GESTURE_NONE;
    if(cancel&&old!=GESTURE_NONE) {
        g.ignore_button_up=(old==GESTURE_GEOMETRY||old==GESTURE_SCROLL)?WM_LBUTTONUP:WM_RBUTTONUP;
        if(old!=GESTURE_GEOMETRY&&old!=GESTURE_SCROLL)g.suppress_context=1;
    }
    if(GetCapture()==g.list_view)ReleaseCapture();
    if(cancel&&old==GESTURE_GEOMETRY) {
        int index=find_group(g.drag_group);
        if(index>=0) {
            /* Index 1 is cancellation, not an ordinary final layout request.
               The host journals the return batch and skips Arrange. */
            geometry_emit(g.drag_group,g.original,1,0);
        }
    }
    if(old==GESTURE_CREATE)repaint_rect(old_preview);
    if(cancel&&old==GESTURE_CREATE)gesture_trace(YUE_TRACE_CANCEL,ERROR_CANCELLED,old_preview);
}
static void geometry_apply(int index,NdcRect bounds,int buttons) {
    if(index<0||index>=g.group_count||layout_locked())return;
    ULONGLONG now=GetTickCount64();
    if(!buttons||now-g.last_geometry_event>=16) {
        if(!geometry_emit(g.groups[index].id,bounds,-1,buttons)) {
            /* An unjournaled desired geometry never mutates desktop state. */
            gesture_trace(YUE_TRACE_CANCEL,ERROR_BUFFER_OVERFLOW,bounds);
        }
        g.last_geometry_event=now;
    }
}
static int frame_hit(POINT point,int *hit) {
    int grip=MulDiv(6,GetDpiForWindow(g.list_view),96);if(grip<4)grip=4;
    for(int i=g.group_count-1;i>=0;i--) {
        int value=ndc_frame_hit(group_rect(&g.groups[i]),point.x,point.y,grip,title_height());
        if(value){*hit=value;return i;}
    }
    return -1;
}
static BOOL blank_item_hit(HWND view,POINT point) {
    LVHITTESTINFO hit={0};hit.pt=point;
    return ListView_HitTest(view,&hit)<0;
}
static BOOL create_commit(NdcRect bounds) {
    if(bounds.right-bounds.left<MIN_WIDTH||bounds.bottom-bounds.top<MIN_HEIGHT)return FALSE;
    return event_publish(YUE_EVENT_CREATE,0,bounds,-1,0);
}
static BOOL create_menu(HWND hwnd,POINT client,NdcRect bounds,BOOL diagnostic_popup) {
    if(g.popup_active){gesture_trace(YUE_TRACE_MENU_ERROR,ERROR_POPUP_ALREADY_ACTIVE,bounds);return FALSE;}
    SetLastError(ERROR_SUCCESS);HMENU menu=CreatePopupMenu();
    if(!menu){DWORD error=GetLastError();gesture_trace(YUE_TRACE_MENU_ERROR,error?error:ERROR_NOT_ENOUGH_MEMORY,bounds);return FALSE;}
    if(!AppendMenuW(menu,MF_STRING,1,L"新增分類框")||!AppendMenuW(menu,MF_STRING,2,L"取消")||!ClientToScreen(hwnd,&client)) {
        DWORD error=GetLastError();DestroyMenu(menu);gesture_trace(YUE_TRACE_MENU_ERROR,error?error:ERROR_GEN_FAILURE,bounds);return FALSE;
    }
    g.popup_menu=menu;g.popup_diagnostic=diagnostic_popup;g.popup_entered=0;
    g.popup_confirmed=0;g.popup_auto_cancelled=0;g.popup_evidence=0;g.popup_bounds=bounds;g.popup_started=GetTickCount64();
    g.popup_timer=SetTimer(hwnd,(UINT_PTR)&g.popup_timer,50,NULL);
    if(!g.popup_timer) {
        DWORD error=GetLastError();g.popup_menu=NULL;DestroyMenu(menu);
        gesture_trace(YUE_TRACE_MENU_ERROR,error?error:ERROR_NOT_ENOUGH_MEMORY,bounds);return FALSE;
    }
    popup_active(TRUE);gesture_trace(YUE_TRACE_MENU_OPEN,0,bounds);
    SetLastError(ERROR_SUCCESS);
    int choice=TrackPopupMenu(menu,TPM_RETURNCMD|TPM_NONOTIFY|TPM_RIGHTBUTTON,client.x,client.y,0,hwnd,NULL);
    DWORD error=GetLastError();BOOL confirmed=g.popup_confirmed;
    BOOL cancelled=g.popup_auto_cancelled;BOOL clean=g.attached&&!g.fail_open;
    popup_kill_timer();popup_active(FALSE);g.popup_menu=NULL;DestroyMenu(menu);
    gesture_trace(YUE_TRACE_MENU_CLOSE,choice,bounds);
    if(diagnostic_popup)gesture_trace(YUE_TRACE_MENU_EVIDENCE,g.popup_evidence|
        (g.popup_entered?1:0)|(diagnostic_popup?128:0)|(cancelled?256:0),bounds);
    if(choice==0&&!confirmed&&!cancelled&&error)gesture_trace(YUE_TRACE_MENU_ERROR,(int)error,bounds);
    if(choice==0||choice==2)gesture_trace(YUE_TRACE_CANCEL,choice,bounds);
    if(!diagnostic_popup&&choice==1&&clean)create_commit(bounds);
    return confirmed&&clean&&(choice==0||choice==1||choice==2);
}
static void diagnostic(void) {
    YueHeader *header=&g.shared->header;
    LONG result=ERROR_ACCESS_DENIED;
    if(header->flags&YUE_FLAG_DIAGNOSTICS) {
        /* The telemetry query must not process snapshots or schedule paints. */
        if(header->commandOp!=YUE_DIAG_QUERY_REDRAW&&header->commandOp!=YUE_DIAG_QUERY_GPU)stable_snapshot();
        int index=find_group(header->groupId);NdcRect bounds={0};
        result=ERROR_INVALID_PARAMETER;
        if(layout_locked()&&(header->commandOp==YUE_DIAG_MOVE_GROUP||header->commandOp==YUE_DIAG_RESIZE_GROUP||
           header->commandOp==YUE_DIAG_MOVE_ACTIVE||header->commandOp==YUE_DIAG_MOVE_FINAL))result=ERROR_ACCESS_DENIED;
        else if(header->commandOp==YUE_DIAG_CREATE_RECT) {
            bounds=ndc_rect_create(header->pointX,header->pointY,header->pointX2,header->pointY2);
            result=create_commit(bounds)?ERROR_SUCCESS:ERROR_INVALID_PARAMETER;
        } else if(header->commandOp==YUE_DIAG_MOVE_GROUP&&index>=0) {
            bounds=ndc_rect_drag(group_rect(&g.groups[index]),NDC_HIT_TITLE,header->pointX,header->pointY,MIN_WIDTH,MIN_HEIGHT);
            geometry_apply(index,bounds,0);result=ERROR_SUCCESS;
        } else if(header->commandOp==YUE_DIAG_RESIZE_GROUP&&index>=0) {
            bounds=group_rect(&g.groups[index]);
            int width=header->pointX2<MIN_WIDTH?MIN_WIDTH:header->pointX2;
            int height=header->pointY2<MIN_HEIGHT?MIN_HEIGHT:header->pointY2;
            if(width<=100000&&height<=100000) {
                bounds.right=bounds.left+width;bounds.bottom=bounds.top+height;
                if(g.gesture!=GESTURE_NONE)result=ERROR_BUSY;
                else {
                    /* Exercise the same anchor lifetime as a real final
                       resize, while still generating no Windows input. */
                    g.gesture=GESTURE_GEOMETRY;g.drag_group=g.groups[index].id;
                    g.drag_hit=NDC_HIT_RIGHT|NDC_HIT_BOTTOM;g.original=group_rect(&g.groups[index]);g.preview=bounds;
                    sync_begin(index);geometry_apply(index,bounds,0);gesture_end(FALSE);result=ERROR_SUCCESS;
                }
            }
        } else if((header->commandOp==YUE_DIAG_MOVE_ACTIVE||header->commandOp==YUE_DIAG_MOVE_FINAL)&&index>=0) {
            if(!g.diagnostic_drag) {
                if(g.gesture!=GESTURE_NONE||header->commandOp==YUE_DIAG_MOVE_FINAL)result=ERROR_BUSY;
                else {
                    g.gesture=GESTURE_GEOMETRY;g.diagnostic_drag=1;g.drag_group=g.groups[index].id;
                    g.drag_hit=NDC_HIT_TITLE;g.original=group_rect(&g.groups[index]);g.preview=g.original;
                    sync_begin(index);
                }
            }
            if(g.diagnostic_drag&&g.drag_group==header->groupId) {
                bounds=ndc_rect_drag(g.original,NDC_HIT_TITLE,header->pointX,header->pointY,MIN_WIDTH,MIN_HEIGHT);
                g.preview=bounds;
                geometry_apply(index,bounds,header->commandOp==YUE_DIAG_MOVE_ACTIVE?MK_LBUTTON:0);
                if(header->commandOp==YUE_DIAG_MOVE_FINAL){gesture_end(FALSE);g.diagnostic_drag=0;}
                result=ERROR_SUCCESS;
            }
        } else if(header->commandOp==YUE_DIAG_VERIFY_GROUP&&index>=0) {
            sync_display_geometry(FALSE);
            NdcRect expected={header->pointX,header->pointY,header->pointX+header->pointX2,header->pointY+header->pointY2};
            result=!g.sync_pending&&rect_equal(group_rect(&g.groups[index]),expected)?ERROR_SUCCESS:ERROR_INVALID_DATA;
        } else if(header->commandOp==YUE_DIAG_POPUP_MENU) {
            if(g.gesture!=GESTURE_NONE||g.popup_active)result=ERROR_BUSY;
            else {
                bounds=ndc_rect_create(header->pointX,header->pointY,header->pointX2,header->pointY2);
                POINT point={header->pointX2,header->pointY2};
                gesture_trace(YUE_TRACE_RELEASE,0,bounds);
                result=create_menu(g.list_view,point,bounds,TRUE)?ERROR_SUCCESS:ERROR_INVALID_DATA;
            }
        } else if(header->commandOp==YUE_DIAG_QUERY_REDRAW) {
            LONG paints=InterlockedCompareExchange((volatile LONG *)&header->paintCount,0,0);
            NdcRect counts={g.erase_count,g.parent_print_count,g.erase_count+paints,
                g.parent_print_count+g.parent_erase_count};
            NdcRect none={0};
            BOOL counts_ok=event_publish(YUE_EVENT_GESTURE_TRACE,0,counts,YUE_TRACE_REDRAW_COUNTS,
                (int)ListView_GetExtendedListViewStyle(g.list_view));
            BOOL style_ok=event_publish(YUE_EVENT_GESTURE_TRACE,0,none,YUE_TRACE_REDRAW_STYLE,
                (int)ListView_GetBkColor(g.list_view));
            result=counts_ok&&style_ok?ERROR_SUCCESS:ERROR_BUFFER_OVERFLOW;
        } else if(header->commandOp==YUE_DIAG_QUERY_GPU) {
            gpu_publish_status();result=ERROR_SUCCESS;
        } else if(header->commandOp==YUE_DIAG_CANCEL_GESTURE) {
            if(g.diagnostic_drag&&g.gesture==GESTURE_GEOMETRY) {
                gesture_end(TRUE);g.diagnostic_drag=0;result=ERROR_SUCCESS;
            } else result=ERROR_INVALID_STATE;
        }
    }
    InterlockedExchange((volatile LONG *)&header->diagnosticResult,result);
}
typedef struct BatchGuard {YueShared *shared;LONG snapshot,command;int geometry_change;} BatchGuard;
static BOOL batch_still_current(void *context) {
    const BatchGuard *guard=(const BatchGuard *)context;
    if(!guard||!guard->shared||g.shared!=guard->shared||!g.attached||g.fail_open||
       InterlockedCompareExchange(&g_closing,0,0)||GetCurrentThreadId()!=g.ui_thread||
       !IsWindow(g.list_view)||GetParent(g.list_view)!=g.def_view||
       !g.host_process||WaitForSingleObject(g.host_process,0)!=WAIT_TIMEOUT)return FALSE;
    YueHeader *header=&guard->shared->header;
    LONG flags=InterlockedCompareExchange((volatile LONG *)&header->flags,0,0);
    LONG snapshot=InterlockedCompareExchange((volatile LONG *)&header->sequence,0,0);
    LONG command=InterlockedCompareExchange((volatile LONG *)&header->commandSequence,0,0);
    ULONGLONG now=GetTickCount64(),heartbeat=header->heartbeat;
    return (flags&YUE_FLAG_BATCH_PENDING)&&!(flags&YUE_FLAG_ICON_DRAG_ACTIVE)&&
        !((flags&YUE_FLAG_GLOBAL_LAYOUT_LOCKED)&&guard->geometry_change)&&snapshot==guard->snapshot&&!(snapshot&1)&&
        command==guard->command&&heartbeat<=now&&now-heartbeat<=HOST_TIMEOUT_MS;
}
static void visibility_publish(void) {
    if(!g.shared)return;
    InterlockedExchange((volatile LONG *)&g.shared->header.visibilityGeneration,(LONG)g.visibility.generation);
    InterlockedExchange((volatile LONG *)&g.shared->header.hiddenCount,(LONG)g.visibility.hidden_count);
    InterlockedExchange((volatile LONG *)&g.shared->header.visibilityFault,(LONG)g.visibility.fault);
}
static DWORD apply_plan(LONG command_sequence,BOOL viewport) {
    YueShared *shared=g.shared;
    if(!shared)return ERROR_BUSY;
    const LONG prior_last_error=shared->header.lastError;
    InterlockedExchange((volatile LONG *)&shared->header.receiptCommand,command_sequence);
    InterlockedExchange((volatile LONG *)&shared->header.receiptSnapshot,shared->header.sequence);
    InterlockedExchange((volatile LONG *)&shared->header.receiptPhase,NDC_RECEIPT_UNKNOWN);
    InterlockedExchange((volatile LONG *)&shared->header.receiptStage,NDC_RECEIPT_OUTER_PREFLIGHT);
    InterlockedExchange((volatile LONG *)&shared->header.receiptItem,-1);
    if(g.applying_batch||!g.attached||g.fail_open)return ERROR_BUSY;
    LONG source=InterlockedCompareExchange((volatile LONG *)&shared->header.sequence,0,0);
    BatchGuard guard={shared,source,command_sequence,0};
    DWORD error=ERROR_INVALID_DATA;
    int receipt_phase=NDC_RECEIPT_UNKNOWN,receipt_stage=NDC_RECEIPT_OUTER_PREFLIGHT,receipt_item=-1;
    BOOL helper_called=FALSE;
    YueGroup groups[YUE_MAX_GROUPS];YueItem items[YUE_MAX_ITEMS];
    int group_count=shared->header.groupCount,item_count=shared->header.itemCount;
    if(!(shared->header.flags&YUE_FLAG_BATCH_PENDING)||(source&1)||
       group_count<0||group_count>YUE_MAX_GROUPS||item_count<0||item_count>YUE_MAX_ITEMS)goto complete;
    if(!batch_still_current(&guard)){error=ERROR_CANCELLED;goto complete;}
    CopyMemory(groups,shared->groups,(SIZE_T)group_count*sizeof(YueGroup));
    CopyMemory(items,shared->items,(SIZE_T)item_count*sizeof(YueItem));MemoryBarrier();
    if(InterlockedCompareExchange((volatile LONG *)&shared->header.sequence,0,0)!=source)goto complete;
    int requested=shared->header.groupId;BOOL found=FALSE;
    for(int i=0;i<group_count;i++) {
        YueGroup *group=&groups[i];
        if(group->id<=0||group->width<1||group->height<1||group->width>100000||group->height>100000||
           group->x < -100000||group->x>100000||group->y < -100000||group->y>100000||
           (group->reserved[0]!=0&&(group->reserved[0]<26||group->reserved[0]>255))||group->reserved[1]<0||group->reserved[1]>YUE_MAX_ITEMS)goto complete;
        for(int j=0;j<i;j++)if(groups[j].id==group->id)goto complete;
        int prior=find_group(group->id);
        if(prior>=0&&!rect_equal(group_rect(group),group_rect(&g.groups[prior])))guard.geometry_change=1;
        if(layout_locked()&&prior>=0&&!rect_equal(group_rect(group),group_rect(&g.groups[prior]))) {
            error=ERROR_ACCESS_DENIED;goto complete;
        }
        if(group->id==requested)found=TRUE;
    }
    if(!viewport&&(requested<=0||!found||find_group(requested)<0))goto complete;
    if(viewport&&requested!=0&&!found)goto complete;
    if(g.gesture==GESTURE_GEOMETRY&&g.drag_group!=requested){error=ERROR_BUSY;goto complete;}
    for(int i=0;i<item_count;i++) {
        if(items[i].index< -1||items[i].index>=item_count||items[i].flags&~3||
           ((items[i].flags&2)&&(items[i].index!=-1||items[i].groupId<=0))||
           items[i].x < -200000||items[i].x>200000||items[i].y < -200000||items[i].y>200000)goto complete;
        for(int j=0;j<i;j++)if(items[i].index>=0&&items[j].index==items[i].index)goto complete;
    }
    g.applying_batch=1;
    HRESULT hr=S_OK;
    HRGN dirty=CreateRectRgn(0,0,0,0);
    if(!dirty)hr=E_OUTOFMEMORY;
    for(int i=0;dirty&&i<g.group_count;i++) {
        NdcRect before=group_rect(&g.groups[i]);RECT r={before.left-3,before.top-3,before.right+3,before.bottom+3};
        if(g.groups[i].id==requested||(viewport&&requested==0)) {HRGN part=CreateRectRgnIndirect(&r);if(part){CombineRgn(dirty,dirty,part,RGN_OR);DeleteObject(part);}}
    }
    for(int i=0;dirty&&i<group_count;i++)if(groups[i].id==requested||(viewport&&requested==0)) {
        NdcRect after=group_rect(&groups[i]);RECT r={after.left-3,after.top-3,after.right+3,after.bottom+3};
        HRGN part=CreateRectRgnIndirect(&r);if(part){CombineRgn(dirty,dirty,part,RGN_OR);DeleteObject(part);}
    }
    for(int i=0;dirty&&i<item_count;i++)if(items[i].flags&1) {
        RECT actual;POINT before;
        if(ListView_GetItemRect(g.list_view,items[i].index,&actual,LVIR_BOUNDS)&&ListView_GetItemPosition(g.list_view,items[i].index,&before)) {
            InflateRect(&actual,3,3);HRGN old_part=CreateRectRgnIndirect(&actual);
            OffsetRect(&actual,items[i].x-before.x,items[i].y-before.y);HRGN new_part=CreateRectRgnIndirect(&actual);
            if(old_part){CombineRgn(dirty,dirty,old_part,RGN_OR);DeleteObject(old_part);}
            if(new_part){CombineRgn(dirty,dirty,new_part,RGN_OR);DeleteObject(new_part);}
        }
    }
    if(SUCCEEDED(hr)&&!g.positions.view)hr=ndc_positions_open(&g.positions,g.def_view,g.list_view);
    if(SUCCEEDED(hr))hr=ndc_visibility_bind(&g.visibility,g.positions.view,g.positions.view2,g.def_view,g.list_view);
    BOOL redraw=(GetWindowLongPtrW(g.list_view,GWL_STYLE)&WS_VISIBLE)!=0;
    if(SUCCEEDED(hr)) {
        /* One Shell batch, followed by the frame commit, on the owning UI
           thread. Suppress intermediate Shell paints only for this call. */
        if(redraw)SendMessageW(g.list_view,WM_SETREDRAW,FALSE,0);
        helper_called=TRUE;
        hr=ndc_visibility_apply(&g.visibility,items,item_count,g.items,g.item_count,viewport,batch_still_current,&guard);
        receipt_phase=g.visibility.receipt_phase;receipt_stage=g.visibility.receipt_stage;receipt_item=g.visibility.receipt_item;
        if(SUCCEEDED(hr)&&!batch_still_current(&guard)){hr=HRESULT_FROM_WIN32(ERROR_CANCELLED);receipt_phase=NDC_RECEIPT_UNCERTAIN;receipt_stage=NDC_RECEIPT_GUARD;}
        if(SUCCEEDED(hr)) {
            for(int i=0;i<item_count;i++){shared->items[i].index=items[i].index;if(items[i].flags&YUE_ITEM_VIEW_HIDDEN){shared->items[i].x=items[i].x;shared->items[i].y=items[i].y;}}
            MemoryBarrier();
            g.committing_batch=1;
            if(!stable_snapshot()){hr=HRESULT_FROM_WIN32(ERROR_RETRY);receipt_phase=NDC_RECEIPT_UNCERTAIN;receipt_stage=NDC_RECEIPT_COMMIT;}
            g.committing_batch=0;
        }
        if(redraw)SendMessageW(g.list_view,WM_SETREDRAW,TRUE,0);
    }
    error=SUCCEEDED(hr)?ERROR_SUCCESS:(DWORD)hr;
    if(dirty) {
        if(!error){RedrawWindow(g.list_view,NULL,dirty,RDW_INVALIDATE|RDW_ERASE|RDW_NOCHILDREN);perf_increment(PERF_DIRTY_INVALIDATES);}
        DeleteObject(dirty);
    }
    g.applying_batch=0;
complete:
    if(error&&!helper_called&&prior_last_error==0&&g.visibility.fault==S_OK&&batch_still_current(&guard))receipt_phase=NDC_RECEIPT_NO_MUTATION;
    if(receipt_phase==NDC_RECEIPT_NO_MUTATION&&prior_last_error!=0){receipt_phase=NDC_RECEIPT_UNKNOWN;receipt_stage=NDC_RECEIPT_SCOPE;receipt_item=-1;}
    if(receipt_phase==NDC_RECEIPT_NO_MUTATION&&!batch_still_current(&guard)){receipt_phase=NDC_RECEIPT_UNKNOWN;receipt_stage=NDC_RECEIPT_GUARD;receipt_item=-1;}
    if(error&&receipt_phase!=NDC_RECEIPT_NO_MUTATION&&helper_called&&g.visibility.fault==S_OK)g.visibility.fault=(HRESULT)((error&0x80000000u)?error:HRESULT_FROM_WIN32(error));
    InterlockedExchange((volatile LONG *)&shared->header.receiptCommand,command_sequence);
    InterlockedExchange((volatile LONG *)&shared->header.receiptSnapshot,source);
    InterlockedExchange((volatile LONG *)&shared->header.receiptStage,receipt_stage);
    InterlockedExchange((volatile LONG *)&shared->header.receiptItem,receipt_item);
    InterlockedExchange((volatile LONG *)&shared->header.receiptPhase,receipt_phase);
    MemoryBarrier();
    visibility_publish();
    if(error) {g.rejected_sequence=source;g.position_fault=1;}
    else {g.rejected_sequence=INT32_MIN;g.position_fault=0;}
    InterlockedAnd((volatile LONG *)&shared->header.flags,~YUE_FLAG_BATCH_PENDING);
    /* Restore the actual background and consume the accumulated dirty region
       after both icons and frame agree. Errors fail open for icon clipping. */
    if(error)repaint();
    if(ndc_gpu_active())gpu_present();else UpdateWindow(g.list_view);
    return error;
}
static DWORD apply_batch(LONG sequence){return apply_plan(sequence,FALSE);}
static LRESULT command_process(WPARAM operation,LPARAM command_sequence) {
    if(!g.shared)return 0;
    LONG acknowledged=InterlockedCompareExchange((volatile LONG *)&g.shared->header.commandAck,0,0);
    if(command_sequence&&(int32_t)((uint32_t)command_sequence-(uint32_t)acknowledged)<=0)return 1;
    if(operation==YUE_CMD_REFRESH){stable_snapshot();sync_display_geometry(TRUE);}
    else if(operation==YUE_CMD_APPLY_BATCH) {
        DWORD result=apply_batch((LONG)command_sequence);
        InterlockedExchange((volatile LONG *)&g.shared->header.diagnosticResult,(LONG)result);
        InterlockedExchange((volatile LONG *)&g.shared->header.lastError,g.shared->header.receiptCommand==(LONG)command_sequence&&g.shared->header.receiptPhase==NDC_RECEIPT_NO_MUTATION?0:(LONG)result);
    }
    else if(operation==YUE_CMD_APPLY_VIEWPORT) {
        DWORD result=apply_plan((LONG)command_sequence,TRUE);
        InterlockedExchange((volatile LONG *)&g.shared->header.diagnosticResult,(LONG)result);
        InterlockedExchange((volatile LONG *)&g.shared->header.lastError,g.shared->header.receiptCommand==(LONG)command_sequence&&g.shared->header.receiptPhase==NDC_RECEIPT_NO_MUTATION?0:(LONG)result);
    }
    else if(operation==YUE_CMD_DIAGNOSTIC)diagnostic();
    else if(operation==YUE_CMD_SHUTDOWN)detach_ui(ERROR_SUCCESS);
    else InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_INVALID_FUNCTION);
    if(command_sequence) {
        /* COM can pump a newer posted stop while an older apply is still on
           stack. Its return must never regress the newer acknowledgement. */
        volatile LONG *ack=(volatile LONG *)&g.shared->header.commandAck;
        LONG prior=InterlockedCompareExchange(ack,0,0),next=(LONG)command_sequence;
        while((int32_t)((uint32_t)next-(uint32_t)prior)>0) {
            LONG observed=InterlockedCompareExchange(ack,next,prior);
            if(observed==prior)break;
            prior=observed;
        }
    }
    /* Signal after the release-published ACK/result. The host still checks
       the generation, so coalesced/spurious event wakeups cannot acknowledge
       another command. No global timer-resolution adjustment is needed. */
    if(g.ack_event)SetEvent(g.ack_event);
    return 1;
}
static LRESULT list_message(HWND hwnd,UINT message,WPARAM wp,LPARAM lp) {
    if(message==WM_ERASEBKGND&&g.erase_count<INT32_MAX)g.erase_count++;
    if(message==g_command_message)return command_process(wp,lp);
    if(message==g_gpu_message){gpu_present();return 0;}
    if(message==WM_NCDESTROY) {
        detach_ui(ERROR_SUCCESS);return DefSubclassProc(hwnd,message,wp,lp);
    }
    if(message==WM_TIMER&&g.popup_timer&&wp==g.popup_timer){popup_timer_tick();return 0;}
    if(message==WM_TIMER&&g.icon_drag.timer&&wp==g.icon_drag.timer){icon_drag_tick();return 0;}
    if(g.popup_active&&(message==WM_ENTERMENULOOP||(message==WM_INITMENUPOPUP&&(HMENU)wp==g.popup_menu)))g.popup_entered=1;
    if(message==WM_TIMER&&wp==g.timer) {
        if(g.fail_open){detach_ui(ERROR_TIMEOUT);return 0;}
        geometry_flush();stable_snapshot();sync_display_geometry(TRUE);gpu_schedule();
        return 0;
    }
    if(!g.attached||g.fail_open)return DefSubclassProc(hwnd,message,wp,lp);
    if(g.icon_drag.active&&(((message==WM_KEYDOWN||message==WM_SYSKEYDOWN)&&wp==VK_ESCAPE)||message==WM_CANCELMODE)) {
        g.icon_drag.cancelled=1;icon_drag_hide();
    }
    if(layout_locked()&&g.gesture==GESTURE_GEOMETRY){gesture_end(FALSE);g.diagnostic_drag=0;}
    POINT point={GET_X_LPARAM(lp),GET_Y_LPARAM(lp)};
    if(message==g.ignore_button_up) {g.ignore_button_up=0;return 0;}
    if(message==WM_CONTEXTMENU&&g.suppress_context&&lp!=(LPARAM)-1)return 0;
    if(message==WM_RBUTTONDOWN){g.suppress_context=0;if(g.ignore_button_up==WM_RBUTTONUP)g.ignore_button_up=0;}
    if(message==WM_LBUTTONDOWN&&g.ignore_button_up==WM_LBUTTONUP)g.ignore_button_up=0;
    if(message==g_items_message) {g.refresh_pending=0;items_changed();gpu_schedule();return 0;}
    if(message==WM_SIZE||message==WM_WINDOWPOSCHANGED||message==WM_THEMECHANGED||message==WM_DPICHANGED||
       message==LVM_SETITEMPOSITION||message==LVM_SETITEMPOSITION32||message==LVM_ARRANGE||
       message==LVM_INSERTITEMA||message==LVM_INSERTITEMW||message==LVM_DELETEITEM||
       message==LVM_DELETEALLITEMS||message==WM_HSCROLL||message==WM_VSCROLL||message==WM_COMMAND) {
        LRESULT result=DefSubclassProc(hwnd,message,wp,lp);gpu_schedule();return result;
    }
    /* A controller diagnostic has no physical capture/down coordinates.
       Ordinary user input must never advance or cancel that synthetic state. */
    if(g.diagnostic_drag||g.popup_active)return DefSubclassProc(hwnd,message,wp,lp);
    if(message==WM_MOUSEWHEEL||message==WM_MOUSEHWHEEL){
        POINT wheel={GET_X_LPARAM(lp),GET_Y_LPARAM(lp)};ScreenToClient(hwnd,&wheel);int group=group_at(wheel);
        if(group>=0&&!(GET_KEYSTATE_WPARAM(wp)&MK_CONTROL)){
            if(g.gesture==GESTURE_GEOMETRY||g.icon_drag.active)return 0;
            if(message==WM_MOUSEHWHEEL)return 0;NdcViewport view;group_viewport(group,&view);
            g.wheel_remainder+=GET_WHEEL_DELTA_WPARAM(wp);int steps=g.wheel_remainder/WHEEL_DELTA;g.wheel_remainder%=WHEEL_DELTA;
            int base=view.row_offset;if(g.scroll_requested_group==g.groups[group].id&&GetTickCount64()-g.scroll_requested_at<1000)base=g.scroll_requested_row;
            if(steps)scroll_request(group,base-steps);return 0;
        }
    }
    if(message==WM_LBUTTONDOWN&&!g.icon_drag.active){int group=group_at(point);NdcViewport view;group_viewport(group,&view);
        if(view.overflow&&ndc_rect_contains(view.track,point.x,point.y)){
            if(ndc_rect_contains(view.thumb,point.x,point.y)){g.gesture=GESTURE_SCROLL;g.scroll_group=g.groups[group].id;g.scroll_grab=point.y-view.thumb.top;SetCapture(hwnd);if(GetCapture()!=hwnd)gesture_end(TRUE);}
            else scroll_request(group,view.row_offset+(point.y<view.thumb.top?-view.rows:view.rows));return 0;
        }
    }
    if(message==WM_MOUSEMOVE&&g.gesture==GESTURE_SCROLL){
        if(!(wp&MK_LBUTTON)){gesture_end(FALSE);return 0;}int group=find_group(g.scroll_group);NdcViewport view;group_viewport(group,&view);
        if(!view.overflow){gesture_end(FALSE);return 0;}scroll_request(group,ndc_viewport_thumb_row(&view,point.y-g.scroll_grab));return 0;
    }
    if(message==WM_LBUTTONUP&&g.gesture==GESTURE_SCROLL){gesture_end(FALSE);return 0;}
    if(message==WM_SETCURSOR){POINT cursor;if(GetCursorPos(&cursor)&&ScreenToClient(hwnd,&cursor)){int group=group_at(cursor);NdcViewport view;group_viewport(group,&view);
        if(view.overflow&&ndc_rect_contains(view.track,cursor.x,cursor.y)){SetCursor(LoadCursorW(NULL,IDC_ARROW));return TRUE;}}}
    if(g.pending_geometry&&(message==WM_LBUTTONDOWN||message==WM_RBUTTONDOWN))return DefSubclassProc(hwnd,message,wp,lp);
    if(message==WM_RBUTTONDOWN&&blank_item_hit(hwnd,point)) {
        if(g.gesture!=GESTURE_NONE)gesture_end(TRUE);
        g.gesture=GESTURE_RIGHT_PENDING;g.down=point;
        SetCapture(hwnd);if(GetCapture()!=hwnd)gesture_end(TRUE);return 0;
    }
    if(message==WM_LBUTTONDOWN&&!layout_locked()&&blank_item_hit(hwnd,point)) {
        int hit=0,index=frame_hit(point,&hit);
        if(index>=0) {
            g.diagnostic_drag=0;
            g.gesture=GESTURE_GEOMETRY;g.drag_group=g.groups[index].id;g.drag_hit=hit;
            g.down=point;g.original=group_rect(&g.groups[index]);g.preview=g.original;
            sync_begin(index);
            SetCapture(hwnd);if(GetCapture()!=hwnd)gesture_end(TRUE);return 0;
        }
    }
    if(message==WM_MOUSEMOVE&&g.gesture!=GESTURE_NONE) {
        BOOL button_down=g.gesture==GESTURE_GEOMETRY?(wp&MK_LBUTTON)!=0:(wp&MK_RBUTTON)!=0;
        if(!button_down){gesture_end(TRUE);return 0;}
        int dx=point.x-g.down.x,dy=point.y-g.down.y;
        int previous_gesture=g.gesture;
        if(g.gesture==GESTURE_RIGHT_PENDING&&
           (dx>=GetSystemMetrics(SM_CXDRAG)||dx<=-GetSystemMetrics(SM_CXDRAG)||
            dy>=GetSystemMetrics(SM_CYDRAG)||dy<=-GetSystemMetrics(SM_CYDRAG)))g.gesture=GESTURE_CREATE;
        if(g.gesture==GESTURE_CREATE) {
            NdcRect before=previous_gesture==GESTURE_CREATE?g.preview:(NdcRect){0};
            g.preview=ndc_rect_create(g.down.x,g.down.y,point.x,point.y);
            repaint_transition(before,g.preview);
        }
        else if(g.gesture==GESTURE_GEOMETRY) {
            g.preview=ndc_rect_drag(g.original,g.drag_hit,dx,dy,MIN_WIDTH,MIN_HEIGHT);
            geometry_apply(find_group(g.drag_group),g.preview,MK_LBUTTON);
        }
        return 0;
    }
    if(message==WM_RBUTTONUP&&(g.gesture==GESTURE_RIGHT_PENDING||g.gesture==GESTURE_CREATE)) {
        int mode=g.gesture;NdcRect bounds=ndc_rect_create(g.down.x,g.down.y,point.x,point.y);
        gesture_end(FALSE);
        if(mode==GESTURE_CREATE){g.suppress_context=1;gesture_trace(YUE_TRACE_RELEASE,0,bounds);create_menu(hwnd,point,bounds,FALSE);}
        else {
            /* The physical button is already up. Replaying its DOWN/UP now
               cannot recreate the Shell's input tracking and may lose the
               original context menu. Give the original ListView procedure
               the documented screen-coordinate context request directly;
               it forwards to DefView. Item clicks never enter this branch. */
            POINT screen=point;g.suppress_context=0;
            if(ClientToScreen(hwnd,&screen))
                return DefSubclassProc(hwnd,WM_CONTEXTMENU,(WPARAM)hwnd,MAKELPARAM(screen.x,screen.y));
            return DefSubclassProc(hwnd,WM_RBUTTONUP,wp,lp);
        }
        return 0;
    }
    if(message==WM_LBUTTONUP&&g.gesture==GESTURE_GEOMETRY) {
        NdcRect final=ndc_rect_drag(g.original,g.drag_hit,point.x-g.down.x,point.y-g.down.y,MIN_WIDTH,MIN_HEIGHT);
        g.preview=final;geometry_apply(find_group(g.drag_group),final,0);gesture_end(FALSE);return 0;
    }
    if(((message==WM_KEYDOWN||message==WM_SYSKEYDOWN)&&wp==VK_ESCAPE)||message==WM_CANCELMODE||
       (message==WM_KILLFOCUS&&g.gesture!=GESTURE_NONE)||
       (message==WM_ACTIVATEAPP&&!wp)||
       (message==WM_CAPTURECHANGED&&g.gesture!=GESTURE_NONE&&(HWND)lp!=hwnd)) {
        if(g.gesture!=GESTURE_NONE){gesture_end(TRUE);return 0;}
    }
    if(message==WM_SETCURSOR&&g.gesture==GESTURE_NONE&&!layout_locked()) {
        POINT cursor;GetCursorPos(&cursor);ScreenToClient(hwnd,&cursor);
        int hit=0;if(blank_item_hit(hwnd,cursor)&&frame_hit(cursor,&hit)>=0) {
            LPCWSTR id=IDC_SIZEALL;
            if(hit==(NDC_HIT_LEFT|NDC_HIT_TOP)||hit==(NDC_HIT_RIGHT|NDC_HIT_BOTTOM))id=IDC_SIZENWSE;
            else if(hit==(NDC_HIT_RIGHT|NDC_HIT_TOP)||hit==(NDC_HIT_LEFT|NDC_HIT_BOTTOM))id=IDC_SIZENESW;
            else if(hit&(NDC_HIT_LEFT|NDC_HIT_RIGHT))id=IDC_SIZEWE;
            else if(hit&(NDC_HIT_TOP|NDC_HIT_BOTTOM))id=IDC_SIZENS;
            SetCursor(LoadCursorW(NULL,id));return TRUE;
        }
    }
    LRESULT result=DefSubclassProc(hwnd,message,wp,lp);
    if(message==WM_LBUTTONUP&&!g.refresh_pending) {
        g.refresh_pending=1;PostMessageW(hwnd,g_items_message,0,0);gpu_schedule();
    }
    return result;
}
static LRESULT parent_message(HWND hwnd,UINT message,WPARAM wp,LPARAM lp) {
    if(message==WM_PRINTCLIENT&&g.parent_print_count<INT32_MAX)g.parent_print_count++;
    if(message==WM_ERASEBKGND&&g.parent_erase_count<INT32_MAX)g.parent_erase_count++;
    if(message==g_command_message)return command_process(wp,lp);
    if(message==WM_NCDESTROY){detach_ui(ERROR_SUCCESS);return DefSubclassProc(hwnd,message,wp,lp);}
    if((message==WM_ERASEBKGND||message==WM_PRINTCLIENT)&&wp) {
        HDC dc=(HDC)wp;BOOL nested=FALSE;
        for(int i=0;i<g.background_depth;i++)if(g.background_dcs[i]==dc){nested=TRUE;break;}
        if(g.background_depth>=16)return DefSubclassProc(hwnd,message,wp,lp);
        int slot=g.background_depth++;g.background_dcs[slot]=dc;
        /* A client-background request need not include erasure. Restore the
           original background before composing, once per nested HDC chain.
           Never paint after a child-inclusive print: that would cover Shell
           icons already drawn by an arbitrary private print implementation. */
        BOOL children=message==WM_PRINTCLIENT&&(lp&PRF_CHILDREN)!=0;
        if(message==WM_PRINTCLIENT&&!children&&!nested)
            DefSubclassProc(hwnd,WM_ERASEBKGND,wp,0);
        LRESULT original=DefSubclassProc(hwnd,message,wp,lp);
        g.background_depth--;g.background_dcs[slot]=NULL;
        if(!nested&&!children&&g.attached&&!g.fail_open&&!g.applying_batch) {
            stable_snapshot();int saved=SaveDC(dc);
            if(saved) {
                POINT offset={0};MapWindowPoints(g.list_view,g.def_view,&offset,1);
                OffsetViewportOrgEx(dc,offset.x,offset.y,NULL);
                paint_background(dc);RestoreDC(dc,saved);
            }
        }
        return original;
    }
    /* Pair existing DC state even if the watchdog flips fail-open between
       ITEMPREPAINT and ITEMPOSTPAINT. Do not create any new clips when failed. */
    if(message==WM_NOTIFY&&lp) {
        NMLVCUSTOMDRAW *draw=(NMLVCUSTOMDRAW *)lp;
        if(draw->nmcd.hdr.hwndFrom==g.list_view&&draw->nmcd.hdr.code==NM_CUSTOMDRAW) {
            if(draw->nmcd.dwDrawStage==CDDS_ITEMPOSTPAINT) {
                LRESULT flags=DefSubclassProc(hwnd,message,wp,lp);
                restore_item_dc(draw->nmcd.hdc,draw->nmcd.dwItemSpec);return flags;
            }
            if(draw->nmcd.dwDrawStage==CDDS_POSTPAINT) {
                restore_clips_at_depth(g.paint_depth);
                LRESULT flags=DefSubclassProc(hwnd,message,wp,lp);
                if(g.attached&&!g.fail_open&&!ndc_gpu_active()){paint_scrollbars(draw->nmcd.hdc);ndc_paint_insertion(draw->nmcd.hdc,&g.icon_drag.marker);}
                if(g.paint_depth>0)g.paint_depth--;
                return flags;
            }
        }
    }
    if(!g.attached||g.fail_open)return DefSubclassProc(hwnd,message,wp,lp);
    if(message==WM_NOTIFY&&lp) {
        NMHDR *header=(NMHDR *)lp;
        if(header->hwndFrom==g.list_view&&header->code==NM_CUSTOMDRAW) {
            NMLVCUSTOMDRAW *draw=(NMLVCUSTOMDRAW *)lp;
            DWORD stage=draw->nmcd.dwDrawStage;
            if(stage==CDDS_PREPAINT) {
                g.paint_depth++;stable_snapshot();
                LRESULT flags=DefSubclassProc(hwnd,message,wp,lp);
                if(!g.attached||g.fail_open)return flags;
                InterlockedIncrement((volatile LONG *)&g.shared->header.paintCount);
                return flags|CDRF_NOTIFYITEMDRAW|CDRF_NOTIFYPOSTPAINT;
            }
            if(stage==CDDS_ITEMPREPAINT) {
                clip_item(draw->nmcd.hdc,draw->nmcd.dwItemSpec);
                LRESULT flags=DefSubclassProc(hwnd,message,wp,lp);
                InterlockedIncrement((volatile LONG *)&g.shared->header.itemDrawCount);
                if(flags&CDRF_SKIPDEFAULT){restore_item_dc(draw->nmcd.hdc,draw->nmcd.dwItemSpec);return flags;}
                return flags|CDRF_NOTIFYPOSTPAINT;
            }
        }
        if(header->hwndFrom==g.list_view&&(header->code==LVN_BEGINDRAG||header->code==LVN_BEGINRDRAG)) {
            /* The Shell's handler can run the OLE drag loop before returning.
               Copy the notification now; its sender-owned memory is not a
               reliable drag-source record after reentrant native handling. */
            int source_index=((NMLISTVIEW *)lp)->iItem;HWND source_view=header->hwndFrom;
            BOOL owns_drag=icon_drag_begin(source_index,header->code);
            unsigned generation=g.icon_drag.generation;
            g.icon_drag.in_original++;
            LRESULT result=DefSubclassProc(hwnd,message,wp,lp);
            g.icon_drag.in_original--;
            if(owns_drag&&g.icon_drag.active&&g.icon_drag.generation==generation&&g.attached&&!g.fail_open&&g.list_view==source_view) {
                POINT drop;
                NdcInsertionMarker final={0};
                if(GetCursorPos(&drop)&&ScreenToClient(source_view,&drop)) {
                    icon_drag_resolve(drop,&final);
                    icon_drag_hide();
                    if(g.icon_drag.timer)KillTimer(source_view,g.icon_drag.timer);
                    g.icon_drag.timer=0;g.icon_drag.active=0;
                    NdcRect point={drop.x,drop.y,drop.x,drop.y};
                    event_publish_detail(YUE_EVENT_ITEMS_CHANGED,final.active?final.group_id:0,point,source_index,1,
                        final.active,final.index,g.icon_drag.snapshot_sequence);
                } else items_changed();
                /* Payload and sequence are visible before host fallback may
                   observe the OLE loop has ended. Never clear on button-up. */
                icon_drag_stop();
            }
            if(g.fail_open){icon_drag_stop();if(IsWindow(g.list_view))PostMessageW(g.list_view,g_command_message,YUE_CMD_SHUTDOWN,0);}
            return result;
        }
        if(header->hwndFrom==g.list_view&&header->code==LVN_ITEMCHANGED)gpu_schedule();
        if(header->hwndFrom==g.list_view&&(header->code==LVN_BEGINLABELEDITA||header->code==LVN_BEGINLABELEDITW||
            header->code==LVN_ENDLABELEDITA||header->code==LVN_ENDLABELEDITW))gpu_schedule();
    }
    return DefSubclassProc(hwnd,message,wp,lp);
}
static LRESULT CALLBACK list_subclass(HWND hwnd,UINT message,WPARAM wp,LPARAM lp,UINT_PTR id,DWORD_PTR ref) {
    (void)id;(void)ref;InterlockedIncrement(&g_callback_depth);
    LRESULT result=list_message(hwnd,message,wp,lp);
    InterlockedDecrement(&g_callback_depth);return result;
}
static LRESULT CALLBACK parent_subclass(HWND hwnd,UINT message,WPARAM wp,LPARAM lp,UINT_PTR id,DWORD_PTR ref) {
    (void)id;(void)ref;InterlockedIncrement(&g_callback_depth);
    LRESULT result=parent_message(hwnd,message,wp,lp);
    InterlockedDecrement(&g_callback_depth);return result;
}
static void detach_ui(DWORD reason) {
    if(GetCurrentThreadId()==g.ui_thread&&g.icon_drag.in_original>0){
        icon_drag_hide();g.icon_drag.cancelled=1;InterlockedExchange(&g.fail_open,1);InterlockedExchange(&g_closing,1);
        if(IsWindow(g.list_view))g.timer=SetTimer(g.list_view,(UINT_PTR)&g,250,NULL);
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        return; /* Add/Remove cannot invalidate the Shell's active OLE source. */
    }
    if(GetCurrentThreadId()==g.ui_thread)icon_drag_stop();
    if(g.applying_batch) {
        InterlockedExchange(&g.fail_open,1);
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        return;
    }
    if(GetCurrentThreadId()!=g.ui_thread||InterlockedCompareExchange(&g.detaching,1,0))return;
    InterlockedExchange(&g_closing,1);
    InterlockedExchange(&g.fail_open,1);
    HRESULT presence=ndc_visibility_restore(&g.visibility);visibility_publish();
    if(FAILED(presence)||g.visibility.hidden_count) {
        if(IsWindow(g.list_view))g.timer=SetTimer(g.list_view,(UINT_PTR)&g,250,NULL);
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,(LONG)(FAILED(presence)?presence:HRESULT_FROM_WIN32(ERROR_BUSY)));
        InterlockedExchange(&g.detaching,0);return;
    }
    BOOL own_popup=g.popup_active&&owned_popup_window()!=NULL;
    popup_kill_timer();popup_active(FALSE);if(own_popup)EndMenu();
    g.gesture=GESTURE_NONE;if(GetCapture()==g.list_view)ReleaseCapture();
    restore_clips_at_depth(0);g.paint_depth=0;
    if(g.timer&&IsWindow(g.list_view))KillTimer(g.list_view,g.timer);
    g.timer=0;
    /* GPU HWND, registered class and any reentrant render are additional
       callback roots. Keep both subclasses and the lifetime reference until
       all of them are proven gone, then retry on this UI thread. */
    if(g.gpu_rendering||!ndc_gpu_cleanup()) {
        if(IsWindow(g.list_view))g.timer=SetTimer(g.list_view,(UINT_PTR)&g,250,NULL);
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        gpu_publish_status();InterlockedExchange(&g.detaching,0);return;
    }
    gpu_publish_status();
    if(g.gpu_holes){HeapFree(GetProcessHeap(),0,g.gpu_holes);g.gpu_holes=NULL;g.gpu_hole_capacity=0;}
    if(IsWindow(g.list_view)) {
        RemoveWindowSubclass(g.list_view,list_subclass,(UINT_PTR)g_module);
    }
    if(IsWindow(g.def_view))RemoveWindowSubclass(g.def_view,parent_subclass,(UINT_PTR)g_module);
    DWORD_PTR reference=0;
    BOOL list_remaining=IsWindow(g.list_view)&&GetWindowSubclass(g.list_view,list_subclass,(UINT_PTR)g_module,&reference);
    BOOL parent_remaining=IsWindow(g.def_view)&&GetWindowSubclass(g.def_view,parent_subclass,(UINT_PTR)g_module,&reference);
    if(list_remaining||parent_remaining) {
        /* No detached acknowledgement or release while either callback is
           still reachable. Watchdog/UI timer will retry, with input failed open. */
        if(list_remaining)g.timer=SetTimer(g.list_view,(UINT_PTR)&g,250,NULL);
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        InterlockedExchange(&g.detaching,0);return;
    }
    if(IsWindow(g.list_view)) {
        RemovePropW(g.list_view,OWNER_PROPERTY);
        RedrawWindow(g.list_view,NULL,NULL,RDW_INVALIDATE|RDW_ERASE|RDW_NOCHILDREN);
    }
    ndc_render_cleanup();
    ndc_visibility_close(&g.visibility);
    ndc_positions_close(&g.positions);
    InterlockedExchange(&g.attached,0);
    if(g.shared) {
        InterlockedExchange((volatile LONG *)&g.shared->header.attached,0);
        if(reason)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,(LONG)reason);
        NdcRect none={0};event_publish(YUE_EVENT_SHUTDOWN,0,none,-1,0);
    }
    if(g.detached_event)SetEvent(g.detached_event);
}
static BOOL ui_barrier(void) {
    HWND candidates[]={g.def_view,g.list_view,g.barrier_window};
    for(int i=0;i<3;i++) {
        HWND window=candidates[i];
        if(IsWindow(window)&&GetWindowThreadProcessId(window,NULL)==g.ui_thread) {
            DWORD_PTR result=0;
            return SendMessageTimeoutW(window,WM_NULL,0,0,SMTO_ABORTIFHUNG|SMTO_BLOCK,2000,&result)!=0;
        }
    }
    return FALSE;
}
static DWORD WINAPI watchdog(void *unused) {
    (void)unused;
    for(;;) {
        if(WaitForSingleObject(g.detached_event,250)==WAIT_OBJECT_0)break;
        uint64_t heartbeat=g.shared?g.shared->header.heartbeat:0;
        if(g.fail_open||WaitForSingleObject(g.host_process,0)==WAIT_OBJECT_0||GetTickCount64()-heartbeat>HOST_TIMEOUT_MS) {
            InterlockedExchange(&g.fail_open,1);
            DWORD_PTR ignored=0;
            if(IsWindow(g.def_view))SendMessageTimeoutW(g.def_view,g_command_message,YUE_CMD_SHUTDOWN,0,
                SMTO_ABORTIFHUNG|SMTO_BLOCK,1000,&ignored);
            if(g.attached&&IsWindow(g.list_view))SendMessageTimeoutW(g.list_view,g_command_message,YUE_CMD_SHUTDOWN,0,
                SMTO_ABORTIFHUNG|SMTO_BLOCK,1000,&ignored);
            if(!g.attached)break;
        }
    }
    InterlockedExchange(&g_closing,1);
    /* A quiescent callback stack does not prove that a registered HHOOK
       cannot call us again. Keep all maps/code pinned until the validated
       host acknowledges Unhook, or the OS has removed its dead-host hook. */
    BOOL hook_removed=FALSE;
    for(int wait=0;wait<200;wait++) {
        LONG flags=g.shared?InterlockedCompareExchange((volatile LONG *)&g.shared->header.flags,0,0):0;
        if((flags&YUE_FLAG_BOOTSTRAP_REMOVED)||WaitForSingleObject(g.host_process,0)==WAIT_OBJECT_0) {
            hook_removed=TRUE;break;
        }
        Sleep(10);
    }
    if(!hook_removed) {
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        return 0;
    }
    /* A nested menu can leave an outer subclass callback on-stack. Never free
       its code merely because detach has signalled from a nested callback. */
    for(int wait=0;wait<200&&InterlockedCompareExchange(&g_callback_depth,0,0);wait++)Sleep(10);
    if(InterlockedCompareExchange(&g_callback_depth,0,0)||!ui_barrier()) {
        /* Fail open, retain the module reference until Explorer exits. */
        if(g.shared)InterlockedExchange((volatile LONG *)&g.shared->header.lastError,ERROR_BUSY);
        return 0;
    }
    HMODULE reference=g.lifetime_reference;
    if(g.gpu_shared)UnmapViewOfFile(g.gpu_shared);
    if(g.gpu_mapping)CloseHandle(g.gpu_mapping);
    if(g.shared)UnmapViewOfFile(g.shared);
    if(g.mapping)CloseHandle(g.mapping);
    if(g.host_process)CloseHandle(g.host_process);
    if(g.detached_event)CloseHandle(g.detached_event);
    if(g.ack_event)CloseHandle(g.ack_event);
    ZeroMemory(&g,sizeof(g));
    FreeLibraryAndExitThread(reference,0);
    return 0;
}
static BOOL attach_ui(DWORD host_pid,HWND host_window,HWND receiving_window) {
    if(g.shared||InterlockedCompareExchange(&g_closing,0,0))return FALSE;
    WCHAR mapping_name[128];wsprintfW(mapping_name,L"%s%lu",YUE_MAP_PREFIX,host_pid);
    HANDLE mapping=OpenFileMappingW(FILE_MAP_READ|FILE_MAP_WRITE,FALSE,mapping_name);
    if(!mapping)return FALSE;
    YueShared *shared=(YueShared *)MapViewOfFile(mapping,FILE_MAP_READ|FILE_MAP_WRITE,0,0,sizeof(YueShared));
    if(!shared){CloseHandle(mapping);return FALSE;}
    DWORD host_owner=0,view_owner=0,parent_owner=0;
    GetWindowThreadProcessId(host_window,&host_owner);
    HWND def_view=(HWND)(UINT_PTR)shared->header.defView,list_view=(HWND)(UINT_PTR)shared->header.listView;
    DWORD view_thread=GetWindowThreadProcessId(list_view,&view_owner);
    DWORD parent_thread=GetWindowThreadProcessId(def_view,&parent_owner);
    WCHAR class_name[64]={0};GetClassNameW(list_view,class_name,64);
    BOOL valid=shared->header.magic==YUE_CORE_MAGIC&&shared->header.abi==YUE_CORE_ABI&&
        shared->header.hostPid==(int32_t)host_pid&&shared->header.hostWindow==(uint64_t)(UINT_PTR)host_window&&
        host_owner==host_pid&&IsWindow(host_window)&&receiving_window==def_view&&
        view_owner==GetCurrentProcessId()&&parent_owner==GetCurrentProcessId()&&
        view_thread==GetCurrentThreadId()&&parent_thread==view_thread&&
        lstrcmpW(class_name,L"SysListView32")==0&&GetParent(list_view)==def_view&&
        !GetPropW(list_view,OWNER_PROPERTY);
    if(!valid) {
        InterlockedExchange((volatile LONG *)&shared->header.lastError,ERROR_INVALID_DATA);
        UnmapViewOfFile(shared);CloseHandle(mapping);return FALSE;
    }
    WCHAR ack_name[128];wsprintfW(ack_name,L"Local\\YueNativeDesktopCore.Ack.%lu",host_pid);
    HANDLE ack=OpenEventW(EVENT_MODIFY_STATE,FALSE,ack_name);
    if(!ack) {
        DWORD error=GetLastError();
        InterlockedExchange((volatile LONG *)&shared->header.lastError,error?error:ERROR_INVALID_HANDLE);
        UnmapViewOfFile(shared);CloseHandle(mapping);return FALSE;
    }
    HANDLE process=OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,host_pid);
    HANDLE detached=CreateEventW(NULL,TRUE,FALSE,NULL);HMODULE reference=NULL;
    if(!process||!detached||!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        (LPCWSTR)(const void *)&attach_ui,&reference)) {
        DWORD error=GetLastError();if(process)CloseHandle(process);if(detached)CloseHandle(detached);CloseHandle(ack);
        InterlockedExchange((volatile LONG *)&shared->header.lastError,error);
        UnmapViewOfFile(shared);CloseHandle(mapping);return FALSE;
    }
    ZeroMemory(&g,sizeof(g));g.mapping=mapping;g.shared=shared;g.host_process=process;
    g.detached_event=detached;g.ack_event=ack;g.lifetime_reference=reference;g.def_view=def_view;g.list_view=list_view;
    g.host_window=host_window;g.ui_thread=view_thread;g.barrier_window=GetAncestor(def_view,GA_ROOT);
    QueryPerformanceFrequency(&g.qpc_frequency);
    g.snapshot_sequence=-1;
    g.rejected_sequence=INT32_MIN;
    /* Internal lifetime ownership starts before the first callback is added;
       only the shared acknowledgement waits for fully initialized GPU state. */
    InterlockedExchange(&g.attached,1);
    BOOL installed=SetPropW(list_view,OWNER_PROPERTY,g_module)&&
        SetWindowSubclass(def_view,parent_subclass,(UINT_PTR)g_module,0)&&
        SetWindowSubclass(list_view,list_subclass,(UINT_PTR)g_module,0);
    if(installed)g.timer=SetTimer(list_view,(UINT_PTR)&g,250,NULL);
    if(!installed||!g.timer) {
        DWORD error=GetLastError();
        detach_ui(error?error:ERROR_INVALID_FUNCTION);
        HANDLE cleanup=CreateThread(NULL,0,watchdog,NULL,0,NULL);
        if(cleanup)CloseHandle(cleanup);
        /* If no cleanup worker can be created, retain the module/map even
           after fail-open. Never free code from a still-reachable callback. */
        return FALSE;
    }
    stable_snapshot();
    InterlockedExchange((volatile LONG *)&shared->header.nativePid,(LONG)GetCurrentProcessId());
    InterlockedExchange((volatile LONG *)&shared->header.nativeTid,(LONG)view_thread);
    InterlockedExchange((volatile LONG *)&shared->header.lastError,0);
    HANDLE thread=CreateThread(NULL,0,watchdog,NULL,0,NULL);
    if(!thread) {
        DWORD error=GetLastError();detach_ui(error?error:ERROR_NOT_ENOUGH_MEMORY);
        /* Catastrophic worker creation failure: the normal detach proof still
           runs, but the lifetime reference remains pinned until process exit. */
        return FALSE;
    }
    CloseHandle(thread);MemoryBarrier();
    if(shared->header.flags&YUE_FLAG_GPU) {
        WCHAR gpu_name[128];wsprintfW(gpu_name,L"%s%lu",YUE_GPU_MAP_PREFIX,host_pid);
        g.gpu_mapping=OpenFileMappingW(FILE_MAP_READ|FILE_MAP_WRITE,FALSE,gpu_name);
        if(g.gpu_mapping)g.gpu_shared=(YueGpuShared *)MapViewOfFile(g.gpu_mapping,FILE_MAP_READ|FILE_MAP_WRITE,0,0,YUE_GPU_MAP_BYTES);
        if(g.gpu_shared&&(g.gpu_shared->magic!=YUE_GPU_MAGIC||g.gpu_shared->abi!=YUE_GPU_ABI||
            g.gpu_shared->hostPid!=(int32_t)host_pid)) {
            UnmapViewOfFile(g.gpu_shared);g.gpu_shared=NULL;
        }
        if(g.gpu_shared) {
            ndc_gpu_lifetime_callbacks(gpu_callback_enter,gpu_callback_leave);
            g.gpu_rendering=1;
            ndc_gpu_initialize(g_module,g.def_view,g.list_view,TRUE,TRUE);
            g.gpu_rendering=0;gpu_publish_status();
        } else InterlockedExchange((volatile LONG *)&shared->header.lastError,ERROR_INVALID_HANDLE);
    }
    if(g.fail_open){detach_ui(ERROR_TIMEOUT);return TRUE;}
    /* External acknowledgement includes completed GPU initialization/status.
       The internal attached flag already protects bootstrap/watchdog lifetime. */
    InterlockedExchange((volatile LONG *)&shared->header.attached,1);
    /* Clear any preceding GDI renderer once. GPU updates thereafter leave
       the Shell HDC alone and only replace the owned composition surface. */
    RedrawWindow(g.list_view,NULL,NULL,RDW_INVALIDATE|RDW_ERASE|RDW_NOCHILDREN);
    repaint();return TRUE;
}
__declspec(dllexport) unsigned GetAbiVersion(void) {return YUE_CORE_ABI;}
__declspec(dllexport) LRESULT CALLBACK CoreHookProc(int code,WPARAM wp,LPARAM lp) {
    InterlockedIncrement(&g_callback_depth);
    if(!g_bootstrap_message) {
        g_bootstrap_message=RegisterWindowMessageW(YUE_BOOTSTRAP_MESSAGE);
        g_command_message=RegisterWindowMessageW(YUE_COMMAND_MESSAGE);
        g_items_message=RegisterWindowMessageW(L"Yue.NativeDesktopCore.ItemsChanged.v1");
        g_gpu_message=RegisterWindowMessageW(L"Yue.NativeDesktopCore.GpuRender.v1");
    }
    if(code>=0&&lp&&!InterlockedCompareExchange(&g_closing,0,0)) {
        CWPSTRUCT *message=(CWPSTRUCT *)lp;
        if(message->message==g_bootstrap_message)attach_ui((DWORD)message->wParam,(HWND)message->lParam,message->hwnd);
        if(!InterlockedCompareExchange(&g_closing,0,0)&&g.shared)
            InterlockedIncrement((volatile LONG *)&g.shared->header.hookCount);
    }
    LRESULT result=CallNextHookEx(NULL,code,wp,lp);
    InterlockedDecrement(&g_callback_depth);return result;
}
BOOL WINAPI DllMain(HINSTANCE instance,DWORD reason,LPVOID reserved) {
    (void)reserved;
    if(reason==DLL_PROCESS_ATTACH){g_module=instance;DisableThreadLibraryCalls(instance);}
    return TRUE;
}
