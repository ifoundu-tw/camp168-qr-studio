#define UNICODE
#define _UNICODE
#include "core_visibility.h"
#include <shlobj.h>
#include <shobjidl.h>
#include <commctrl.h>
#include <string.h>
#ifndef NDC_VISIBILITY_TEST_CHECKPOINT
#define NDC_VISIBILITY_TEST_CHECKPOINT(stage,index) S_OK
#endif
static const IID legacy_iid={0x37a378c0,0xf82d,0x11ce,{0xae,0x65,0x08,0,0x2b,0x2e,0x12,0x62}};
struct Entry {PITEMID_CHILD pidl;uint64_t hash;POINT original,last_owned;bool hidden,selected,presence_pending;};
struct Impl {IFolderView *view;IFolderView2 *view2;IShellFolderView *legacy;IShellFolder *folder;IShellView *shell;HWND def_view,list_view;DWORD thread;int count;Entry entries[YUE_MAX_ITEMS];bool needs_refresh;};
struct Live {PITEMID_CHILD pidl;uint64_t hash;POINT position;int index;bool selected;};
static uint64_t pidl_hash(PCUIDLIST_RELATIVE pidl){const BYTE *bytes=(const BYTE *)pidl;UINT size=ILGetSize(pidl);uint64_t hash=UINT64_C(14695981039346656037);for(UINT i=0;i<size;i++){hash^=bytes[i];hash*=UINT64_C(1099511628211);}return hash;}
static uint64_t item_hash(const YueItem &item){return (uint64_t)(uint32_t)item.reserved[0]|((uint64_t)(uint32_t)item.reserved[1]<<32);}
static bool same(Impl *s,PCUIDLIST_RELATIVE a,PCUIDLIST_RELATIVE b){HRESULT hr=s->folder->CompareIDs(SHCIDS_CANONICALONLY,a,b);return SUCCEEDED(hr)&&HRESULT_CODE(hr)==0;}
static HRESULT scope(Impl *s){return s&&s->thread==GetCurrentThreadId()&&IsWindow(s->def_view)&&IsWindow(s->list_view)&&GetParent(s->list_view)==s->def_view?S_OK:HRESULT_FROM_WIN32(ERROR_INVALID_WINDOW_HANDLE);}
static void status(NdcVisibility *state){auto s=(Impl *)state->implementation;uint32_t count=0;if(s)for(int i=0;i<s->count;i++)if(s->entries[i].hidden)count++;state->hidden_count=count;}
static void free_live(Live *live,int count){for(int i=0;i<count;i++)if(live[i].pidl)CoTaskMemFree(live[i].pidl);}
static int find(Impl *s,PCUIDLIST_RELATIVE pidl){uint64_t hash=pidl_hash(pidl);for(int i=0;i<s->count;i++)if(s->entries[i].pidl&&s->entries[i].hash==hash&&same(s,s->entries[i].pidl,pidl))return i;for(int i=0;i<s->count;i++)if(s->entries[i].pidl&&s->entries[i].hash!=hash&&same(s,s->entries[i].pidl,pidl))return i;return -1;}
static int live_find(Impl *s,const Live *live,int count,PCUIDLIST_RELATIVE pidl){uint64_t hash=pidl_hash(pidl);for(int i=0;i<count;i++)if(live[i].hash==hash&&same(s,live[i].pidl,pidl))return i;for(int i=0;i<count;i++)if(live[i].hash!=hash&&same(s,live[i].pidl,pidl))return i;return -1;}
static HRESULT capture(Impl *s,Live *live,int *count){
    *count=0;HRESULT hr=scope(s);if(FAILED(hr))return hr;int total=0;hr=s->view->ItemCount(SVGIO_ALLVIEW,&total);
    if(FAILED(hr))return hr;if(total<0||total>YUE_MAX_ITEMS||ListView_GetItemCount(s->list_view)!=total)return HRESULT_FROM_WIN32(ERROR_RETRY);
    for(int i=0;i<total;i++){Live item={};item.index=i;hr=s->view->Item(i,&item.pidl);if(FAILED(hr)||!item.pidl){if(item.pidl)CoTaskMemFree(item.pidl);return FAILED(hr)?hr:E_FAIL;}
        item.hash=pidl_hash(item.pidl);hr=s->view->GetItemPosition(item.pidl,&item.position);if(FAILED(hr)){CoTaskMemFree(item.pidl);return hr;}
        item.selected=(ListView_GetItemState(s->list_view,i,LVIS_SELECTED)&LVIS_SELECTED)!=0;live[(*count)++]=item;
    }return S_OK;
}
static HRESULT adopt(Impl *s,const Live &live){
    int index=find(s,live.pidl);if(index>=0){auto &entry=s->entries[index];PITEMID_CHILD clone=ILClone(live.pidl);if(!clone)return E_OUTOFMEMORY;CoTaskMemFree(entry.pidl);entry.pidl=clone;entry.hash=live.hash;return S_OK;}
    if(s->count>=YUE_MAX_ITEMS)return HRESULT_FROM_WIN32(ERROR_BUFFER_OVERFLOW);PITEMID_CHILD clone=ILClone(live.pidl);if(!clone)return E_OUTOFMEMORY;
    auto &entry=s->entries[s->count++];entry={};entry.pidl=clone;entry.hash=live.hash;entry.original=entry.last_owned=live.position;return S_OK;
}
/* A rejected preflight must not even change the cached ownership ledger.
   Work on cloned PIDLs until the first COM mutation, then transfer the entire
   ledger for either commit or the existing conservative presence recovery. */
static void discard_cache(Impl *s){if(!s)return;for(int i=0;i<s->count;i++)if(s->entries[i].pidl)CoTaskMemFree(s->entries[i].pidl);HeapFree(GetProcessHeap(),0,s);}
static HRESULT stage_cache(Impl *current,Impl **result){
    *result=nullptr;auto staged=(Impl *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,sizeof(Impl));if(!staged)return E_OUTOFMEMORY;
    *staged=*current;staged->count=0;
    for(int i=0;i<current->count;i++){Entry entry=current->entries[i];entry.pidl=ILClone(entry.pidl);if(!entry.pidl){discard_cache(staged);return E_OUTOFMEMORY;}staged->entries[staged->count++]=entry;}
    *result=staged;return S_OK;
}
static void commit_cache(Impl *current,Impl *staged){
    for(int i=0;i<current->count;i++)if(current->entries[i].pidl)CoTaskMemFree(current->entries[i].pidl);
    CopyMemory(current->entries,staged->entries,sizeof(current->entries));current->count=staged->count;current->needs_refresh=staged->needs_refresh;
    staged->count=0;discard_cache(staged);
}
extern "C" HRESULT ndc_visibility_bind(NdcVisibility *state,void *fv,void *fv2,HWND def_view,HWND list_view){
    if(!state||!fv||!fv2)return E_INVALIDARG;if(state->implementation){auto current=(Impl *)state->implementation;return current->view==fv&&current->def_view==def_view&&current->list_view==list_view?scope(current):E_UNEXPECTED;}
    auto s=(Impl *)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,sizeof(Impl));if(!s)return E_OUTOFMEMORY;
    s->view=(IFolderView *)fv;s->view2=(IFolderView2 *)fv2;s->view->AddRef();s->view2->AddRef();s->def_view=def_view;s->list_view=list_view;s->thread=GetCurrentThreadId();
    HRESULT hr=scope(s);if(SUCCEEDED(hr))hr=s->view->QueryInterface(legacy_iid,(void **)&s->legacy);
    if(SUCCEEDED(hr))hr=s->view->GetFolder(IID_PPV_ARGS(&s->folder));if(SUCCEEDED(hr))hr=s->view->QueryInterface(IID_PPV_ARGS(&s->shell));
    if(FAILED(hr)){if(s->legacy)s->legacy->Release();if(s->folder)s->folder->Release();if(s->shell)s->shell->Release();s->view2->Release();s->view->Release();HeapFree(GetProcessHeap(),0,s);state->fault=hr;return hr;}
    state->implementation=s;state->fault=S_OK;return S_OK;
}
static HRESULT checkpoint(int stage,int index){(void)stage;(void)index;return NDC_VISIBILITY_TEST_CHECKPOINT(stage,index);}
static HRESULT source_snapshot(Impl *s,Live *items,int *count){
    *count=0;IEnumIDList *enumerator=nullptr;HRESULT hr=s->folder->EnumObjects(s->def_view,SHCONTF_FOLDERS|SHCONTF_NONFOLDERS|SHCONTF_INCLUDEHIDDEN,&enumerator);
    if(FAILED(hr))return hr;if(!enumerator)return S_OK;
    for(int n=0;n<=YUE_MAX_ITEMS;n++){PITEMID_CHILD value=nullptr;hr=enumerator->Next(1,&value,nullptr);if(hr!=S_OK){if(value)CoTaskMemFree(value);enumerator->Release();return hr==S_FALSE?S_OK:hr;}
        if(n==YUE_MAX_ITEMS){CoTaskMemFree(value);break;}items[n]={};items[n].pidl=value;items[n].hash=pidl_hash(value);(*count)++;}
    enumerator->Release();return HRESULT_FROM_WIN32(ERROR_MORE_DATA);
}
static bool on_monitor(Impl *s,POINT point){
    MapWindowPoints(s->list_view,nullptr,&point,1);HMONITOR monitor=MonitorFromPoint(point,MONITOR_DEFAULTTONULL);MONITORINFO info={};info.cbSize=sizeof(info);
    if(!monitor||!GetMonitorInfoW(monitor,&info))return false;

    return point.x>=info.rcMonitor.left&&point.y>=info.rcMonitor.top&&point.x<info.rcMonitor.right&&point.y<info.rcMonitor.bottom;
}
static HRESULT fallback_point(Impl *s,POINT *point){
    HMONITOR monitor=MonitorFromWindow(s->def_view,MONITOR_DEFAULTTOPRIMARY);MONITORINFO info={};info.cbSize=sizeof(info);if(!monitor||!GetMonitorInfoW(monitor,&info))return E_FAIL;
    *point={info.rcWork.left+25,info.rcWork.top+40};MapWindowPoints(nullptr,s->list_view,point,1);return on_monitor(s,*point)?S_OK:E_FAIL;
}
static bool fallback_safe(Impl *s,POINT point){MapWindowPoints(s->list_view,nullptr,&point,1);HMONITOR monitor=MonitorFromPoint(point,MONITOR_DEFAULTTONULL);MONITORINFO info={};info.cbSize=sizeof(info);if(!monitor||!GetMonitorInfoW(monitor,&info))return false;
    DWORD spacing=(DWORD)SendMessageW(s->list_view,LVM_GETITEMSPACING,FALSE,0);int sx=LOWORD(spacing),sy=HIWORD(spacing);if(sx<1)sx=60;if(sy<1)sy=65;
    return point.x>=info.rcWork.left&&point.y>=info.rcWork.top&&(int64_t)point.x+sx<=info.rcWork.right&&(int64_t)point.y+sy<=info.rcWork.bottom;
}
static HRESULT wait_refreshed_sources(Impl *s,const Live *sources,int source_count){
    ULONGLONG until=GetTickCount64()+2000;
    SHELLFLAGSTATE flags={};SHGetSettings(&flags,SSF_SHOWALLOBJECTS);
    for(;;){
        Live live[YUE_MAX_ITEMS]={};int count=0;HRESULT hr=capture(s,live,&count);bool pending=false;
        if(SUCCEEDED(hr))for(int i=0;i<source_count;i++){
            if(find(s,sources[i].pidl)>=0)continue;
            PCUITEMID_CHILD pidl=sources[i].pidl;SFGAOF attributes=SFGAO_HIDDEN;
            HRESULT attr=s->folder->GetAttributesOf(1,&pidl,&attributes);
            if(SUCCEEDED(attr)&&(attributes&SFGAO_HIDDEN)&&!flags.fShowAllObjects)continue;
            if(live_find(s,live,count,pidl)<0){pending=true;break;}
        }
        free_live(live,count);
        if(FAILED(hr))return hr;
        if(!pending)return S_OK;
        if(GetTickCount64()>=until)return HRESULT_FROM_WIN32(ERROR_RETRY);
        MSG message;int pumped=0;
        while(pumped++<32&&PeekMessageW(&message,nullptr,0,0,PM_REMOVE)){if(message.message==WM_QUIT){PostQuitMessage((int)message.wParam);return HRESULT_FROM_WIN32(ERROR_CANCELLED);}TranslateMessage(&message);DispatchMessageW(&message);}
        MsgWaitForMultipleObjects(0,nullptr,FALSE,5,QS_ALLINPUT);
    }
}
extern "C" HRESULT ndc_visibility_restore(NdcVisibility *state){
    if(!state)return E_INVALIDARG;
    auto s=(Impl *)state->implementation;
    if(!s){state->hidden_count=0;state->fault=S_OK;return S_OK;}
    HRESULT hr=scope(s);if(FAILED(hr)){state->fault=hr;return hr;}
    DWORD folder_flags=0;hr=s->view2->GetCurrentFolderFlags(&folder_flags);if(FAILED(hr)){state->fault=hr;return hr;}
    const bool external_arrangement=(folder_flags&5)!=0;
    bool changed=false,warned=external_arrangement;
    Live sources[YUE_MAX_ITEMS]={},live[YUE_MAX_ITEMS]={};int source_count=0,live_count=0;
    PCUITEMID_CHILD pidls[YUE_MAX_ITEMS]={},move_pidls[YUE_MAX_ITEMS]={};POINT points[YUE_MAX_ITEMS]={},move_points[YUE_MAX_ITEMS]={};int entries[YUE_MAX_ITEMS]={};bool preserve[YUE_MAX_ITEMS]={};int targets=0,moves=0;
    status(state);
    if(state->hidden_count||s->needs_refresh)hr=source_snapshot(s,sources,&source_count);
    for(int index=0;SUCCEEDED(hr)&&index<s->count;index++)if(s->entries[index].hidden&&live_find(s,sources,source_count,s->entries[index].pidl)<0){
        s->entries[index].hidden=false;s->entries[index].presence_pending=false;s->needs_refresh=true;changed=warned=true;
    }
    if(SUCCEEDED(hr)&&s->needs_refresh){hr=s->shell->Refresh();if(SUCCEEDED(hr))hr=wait_refreshed_sources(s,sources,source_count);}
    if(SUCCEEDED(hr))hr=capture(s,live,&live_count);
    for(int index=0;SUCCEEDED(hr)&&index<s->count;index++){
        auto &entry=s->entries[index];if(!entry.hidden)continue;
        int existing=live_find(s,live,live_count,entry.pidl);
        if(existing<0){
            hr=checkpoint(NDC_VIS_RESTORE_ADD,index);if(FAILED(hr))break;
            PITEMID_CHILD clone=ILClone(entry.pidl);if(!clone){hr=E_OUTOFMEMORY;break;}
            entry.presence_pending=true;UINT added=0;hr=s->legacy->AddObject(clone,&added);if(FAILED(hr))break;
        }
        POINT wanted=entry.last_owned;
        const bool external_visible=existing>=0&&!entry.presence_pending&&(live[existing].position.x!=wanted.x||live[existing].position.y!=wanted.y);
        const bool keep=external_arrangement||external_visible;
        if(external_visible){wanted=live[existing].position;warned=true;}
        if(!keep&&!on_monitor(s,wanted)){
            warned=true;hr=s->view->GetItemPosition(entry.pidl,&wanted);
            if(FAILED(hr)||!fallback_safe(s,wanted))hr=fallback_point(s,&wanted);
            if(FAILED(hr)||!fallback_safe(s,wanted)){if(SUCCEEDED(hr))hr=E_FAIL;break;}
        }
        if(!keep){hr=checkpoint(NDC_VIS_RESTORE_SET,index);if(FAILED(hr))break;entry.presence_pending=true;move_pidls[moves]=entry.pidl;move_points[moves++]=wanted;}
        entries[targets]=index;pidls[targets]=entry.pidl;points[targets]=wanted;preserve[targets++]=keep;
    }
    free_live(live,live_count);live_count=0;
    /* AutoArrange/Snap was enabled outside this core. Respect that policy:
       restore owned presence, not coordinates that the Shell will reject. */
    if(SUCCEEDED(hr)&&moves)hr=s->view->SelectAndPositionItems((UINT)moves,move_pidls,move_points,0xc0000080u);
    if(SUCCEEDED(hr))hr=capture(s,live,&live_count);
    for(int i=0;SUCCEEDED(hr)&&i<targets;i++){
        int actual=live_find(s,live,live_count,pidls[i]);
        if(actual<0){hr=HRESULT_FROM_WIN32(ERROR_INVALID_DATA);break;}
        if(external_arrangement)points[i]=live[actual].position;
        if(live[actual].position.x!=points[i].x||live[actual].position.y!=points[i].y||!on_monitor(s,points[i]))hr=HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
    }
    if(SUCCEEDED(hr))for(int i=0;i<targets;i++){
        auto &entry=s->entries[entries[i]];
        if(entry.selected&&!preserve[i]){int actual=live_find(s,live,live_count,entry.pidl);hr=s->view->SelectItem(live[actual].index,SVSI_SELECT);if(FAILED(hr))break;}
        entry.last_owned=points[i];entry.hidden=false;entry.presence_pending=false;changed=true;
    }
    free_live(live,live_count);free_live(sources,source_count);
    if(SUCCEEDED(hr))s->needs_refresh=false;
    status(state);if(changed)state->generation++;
    state->fault=FAILED(hr)?hr:(warned?S_FALSE:S_OK);return state->fault;
}
extern "C" HRESULT ndc_visibility_close(NdcVisibility *state){
    if(!state)return E_INVALIDARG;status(state);auto s=(Impl *)state->implementation;if(state->hidden_count||(s&&s->needs_refresh))return HRESULT_FROM_WIN32(ERROR_BUSY);if(!s)return S_OK;
    for(int i=0;i<s->count;i++)if(s->entries[i].pidl)CoTaskMemFree(s->entries[i].pidl);s->legacy->Release();s->folder->Release();s->shell->Release();s->view2->Release();s->view->Release();HeapFree(GetProcessHeap(),0,s);state->implementation=nullptr;return S_OK;
}
extern "C" HRESULT ndc_visibility_apply(NdcVisibility *state,YueItem *plan,int count,const YueItem *previous,int previous_count,BOOL change_visibility,BOOL(*guard)(void *),void *context){
    if(!state)return E_INVALIDARG;const HRESULT prior_fault=state->fault;state->receipt_phase=NDC_RECEIPT_UNKNOWN;state->receipt_stage=NDC_RECEIPT_SCOPE;state->receipt_item=-1;
    if(count<0||count>YUE_MAX_ITEMS||previous_count<0||previous_count>YUE_MAX_ITEMS||(!plan&&count)||(!previous&&previous_count))return E_INVALIDARG;
    auto current=(Impl *)state->implementation;HRESULT hr=scope(current);if(FAILED(hr)){state->fault=hr;return hr;}
    auto s=current;
    DWORD folder_flags=0;hr=s->view2->GetCurrentFolderFlags(&folder_flags);if(FAILED(hr)||(folder_flags&5)){state->fault=FAILED(hr)?hr:HRESULT_FROM_WIN32(ERROR_INVALID_STATE);return state->fault;}
    state->receipt_stage=NDC_RECEIPT_CACHE;hr=stage_cache(current,&s);if(FAILED(hr)){state->fault=hr;return hr;}
    Live live[YUE_MAX_ITEMS]={},sources[YUE_MAX_ITEMS]={};int live_count=0,source_count=0;int mapping[YUE_MAX_ITEMS]={};bool was_hidden[YUE_MAX_ITEMS]={},retire[YUE_MAX_ITEMS]={};bool mutated=false;
    state->receipt_stage=NDC_RECEIPT_CAPTURE;
    hr=capture(s,live,&live_count);
    status(state);if(SUCCEEDED(hr)&&state->hidden_count){state->receipt_stage=NDC_RECEIPT_SOURCE;hr=source_snapshot(s,sources,&source_count);}
    for(int i=0;SUCCEEDED(hr)&&i<live_count;i++){state->receipt_stage=NDC_RECEIPT_CACHE;state->receipt_item=i;hr=adopt(s,live[i]);}
    for(int i=0;SUCCEEDED(hr)&&i<count;i++){
        state->receipt_stage=NDC_RECEIPT_IDENTITY;state->receipt_item=i;
        uint64_t hash=item_hash(plan[i]);if(!hash||(plan[i].flags&~3)||plan[i].index< -1||((plan[i].flags&2)&&plan[i].groupId<=0)){hr=E_INVALIDARG;break;}
        for(int j=0;j<i;j++)if(item_hash(plan[j])==hash){hr=E_INVALIDARG;break;}if(FAILED(hr))break;
        int found=-1;for(int j=0;j<s->count;j++)if(s->entries[j].hash==hash){if(found>=0){hr=HRESULT_FROM_WIN32(ERROR_DUP_NAME);break;}found=j;}
        if(FAILED(hr))break;if(found<0){hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}mapping[i]=found;auto &entry=s->entries[found];was_hidden[i]=entry.hidden;
        bool desired_hidden=(plan[i].flags&2)!=0;if(!change_visibility&&desired_hidden!=entry.hidden){hr=E_INVALIDARG;break;}
        if(entry.hidden&&live_find(s,sources,source_count,entry.pidl)<0){state->receipt_stage=NDC_RECEIPT_SOURCE_MISSING;hr=HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);break;}
        int actual=live_find(s,live,live_count,entry.pidl);
        if(!entry.hidden&&actual<0){state->receipt_stage=NDC_RECEIPT_ACTUAL_MISSING;hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}
        /* Refresh can re-add an owned hidden PIDL at a different Shell-assigned
           position. Authorize this appearance against the fresh baseline;
           never replace its older recovery position with that appearance. */
        if(desired_hidden){POINT expected=actual>=0?live[actual].position:entry.last_owned;if(plan[i].x!=expected.x||plan[i].y!=expected.y){state->receipt_stage=NDC_RECEIPT_HIDDEN_POSITION;hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}}
        if(actual>=0&&((plan[i].flags&1)||desired_hidden||entry.hidden)){state->receipt_stage=NDC_RECEIPT_PREVIOUS;bool proven=false;for(int p=0;p<previous_count;p++)if(item_hash(previous[p])==hash){
            proven=true;if(previous[p].x!=live[actual].position.x||previous[p].y!=live[actual].position.y||(entry.hidden&&((previous[p].flags&YUE_ITEM_VIEW_HIDDEN)||previous[p].index!=live[actual].index)))hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}
            if(!proven)hr=HRESULT_FROM_WIN32(ERROR_RETRY);}
    }
    for(int i=0;SUCCEEDED(hr)&&i<live_count;i++){bool known=false;for(int j=0;j<count;j++)if(item_hash(plan[j])==live[i].hash){known=true;break;}if(!known){state->receipt_stage=NDC_RECEIPT_CATALOGUE;state->receipt_item=i;hr=HRESULT_FROM_WIN32(ERROR_RETRY);}}
    for(int i=0;SUCCEEDED(hr)&&i<s->count;i++)if(s->entries[i].hidden){bool included=false;for(int j=0;j<count;j++)if(mapping[j]==i){included=true;break;}
        if(!included){if(live_find(s,sources,source_count,s->entries[i].pidl)>=0){state->receipt_stage=NDC_RECEIPT_OMITTED_HIDDEN;state->receipt_item=i;hr=HRESULT_FROM_WIN32(ERROR_RETRY);}else retire[i]=true;}}
    free_live(sources,source_count);source_count=0;
    if(SUCCEEDED(hr)&&guard&&!guard(context)){state->receipt_stage=NDC_RECEIPT_GUARD;state->receipt_item=-1;hr=E_ABORT;}
    for(int i=0;SUCCEEDED(hr)&&i<count;i++)if(!(plan[i].flags&2)&&was_hidden[i]){
        state->receipt_stage=NDC_RECEIPT_ADD;state->receipt_item=i;
        auto &entry=s->entries[mapping[i]];int actual=live_find(s,live,live_count,entry.pidl);
        if(guard&&!guard(context)){hr=E_ABORT;break;}
        if(actual<0){UINT index=0;PITEMID_CHILD clone=ILClone(entry.pidl);if(!clone){hr=E_OUTOFMEMORY;break;}entry.presence_pending=true;mutated=true;hr=s->legacy->AddObject(clone,&index);if(SUCCEEDED(hr))hr=checkpoint(NDC_VIS_AFTER_ADD,i);}
    }
    PCUITEMID_CHILD pidls[YUE_MAX_ITEMS]={};POINT positions[YUE_MAX_ITEMS]={};int moved=0;
    for(int i=0;SUCCEEDED(hr)&&i<count;i++)if(!(plan[i].flags&2)&&((plan[i].flags&1)||was_hidden[i])){pidls[moved]=s->entries[mapping[i]].pidl;positions[moved++]={plan[i].x,plan[i].y};}
    if(SUCCEEDED(hr)&&moved){state->receipt_stage=NDC_RECEIPT_SET;state->receipt_item=-1;if(guard&&!guard(context))hr=E_ABORT;else{for(int i=0;i<count;i++)if(!(plan[i].flags&2)&&was_hidden[i])s->entries[mapping[i]].presence_pending=true;mutated=true;hr=s->view->SelectAndPositionItems((UINT)moved,pidls,positions,0xc0000080u);if(SUCCEEDED(hr))hr=checkpoint(NDC_VIS_AFTER_SET,-1);}}
    for(int i=0;SUCCEEDED(hr)&&i<count;i++)if(plan[i].flags&2){
        state->receipt_stage=NDC_RECEIPT_REMOVE;state->receipt_item=i;
        auto &entry=s->entries[mapping[i]];int actual=live_find(s,live,live_count,entry.pidl);
        if(SUCCEEDED(hr)&&actual>=0){if(!entry.hidden){entry.last_owned=live[actual].position;entry.selected=live[actual].selected;}
            if(guard&&!guard(context))hr=E_ABORT;if(SUCCEEDED(hr))hr=checkpoint(NDC_VIS_BEFORE_REMOVE,i);
            if(SUCCEEDED(hr)){entry.hidden=true;mutated=true;UINT removed=0;hr=s->legacy->RemoveObject(entry.pidl,&removed);if(SUCCEEDED(hr))hr=checkpoint(NDC_VIS_AFTER_REMOVE,i);}}
    }
    if(SUCCEEDED(hr)){state->receipt_stage=NDC_RECEIPT_READBACK;state->receipt_item=-1;hr=capture(s,sources,&source_count);}
    for(int i=0;SUCCEEDED(hr)&&i<source_count;i++){int entry=find(s,sources[i].pidl);bool known=false;for(int j=0;j<count;j++)if(mapping[j]==entry){known=true;break;}if(!known)hr=HRESULT_FROM_WIN32(ERROR_RETRY);}
    for(int i=0;SUCCEEDED(hr)&&i<count;i++){auto &entry=s->entries[mapping[i]];int actual=live_find(s,sources,source_count,entry.pidl);bool hidden=(plan[i].flags&2)!=0;
        if(hidden?(actual>=0):(actual<0)){hr=HRESULT_FROM_WIN32(ERROR_RETRY);break;}
        if(!hidden&&((plan[i].flags&1)||was_hidden[i])&&(sources[actual].position.x!=plan[i].x||sources[actual].position.y!=plan[i].y)){hr=HRESULT_FROM_WIN32(ERROR_INVALID_DATA);break;}
        plan[i].index=hidden?-1:sources[actual].index;
    }
    if(SUCCEEDED(hr)&&guard&&!guard(context)){state->receipt_stage=NDC_RECEIPT_GUARD;state->receipt_item=-1;hr=E_ABORT;}
    if(SUCCEEDED(hr))for(int i=0;i<count;i++){auto &entry=s->entries[mapping[i]];entry.hidden=(plan[i].flags&2)!=0;entry.presence_pending=false;if(!entry.hidden){
        if((plan[i].flags&1)||was_hidden[i])entry.last_owned={plan[i].x,plan[i].y};
        if(was_hidden[i]&&entry.selected){mutated=true;s->view->SelectItem(plan[i].index,SVSI_SELECT);}}
        else {plan[i].x=entry.last_owned.x;plan[i].y=entry.last_owned.y;}}
    if(SUCCEEDED(hr))for(int i=0;i<s->count;i++)if(retire[i]){s->entries[i].hidden=false;s->entries[i].presence_pending=false;s->needs_refresh=true;}
    free_live(live,live_count);free_live(sources,source_count);
    if(FAILED(hr)){
        HRESULT failed=hr;
        if(!mutated){discard_cache(s);const bool safe=prior_fault==S_OK&&guard&&guard(context);state->receipt_phase=safe?NDC_RECEIPT_NO_MUTATION:NDC_RECEIPT_UNKNOWN;status(state);state->fault=safe?S_OK:failed;return failed;}
        commit_cache(current,s);state->receipt_phase=NDC_RECEIPT_UNCERTAIN;status(state);
        HRESULT restored=ndc_visibility_restore(state);if(FAILED(restored))return restored;
        state->receipt_phase=NDC_RECEIPT_RESTORED;state->fault=failed;return failed;
    }
    commit_cache(current,s);status(state);if(change_visibility)state->generation++;state->fault=S_OK;
    state->receipt_phase=NDC_RECEIPT_COMMITTED;state->receipt_stage=NDC_RECEIPT_COMMIT;state->receipt_item=-1;return S_OK;
}
