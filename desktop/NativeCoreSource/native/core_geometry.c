#include "core_geometry.h"
#include <stdlib.h>

NdcRect ndc_rect_normalize(int32_t x1,int32_t y1,int32_t x2,int32_t y2) {
    NdcRect r={x1<x2?x1:x2,y1<y2?y1:y2,x1>x2?x1:x2,y1>y2?y1:y2};
    return r;
}
NdcRect ndc_rect_create(int32_t x1,int32_t y1,int32_t x2,int32_t y2) {
    NdcRect r=ndc_rect_normalize(x1,y1,x2,y2);
    /* Preserve every drawn positive extent. Only a degenerate axis needs
       one physical pixel so GDI and the shared bounds stay well-defined. */
    if(r.left==r.right){if(r.right<INT32_MAX)r.right++;else r.left--;}
    if(r.top==r.bottom){if(r.bottom<INT32_MAX)r.bottom++;else r.top--;}
    return r;
}
int ndc_rect_contains(NdcRect r,int32_t x,int32_t y) {
    return x>=r.left && x<r.right && y>=r.top && y<r.bottom;
}
int ndc_frame_hit(NdcRect r,int32_t x,int32_t y,int32_t grip,int32_t title_height) {
    if (!ndc_rect_contains(r,x,y)) return NDC_HIT_NONE;
    int32_t width=r.right-r.left,height=r.bottom-r.top;
    int32_t gx=(width-1)/2,gy=(height-1)/2;
    if(gx>grip)gx=grip;if(gy>grip)gy=grip;
    if(gx<0)gx=0;if(gy<0)gy=0;
    if(title_height>height)title_height=height;
    if(title_height<1)title_height=1;
    int hit=0;
    if (x<r.left+gx) hit|=NDC_HIT_LEFT;
    else if (x>=r.right-gx) hit|=NDC_HIT_RIGHT;
    if (y<r.top+gy) hit|=NDC_HIT_TOP;
    else if (y>=r.bottom-gy) hit|=NDC_HIT_BOTTOM;
    /* Thin lines retain a move region, while their endpoints can resize
       both axes. A 1x1 frame necessarily has just one move hit target. */
    if(!gx&&gy&&((hit&(NDC_HIT_TOP|NDC_HIT_BOTTOM))||y>=r.top+title_height))hit|=NDC_HIT_RIGHT;
    if(!gy&&gx&&(hit&(NDC_HIT_LEFT|NDC_HIT_RIGHT)))hit|=NDC_HIT_BOTTOM;
    return hit?hit:(y<r.top+title_height?NDC_HIT_TITLE:NDC_HIT_NONE);
}
NdcRect ndc_rect_drag(NdcRect r,int hit,int32_t dx,int32_t dy,int32_t minw,int32_t minh) {
    if (hit==NDC_HIT_TITLE) {
        r.left+=dx;r.right+=dx;r.top+=dy;r.bottom+=dy;
        return r;
    }
    if (hit&NDC_HIT_LEFT) {
        r.left+=dx;
        if (r.right-r.left<minw) r.left=r.right-minw;
    }
    if (hit&NDC_HIT_RIGHT) {
        r.right+=dx;
        if (r.right-r.left<minw) r.right=r.left+minw;
    }
    if (hit&NDC_HIT_TOP) {
        r.top+=dy;
        if (r.bottom-r.top<minh) r.top=r.bottom-minh;
    }
    if (hit&NDC_HIT_BOTTOM) {
        r.bottom+=dy;
        if (r.bottom-r.top<minh) r.bottom=r.top+minh;
    }
    return r;
}
static int insertion_compare(const void *left,const void *right) {
    const NdcInsertionItem *a=(const NdcInsertionItem *)left,*b=(const NdcInsertionItem *)right;
    if(a->y!=b->y)return a->y<b->y?-1:1;
    if(a->x!=b->x)return a->x<b->x?-1:1;
    return a->index==b->index?0:(a->index<b->index?-1:1);
}
void ndc_insertion_sort(NdcInsertionItem *items,int count) {
    if(items&&count>1)qsort(items,(size_t)count,sizeof(*items),insertion_compare);
}
static int32_t insertion_clamp(int64_t value,int32_t minimum,int32_t maximum) {
    return value<minimum?minimum:(value>maximum?maximum:(int32_t)value);
}
int ndc_insertion_resolve(const NdcInsertionItem *items,int count,NdcRect frame,
    int group_id,int th,int sx,int sy,int x,int y,NdcInsertionMarker *marker) {
    if(!marker)return 0;
    *marker=(NdcInsertionMarker){0};
    if(count<0||(!items&&count)||group_id<=0||sx<1||sy<1||th<0||
       !ndc_rect_contains(frame,x,y)||frame.right-frame.left<20||frame.bottom-frame.top-th<12)return 0;
    int row_start=0,row_end=0,slot=0;
    int64_t marker_x=(int64_t)frame.left+25,marker_top=(int64_t)frame.top+th+10,marker_bottom=marker_top+sy-8;
    if(count) {
        for(;;) {
            row_end=row_start+1;while(row_end<count&&items[row_end].y==items[row_start].y)row_end++;
            if(row_end==count)break;
            int64_t sum=(int64_t)items[row_start].y+sy/2+(int64_t)items[row_end].y+sy/2;
            int64_t threshold=sum>=0?sum/2:-((-sum+1)/2);
            if((int64_t)y<threshold)break;
            row_start=row_end;
        }
        slot=row_end;
        for(int i=row_start;i<row_end;i++)if((int64_t)x<(int64_t)items[i].x+sx/2){slot=i;break;}
        marker_x=slot<row_end?(int64_t)items[slot].x-7:(int64_t)items[row_end-1].x+sx-7;
        marker_top=(int64_t)items[row_start].y-3;
        marker_bottom=(int64_t)items[row_start].y+sy-5;
    }
    marker->active=1;marker->group_id=group_id;marker->index=slot;
    marker->x=insertion_clamp(marker_x,frame.left+9,frame.right-10);
    marker->top=insertion_clamp(marker_top,frame.top+th+4,frame.bottom-8);
    marker->bottom=insertion_clamp(marker_bottom,marker->top+1,frame.bottom-5);
    return 1;
}
NdcRect ndc_insertion_bounds(const NdcInsertionMarker *marker) {
    if(!marker||!marker->active)return (NdcRect){0};
    return (NdcRect){marker->x-8,marker->top-4,marker->x+9,marker->bottom+5};
}
int ndc_viewport_scrollbar_width(int width){return width<0?0:(width>25?25:width);}
void ndc_viewport_layout(NdcRect frame,int th,int sx,int sy,int bar,int members,int offset,NdcViewport *v){
    if(!v)return;*v=(NdcViewport){0};if(sx<60)sx=60;if(sy<65)sy=65;bar=ndc_viewport_scrollbar_width(bar);if(members<0)members=0;
    int width=frame.right-frame.left,height=frame.bottom-frame.top;
    v->columns=width>50?(width-50)/sx:0;v->rows=height>th+16?(height-th-16)/sy:0;
    v->total_rows=v->columns?(members+v->columns-1)/v->columns:0;
    v->max_row=v->columns&&v->rows&&v->total_rows>v->rows?v->total_rows-v->rows:0;
    v->row_offset=offset<0?0:(offset>v->max_row?v->max_row:offset);
    v->overflow=v->columns>0&&v->rows>0&&v->total_rows>v->rows;
    if(!v->overflow||bar<4)return;
    v->track=(NdcRect){frame.right-bar,frame.top+th+3,frame.right-3,frame.bottom-3};
    int track=v->track.bottom-v->track.top,thumb=(int)(((int64_t)track*v->rows+v->total_rows/2)/v->total_rows);
    if(thumb<20)thumb=20;if(thumb>track)thumb=track;int travel=track-thumb;
    int top=(int)(((int64_t)travel*v->row_offset+v->max_row/2)/v->max_row);
    v->thumb=(NdcRect){v->track.left+2,v->track.top+top,v->track.right-2,v->track.top+top+thumb};
}
int ndc_viewport_thumb_row(const NdcViewport *v,int top){
    if(!v||!v->overflow)return 0;int travel=v->track.bottom-v->track.top-(v->thumb.bottom-v->thumb.top);if(travel<=0)return 0;
    top-=v->track.top;if(top<0)top=0;if(top>travel)top=travel;return(int)(((int64_t)top*v->max_row+travel/2)/travel);
}
