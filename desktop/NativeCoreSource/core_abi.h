#ifndef YUE_DESKTOP_CORE_ABI_H
#define YUE_DESKTOP_CORE_ABI_H
#include <stdint.h>
#include <wchar.h>

#define YUE_CORE_MAGIC 0x59444331u
#define YUE_CORE_ABI 4u
#define YUE_MAX_GROUPS 32
#define YUE_MAX_ITEMS 2048
#define YUE_EVENT_CAPACITY 64
#define YUE_BOOTSTRAP_MESSAGE L"Yue.NativeDesktopCore.Bootstrap.v1"
#define YUE_COMMAND_MESSAGE L"Yue.NativeDesktopCore.Command.v1"
#define YUE_MAP_PREFIX L"Local\\YueNativeDesktopCore.Probe."
/* All geometry is physical LISTVIEW CLIENT coordinates. No raw PIDLs cross IPC. */
#define YUE_CMD_REFRESH 1
#define YUE_CMD_SHUTDOWN 2
#define YUE_CMD_DIAGNOSTIC 3
#define YUE_CMD_APPLY_BATCH 4
#define YUE_CMD_APPLY_VIEWPORT 5
#define YUE_FLAG_BATCH_PENDING 8
#define YUE_FLAG_ICON_DRAG_ACTIVE 16
#define YUE_FLAG_GLOBAL_LAYOUT_LOCKED 32
#define YUE_ITEM_APPLY_POSITION 1
#define YUE_ITEM_VIEW_HIDDEN 2
#define YUE_DIAG_CREATE_RECT 1
#define YUE_DIAG_MOVE_GROUP 2
#define YUE_DIAG_RESIZE_GROUP 3
#define YUE_DIAG_MOVE_ACTIVE 4
#define YUE_DIAG_MOVE_FINAL 5
#define YUE_DIAG_VERIFY_GROUP 6
#define YUE_DIAG_POPUP_MENU 7
#define YUE_DIAG_QUERY_REDRAW 8
#define YUE_DIAG_QUERY_GPU 9
#define YUE_DIAG_CANCEL_GESTURE 10
#define YUE_EVENT_CREATE 1
#define YUE_EVENT_GEOMETRY 2
#define YUE_EVENT_ITEMS_CHANGED 3
/* Type3 buttons&1: original Shell drag handler returned; index is copied drag
   source and x/y is immediate drop point in ListView client pixels. Width/height
   remain zero. Cancellation is decided by host position readback, not this bit.
   reserved[0]==1: insertion metadata present; groupId target frame,
   reserved[1] slot after excluding the whole selected batch,
   reserved[2] frozen snapshot sequence. ABI2 size is unchanged. */
#define YUE_EVENT_REMOVE_GROUP 4
#define YUE_EVENT_ERROR 5
#define YUE_EVENT_SHUTDOWN 6
#define YUE_EVENT_GESTURE_TRACE 7
#define YUE_EVENT_SCROLL 8
#define YUE_TRACE_RELEASE 1
#define YUE_TRACE_MENU_OPEN 2
#define YUE_TRACE_MENU_CLOSE 3
#define YUE_TRACE_CANCEL 4
#define YUE_TRACE_MENU_VISIBLE 5
#define YUE_TRACE_MENU_ERROR 6
#define YUE_TRACE_MENU_EVIDENCE 7
#define YUE_TRACE_REDRAW_COUNTS 8
#define YUE_TRACE_REDRAW_STYLE 9
#define YUE_FLAG_DIAGNOSTICS 1
#define YUE_FLAG_GPU 2
#define YUE_FLAG_BOOTSTRAP_REMOVED 4

#pragma pack(push, 1)
typedef struct YueGroup {
    int32_t id,x,y,width,height;
    uint32_t color; /* COLORREF */
    int32_t reserved[2]; /* [0] background alpha; [1] first visible logical row. */
    wchar_t title[80];
} YueGroup; /* 192 bytes on Windows */
typedef struct YueItem {
    int32_t index,groupId,x,y;
    int32_t flags,reserved[3]; /* flags2 hidden/index -1; reserved[0..1] PIDL hash, [2] logical rank. */
} YueItem; /* 32 bytes */
typedef struct YueEvent {
    int32_t sequence,type,groupId,x,y,width,height,index,buttons;
    int32_t reserved[7];
} YueEvent; /* 64 bytes */
typedef struct YueHeader {
    uint32_t magic,abi;
    int32_t hostPid,flags;
    uint64_t hostWindow,defView,listView;
    volatile int32_t sequence,groupCount,itemCount,attached;
    volatile int32_t nativePid,nativeTid,lastError,eventWrite;
    volatile int32_t eventRead,paintCount,itemDrawCount,hookCount;
    volatile int32_t commandSequence,commandAck,commandOp,diagnosticResult;
    int32_t pointX,pointY,pointX2,pointY2,groupId,reserved; /* reserved: native-owned PopupActive 0/1 */
    volatile uint64_t heartbeat;
    int32_t reservedTail[6];
    int32_t visibilityGeneration,hiddenCount,visibilityFault;
    /* Native command receipt, published before commandAck. Phase2 proves no
       COM mutation and unchanged ownership ledger for this exact snapshot. */
    int32_t receiptCommand,receiptSnapshot,receiptPhase,receiptStage,receiptItem;
} YueHeader; /* 192 bytes */
typedef struct YueShared {
    YueHeader header;
    YueGroup groups[YUE_MAX_GROUPS];
    YueItem items[YUE_MAX_ITEMS];
    YueEvent events[YUE_EVENT_CAPACITY];
} YueShared;
#pragma pack(pop)
#endif
