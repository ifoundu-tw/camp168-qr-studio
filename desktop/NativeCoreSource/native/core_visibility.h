#ifndef YUE_CORE_VISIBILITY_H
#define YUE_CORE_VISIBILITY_H
#include <windows.h>
#include "../core_abi.h"
#ifdef __cplusplus
extern "C" {
#endif
typedef struct NdcVisibility {void *implementation;uint32_t generation,hidden_count;HRESULT fault;int32_t receipt_phase,receipt_stage,receipt_item;} NdcVisibility;
enum NdcVisibilityStage {NDC_VIS_BEFORE_REMOVE=1,NDC_VIS_AFTER_REMOVE,NDC_VIS_AFTER_ADD,NDC_VIS_AFTER_SET,NDC_VIS_RESTORE_ADD,NDC_VIS_RESTORE_SET};
enum NdcVisibilityReceiptPhase {NDC_RECEIPT_UNKNOWN=0,NDC_RECEIPT_COMMITTED=1,NDC_RECEIPT_NO_MUTATION=2,NDC_RECEIPT_UNCERTAIN=3,NDC_RECEIPT_RESTORED=4};
enum NdcVisibilityReceiptStage {NDC_RECEIPT_NONE=0,NDC_RECEIPT_SCOPE=1,NDC_RECEIPT_CAPTURE=2,NDC_RECEIPT_SOURCE=3,NDC_RECEIPT_CACHE=4,NDC_RECEIPT_IDENTITY=5,NDC_RECEIPT_SOURCE_MISSING=6,NDC_RECEIPT_ACTUAL_MISSING=7,NDC_RECEIPT_HIDDEN_POSITION=8,NDC_RECEIPT_PREVIOUS=9,NDC_RECEIPT_CATALOGUE=10,NDC_RECEIPT_OMITTED_HIDDEN=11,NDC_RECEIPT_GUARD=12,NDC_RECEIPT_ADD=13,NDC_RECEIPT_SET=14,NDC_RECEIPT_REMOVE=15,NDC_RECEIPT_READBACK=16,NDC_RECEIPT_COMMIT=17,NDC_RECEIPT_OUTER_PREFLIGHT=18};
/* UI-thread binding of validated positions.view/view2. No desktop factory. */
HRESULT ndc_visibility_bind(NdcVisibility *,void *folder_view,void *folder_view2,HWND def_view,HWND list_view);
HRESULT ndc_visibility_apply(NdcVisibility *,YueItem *planned,int count,const YueItem *previous,int previous_count,BOOL change_visibility,BOOL (*still_current)(void *),void *context);
HRESULT ndc_visibility_restore(NdcVisibility *);
HRESULT ndc_visibility_close(NdcVisibility *);
#ifdef __cplusplus
}
#endif
#endif
