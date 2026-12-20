#ifndef YUE_CORE_GEOMETRY_H
#define YUE_CORE_GEOMETRY_H
#include <stdint.h>

typedef struct NdcRect { int32_t left, top, right, bottom; } NdcRect;
enum NdcHit {
    NDC_HIT_NONE=0, NDC_HIT_LEFT=1, NDC_HIT_TOP=2,
    NDC_HIT_RIGHT=4, NDC_HIT_BOTTOM=8, NDC_HIT_TITLE=16
};
NdcRect ndc_rect_normalize(int32_t x1,int32_t y1,int32_t x2,int32_t y2);
NdcRect ndc_rect_create(int32_t x1,int32_t y1,int32_t x2,int32_t y2);
int ndc_rect_contains(NdcRect r,int32_t x,int32_t y);
int ndc_frame_hit(NdcRect r,int32_t x,int32_t y,int32_t grip,int32_t title_height);
NdcRect ndc_rect_drag(NdcRect initial,int hit,int32_t dx,int32_t dy,int32_t minimum_width,int32_t minimum_height);
typedef struct NdcInsertionItem { int32_t index,group_id,x,y; } NdcInsertionItem;
typedef struct NdcInsertionMarker { int32_t active,group_id,index,x,top,bottom; } NdcInsertionMarker;
/* Sort frozen actual anchors after excluding every selected source. Exact-Y
   rows use floor(midpoint(rowY+spacingY/2, nextRowCenter)); X < anchor+sx/2
   selects before that item, otherwise the selected row's end. */
void ndc_insertion_sort(NdcInsertionItem *items,int count);
int ndc_insertion_resolve(const NdcInsertionItem *items,int count,NdcRect frame,
    int group_id,int title_height,int spacing_x,int spacing_y,int x,int y,NdcInsertionMarker *marker);
NdcRect ndc_insertion_bounds(const NdcInsertionMarker *marker);
typedef struct NdcViewport {int columns,rows,total_rows,row_offset,max_row;NdcRect track,thumb;int overflow;} NdcViewport;
/* The scrollbar, including its 3-pixel outer gap, fits within the right
   25-pixel gutter. Columns always reserve exactly 25 pixels on each side. */
int ndc_viewport_scrollbar_width(int requested_width);
void ndc_viewport_layout(NdcRect frame,int title_height,int spacing_x,int spacing_y,int scrollbar_width,int members,int offset,NdcViewport *view);
int ndc_viewport_thumb_row(const NdcViewport *view,int thumb_top);
#endif
