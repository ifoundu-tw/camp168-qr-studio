#ifndef YUE_DESKTOP_POSITIONS_H
#define YUE_DESKTOP_POSITIONS_H
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "../core_abi.h"

/* Explorer UI-thread only. No PIDL or COM pointer is accepted from IPC. */
typedef struct NdcDesktopPositions { void *view; void *view2; HWND def_view,list_view; DWORD thread; } NdcDesktopPositions;
HRESULT ndc_positions_open(NdcDesktopPositions *state,HWND def_view,HWND list_view);
void ndc_positions_close(NdcDesktopPositions *state);
HRESULT ndc_positions_apply(NdcDesktopPositions *state,const YueItem *planned,int planned_count,
    const YueItem *previous,int previous_count,int *applied_count);
/* The guard runs after all COM lookups/validation and immediately before the
   first mutation. NULL preserves the offline/legacy helper API contract. */
HRESULT ndc_positions_apply_guarded(NdcDesktopPositions *state,const YueItem *planned,int planned_count,
    const YueItem *previous,int previous_count,int *applied_count,
    BOOL (*still_current)(void *),void *context);
#endif
