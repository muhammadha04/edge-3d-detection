"""Mastersroom chair (campus_chair_01..06, office swivel chair): same method as the lobby chairs (Data/train/scripts on the lab PC),
paths for the cloud workspace."""
import json,sys,numpy as np,cv2
R='/home/claude/work/edge-3d-detection'; sys.path.insert(0,R+'/Tools/annotation')
from qd3d.session import Session
from qd3d.geometry import world_to_depth_pixel
D='/home/claude/3ddataset/light/mastersroom/sessions/'; SA,SB=D+'20261221_170137_mastersroom',D+'20261221_170445_mastersroom'
X='/home/claude/m3d/'; OUT=X+'work/'
VS=.01; GX=np.arange(-.42,.42,VS)+VS/2; GY=np.arange(-.02,1.24,VS)+VS/2
IDS=[f'campus_chair_0{i}' for i in range(1,7)]
MASKS={SA:'/tmp/ft/labelsam_170137.json',SB:'/tmp/ft/labelsam_170445.json'}
def grid(): return np.stack(np.meshgrid(GX,GY,GX,indexing='ij'),-1).reshape(-1,3)
def sam_mask(c,W,H):
    m=np.zeros((H,W),np.uint8)
    for p in c['polys']: cv2.fillPoly(m,[np.array(p,np.int32)],1)
    return m
def masks(sess,i):
    try: L=json.load(open(MASKS[sess]))
    except FileNotFoundError: return {}
    return {e['frame_id']:(e,c) for e in L if not e.get('skip') for c in e.get('chairs',[]) if c['object_id']==i and c.get('polys')}
def w2(b,P): return b.bottom_center+P[:,:1]*b.right+P[:,1:2]*np.array([0,1.,0])+P[:,2:]*b.forward
def views(i,sessions=(SA,SB),want=None,step=1):
    """(session, rec, box, camera, depth, depth record, outline) of the frames that show chair i"""
    for s in sessions:
        S=Session(s); mk=masks(s,i)
        for r in S.frames[::step]:
            if want and not want(r['frame_id']): continue
            gb=[g.box_world for g in S.gt_boxes(r) if g.object_id==i]
            if not gb: continue
            b=gb[0]; cam=S.camera(r); c,ok=cam.world_to_pixel(b.center[None])
            if not ok[0] or not(-200<c[0,0]<1480 and -200<c[0,1]<1160): continue
            d,dr=S.depth(r.get('depth_frame',r['frame_id']))
            if d is not None: yield s,r,b,cam,d,dr,mk.get(r['frame_id'])
