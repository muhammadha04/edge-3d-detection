import numpy as np,cv2,trimesh,struct
from concurrent.futures import ProcessPoolExecutor
from build_model import check,score,NAME
from common import *
from fuse2 import tf
from view_mesh import render
DST=X+'out/'
def over(a):
    k,V,F,pick=a
    for s,r,b,cam,d,dr,_ in views(f'campus_chair_0{k}',(SB,),lambda f:f==pick):
        im=cv2.imread(s+'/'+r['file']); px,ok=cam.world_to_pixel(w2(b,tf('campus',k)(V))); m=np.zeros(im.shape[:2],np.uint8)
        for q in np.round(px[F]).astype(np.int32): cv2.fillConvexPoly(m,q,1)
        e=im.copy(); e[m>0]=(e[m>0]*.45+np.array((90,230,60))*.55).astype(np.uint8); cs,_=cv2.findContours(m,cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_NONE); cv2.drawContours(e,cs,-1,(255,255,255),3)
        x0,y0=np.maximum(px.min(0)-90,0).astype(int); x1,y1=(px.max(0)+90).astype(int); x1,y1=min(x1,im.shape[1]),min(y1,im.shape[0])
        f=lambda q:cv2.resize(q[y0:y1,x0:x1],(int(420*(x1-x0)/(y1-y0)),420)); g=np.hstack([f(im),f(e)]); o=np.full((420,840,3),28,np.uint8); w=min(840,g.shape[1]); o[:,:w]=g[:,:w]; return o
if __name__=='__main__':
    import os; os.makedirs(DST,exist_ok=True)
    z=np.load(OUT+'campus_final.npz'); V=np.vstack([z['V'],z['LV']]); F=np.vstack([z['F'],z['LF']+len(z['V'])]); C=np.vstack([z['C'],np.full((len(z['LV']),3),38.)])
    with ProcessPoolExecutor(2) as ex:
        o,s=score(SB,V,F,1,ex); print(f'{NAME}: second recording, {len(o)} photos, {len(set(a[1] for a in o))} chairs: overlap {s[0]:.3f}, inside {s[1]:.3f}, covered {s[2]:.3f}; {len(V)} points {len(F)} triangles')
        by={}; [by.setdefault(a[1],[]).append(a) for a in o]; pk=[sorted(v,key=lambda a:a[2])[len(v)//2] for v in sorted(by.values(),key=len,reverse=True)[:4]]
        Q=list(ex.map(over,[(int(a[1][-1]),V,F,a[0]) for a in pk]))
    lo,hi=V.min(0),V.max(0); lo=np.array([-max(-lo[0],hi[0]),0,lo[2]]); hi=np.array([-lo[0],hi[1],hi[2]]); print('size w h d (cm)',((hi-lo)*100).round(1))
    # app format QDM1: unit box, bottom centre, Unity axes, same winding as LabChairScan.bytes
    U=(V-[0,0,(lo[2]+hi[2])/2])/[hi[0]-lo[0],hi[1],hi[2]-lo[2]]
    open(DST+NAME+'.bytes','wb').write(b'QDM1'+struct.pack('<II',len(U),len(F))+U.astype('<f4').tobytes()+F.astype('<i4').tobytes())
    G=V*[-1,1,1]; rgba=np.hstack([C[:,::-1],np.full((len(C),1),255)]).clip(0,255).astype(np.uint8); m=trimesh.Trimesh(G,F[:,[0,2,1]],vertex_colors=rgba,process=False); m.export(DST+NAME+'.glb'); m.export(DST+NAME+'.obj')
    R=np.hstack([render(V,F,a,e,span=1.35,C=C*1.15+8) for a,e in((30,25),(90,8),(0,12),(205,25))])
    W=1680; h=lambda t:cv2.putText(np.full((50,W,3),28,np.uint8),t,(15,35),0,.95,(255,255,255),2)
    cv2.imwrite(X+'results/mastersroom_model.jpg',np.vstack([h('Mastersroom chair: 3D model coloured from your photos'),R,h('On photos from the second recording (typical fit)')]+[np.hstack(Q[i:i+2]) for i in range(0,len(Q)-1,2)]))
