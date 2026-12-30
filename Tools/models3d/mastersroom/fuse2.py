"""Pass 2 (as lobby fuse2.py): all 6 copies straight into one aligned, mirrored grid; hits and free space counted separately."""
import numpy as np,cv2
from concurrent.futures import ProcessPoolExecutor
from common import *
from merge_chair import rot
def tf(kind,i):
    m=np.load(OUT+kind+'_merged.npz'); r=m['mirror']; c,s=np.cos(r[1]),np.sin(r[1]); p=m['poses'][i-1]
    base=lambda G:np.stack([c*G[:,0]+s*G[:,2]+r[0]*c,G[:,1],-s*G[:,0]+c*G[:,2]-r[0]*s],1)
    return lambda G:rot(p,base(G))
def work(a):
    kind,k=a; G=grid(); t=tf(kind,k); Q=[t(G),t(G*[-1,1,1])]; n=len(G); A={x:np.zeros(n,np.float32) for x in('T','W','Hit','Free','In','Vis')}
    for s,r,b,cam,d,dr,mk in views(f'{kind}_chair_0{k}'):
        if s!=SA: mk=None  # the second recording's outlines are kept for checking
        Dd=d.astype(np.float32)/1000; H,Wd=d.shape; e=cv2.dilate(Dd,np.ones((3,3)))-cv2.erode(np.where(Dd>0,Dd,9),np.ones((3,3))); good=(Dd>0)&(e<.05+.03*Dd)
        if mk: M=cv2.dilate(sam_mask(mk[1],mk[0]['W'],mk[0]['H']),np.ones((3,3),np.uint8))
        for q in Q:
            P=w2(b,q); u,v,z,va=world_to_depth_pixel(P,dr['reprojection_matrix'],dr['zbuffer_params'],d.shape)
            if not .35<np.median(z)<2.3: break
            ui,vi=np.round(u).astype(int),np.round(v).astype(int); idx=np.where(va&(ui>=0)&(ui<Wd)&(vi>=0)&(vi<H))[0]; dd=Dd[vi[idx],ui[idx]]; sd=dd-z[idx]; g=good[vi[idx],ui[idx]]; w=1/np.maximum(z[idx],.6)**2
            j=g&(sd>-.012); A['T'][idx[j]]+=(np.clip(sd/.03,-1,1)*w)[j]; A['W'][idx[j]]+=w[j]; j=(dd>0)&(abs(sd)<.012); A['Hit'][idx[j]]+=w[j]; j=(dd>0)&(sd>.03); A['Free'][idx[j]]+=w[j]
            if mk:
                px,o=cam.world_to_pixel(P); pi=np.round(px).astype(int); seen=np.zeros(n,bool); seen[idx]=(sd>-.05)&(dd>0)
                j=np.where(o&seen&(pi[:,0]>=0)&(pi[:,0]<mk[0]['W'])&(pi[:,1]>=0)&(pi[:,1]<mk[0]['H']))[0]; A['Vis'][j]+=1; A['In'][j]+=M[pi[j,1],pi[j,0]]
    return kind,A
if __name__=='__main__':
    with ProcessPoolExecutor(2) as ex: o=list(ex.map(work,[('campus',k) for k in range(1,7)]))
    N=(len(GX),len(GY),len(GX)); np.savez_compressed(OUT+'campus_f2.npz',**{x:sum(a[x] for _,a in o).reshape(N) for x in o[0][1]})
    d=np.load(OUT+'campus_f2.npz'); E=d['Hit']/(d['Hit']+d['Free']+.5); S=d['In']/np.maximum(d['Vis'],1); c=len(GX)//2
    Z=lambda A,x:cv2.resize((np.clip(A[x-1:x+1].mean(0).T[::-1],0,1)*255).astype(np.uint8),(420,630),interpolation=cv2.INTER_NEAREST)
    T=lambda A,y:cv2.resize((np.clip(A[:,y-1:y+1].mean(1).T[::-1],0,1)*255).astype(np.uint8),(420,420),interpolation=cv2.INTER_NEAREST)
    cv2.imwrite(X+'results/campus_slices.jpg',np.hstack([Z(E,c),Z(E,c+28),Z(S,c),Z(S,c+28)]))
    cv2.imwrite(X+'results/campus_top.jpg',np.hstack([T(S,y) for y in (5,10,20,30,45)]))
