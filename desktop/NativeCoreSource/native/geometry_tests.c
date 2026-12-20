#include "core_geometry.h"
#ifdef NDEBUG
#undef NDEBUG
#endif
#include <assert.h>
#include <stdio.h>
int main(void) {
    NdcRect r=ndc_rect_normalize(500,350,100,50);
    assert(r.left==100&&r.top==50&&r.right==500&&r.bottom==350);
    assert(ndc_frame_hit(r,100,50,6,32)==(NDC_HIT_LEFT|NDC_HIT_TOP));
    assert(ndc_frame_hit(r,499,349,6,32)==(NDC_HIT_RIGHT|NDC_HIT_BOTTOM));
    assert(ndc_frame_hit(r,200,65,6,32)==NDC_HIT_TITLE);
    assert(ndc_frame_hit(r,200,100,6,32)==NDC_HIT_NONE);
    assert(ndc_frame_hit(r,500,350,6,32)==NDC_HIT_NONE);
    NdcRect moved=ndc_rect_drag(r,NDC_HIT_TITLE,-200,10,160,100);
    assert(moved.left==-100&&moved.right==300&&moved.top==60&&moved.bottom==360);
    NdcRect resized=ndc_rect_drag(r,NDC_HIT_LEFT|NDC_HIT_TOP,1000,1000,160,100);
    assert(resized.left==340&&resized.right==500&&resized.top==250&&resized.bottom==350);
    resized=ndc_rect_drag(r,NDC_HIT_RIGHT|NDC_HIT_BOTTOM,-1000,-1000,160,100);
    assert(resized.left==100&&resized.right==260&&resized.top==50&&resized.bottom==150);
    NdcRect created=ndc_rect_create(500,400,580,440);
    assert(created.left==500&&created.top==400&&created.right==580&&created.bottom==440);
    created=ndc_rect_create(500,400,420,440);
    assert(created.left==420&&created.top==400&&created.right==500&&created.bottom==440);
    created=ndc_rect_create(500,400,580,360);
    assert(created.left==500&&created.top==360&&created.right==580&&created.bottom==400);
    created=ndc_rect_create(500,400,420,360);
    assert(created.left==420&&created.top==360&&created.right==500&&created.bottom==400);
    created=ndc_rect_create(10,20,410,21);
    assert(created.left==10&&created.top==20&&created.right==410&&created.bottom==21);
    created=ndc_rect_create(10,20,11,21);
    assert(created.left==10&&created.top==20&&created.right==11&&created.bottom==21);
    created=ndc_rect_create(500,400,100,50);
    assert(created.left==100&&created.top==50&&created.right==500&&created.bottom==400);
    created=ndc_rect_create(10,20,10,300);
    assert(created.left==10&&created.top==20&&created.right==11&&created.bottom==300);
    created=ndc_rect_create(10,20,-50,20);
    assert(created.left==-50&&created.top==20&&created.right==10&&created.bottom==21);
    created=ndc_rect_create(10,20,10,20);
    assert(created.left==10&&created.top==20&&created.right==11&&created.bottom==21);
    assert(ndc_frame_hit((NdcRect){10,20,11,21},10,20,6,32)==NDC_HIT_TITLE);
    assert(ndc_frame_hit((NdcRect){10,20,11,100},10,35,6,32)==NDC_HIT_TITLE);
    assert(ndc_frame_hit((NdcRect){10,20,11,100},10,99,6,32)==(NDC_HIT_RIGHT|NDC_HIT_BOTTOM));
    assert(ndc_frame_hit((NdcRect){10,20,90,21},40,20,6,32)==NDC_HIT_TITLE);
    assert(ndc_frame_hit((NdcRect){10,20,90,21},10,20,6,32)==(NDC_HIT_LEFT|NDC_HIT_BOTTOM));
    NdcRect small=ndc_rect_create(500,400,580,440);
    moved=ndc_rect_drag(small,NDC_HIT_TITLE,7,-3,1,1);
    assert(moved.left==507&&moved.top==397&&moved.right-moved.left==80&&moved.bottom-moved.top==40);
    resized=ndc_rect_drag(small,NDC_HIT_RIGHT|NDC_HIT_BOTTOM,-1000,-1000,1,1);
    assert(resized.left==500&&resized.top==400&&resized.right==501&&resized.bottom==401);
    puts("geometry: 26 checks passed");
    return 0;
}
