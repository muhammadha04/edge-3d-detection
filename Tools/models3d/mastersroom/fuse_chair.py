"""Pass 1 (as lobby fuse_chair.py): each chair's recorded depth -> signed distance grid in its own box frame + silhouette votes."""
import numpy as np,cv2
from concurrent.futures import ProcessPoolExecutor
from common import *
TR=.03
def work(i):
    G=grid(); n=len(G); T=np.zeros(n,np.float32); W=T.copy(); In=T.copy(); Vis=T.copy(); used=0
    for s,r,b,cam,d,dr,mk in views(i,(SA,),step=2):
        P=w2(b,G); u,v,z,va=world_to_depth_pixel(P,dr['reprojection_matrix'],dr['zbuffer_params'],d.shape); H,Wd=d.shape
        if np.median(z)>2.6 or np.median(z)<.35: continue
        Dd=d.astype(np.float32)/1000; e=cv2.dilate(Dd,np.ones((3,3)))-cv2.erode(np.where(Dd>0,Dd,9),np.ones((3,3))); good=(Dd>0)&(e<.05+.03*Dd)
        ui,vi=np.round(u).astype(int),np.round(v).astype(int); idx=np.where(va&(ui>=0)&(ui<Wd)&(vi>=0)&(vi<H))[0]; q=Dd[vi[idx],ui[idx]]; sd=q-z[idx]
        g=good[vi[idx],ui[idx]]&(sd>-TR); w=1/np.maximum(z[idx],.5)**2; T[idx[g]]+=(np.clip(sd/TR,-1,1)*w)[g]; W[idx[g]]+=w[g]; used+=1
        if mk:
            en,ch=mk; M=cv2.dilate(sam_mask(ch,en['W'],en['H']),np.ones((5,5),np.uint8)); px,o=cam.world_to_pixel(P); pi=np.round(px).astype(int)
            seen=np.zeros(n,bool); seen[idx]=(sd>-.06)&(q>0); kk=o&seen&(pi[:,0]>=0)&(pi[:,0]<en['W'])&(pi[:,1]>=0)&(pi[:,1]<en['H']); j=np.where(kk)[0]; Vis[j]+=1; In[j]+=M[pi[j,1],pi[j,0]]
    N=(len(GX),len(GY),len(GX)); np.savez_compressed(OUT+i+'.npz',T=T.reshape(N),W=W.reshape(N),In=In.reshape(N),Vis=Vis.reshape(N)); return i,used
if __name__=='__main__':
    with ProcessPoolExecutor(2) as ex:
        for o in ex.map(work,IDS): print(*o,flush=True)
