import numpy as np,sys
from scipy.ndimage import map_coordinates,gaussian_filter
from scipy.optimize import least_squares
from skimage.measure import marching_cubes
from common import OUT,VS,GX,GY,grid,IDS
O=np.array([GX[0],GY[0],GX[0]]); N=(len(GX),len(GY),len(GX))
def samp(V,P,cval,o=1): return map_coordinates(V,((P-O)/VS).T,order=o,cval=cval)
def rot(p,P):  # p=(dx,dy,dz,yaw): canonical -> instance
    c,s=np.cos(p[3]),np.sin(p[3]); return np.stack([c*P[:,0]+s*P[:,2]+p[0],P[:,1]+p[1],-s*P[:,0]+c*P[:,2]+p[2]],1)
def surf(T,W,minw):
    F=np.where(W>minw,T/np.maximum(W,1e-6),np.nan); V,_,n,_=marching_cubes(np.where(np.isnan(F),1,F),0,mask=~np.isnan(F)); V=V*VS+O; return V[V[:,1]>.03]
def field(T,W): return np.where(W>0,T/np.maximum(W,1e-6),1.)
def merge(kind):
    D=[np.load(OUT+f'{kind}_chair_0{i}.npz') for i in range(1,7)]; mw=[np.percentile(d['W'][d['W']>0],50)*.15 for d in D]
    S=[surf(d['T'],d['W'],m) for d,m in zip(D,mw)]; print(kind,'surface points',[len(s) for s in S])
    G=grid(); P=[np.zeros(4) for _ in D]; ref=None; rng=np.random.default_rng(0)
    for it in range(6):
        Ts=[];Ws=[];Is=[];Vs=[]
        for d,p in zip(D,P):
            Q=rot(p,G); w=samp(d['W'],Q,0); w=w/np.percentile(d['W'][d['W']>0],50); w=np.minimum(w,2); t=samp(field(d['T'],d['W']),Q,1.); Ts.append(t);Ws.append(w);Is.append(samp(d['In'],Q,0));Vs.append(samp(d['Vis'],Q,0))
        Ts,Ws=np.array(Ts),np.array(Ws)
        # robust mean over the copies: a table or a neighbour next to one chair is outvoted by the others
        med=np.array([np.median(Ts,0)])[0] if it==0 else F0.reshape(-1); rw=Ws/(1+((Ts-med)/.5)**2)**2; F=(Ts*rw).sum(0)/np.maximum(rw.sum(0),1e-6); F=np.where(Ws.sum(0)>.25,F,1.); F0=F.reshape(N)
        Fs=gaussian_filter(F0,1.0)
        if it==5: break
        new=[]
        for s,p in zip(S,P):
            q=s[rng.choice(len(s),min(6000,len(s)),False)]
            def res(p):  # instance -> canonical
                c,sn=np.cos(p[3]),np.sin(p[3]); a=q-p[:3]; return samp(Fs,np.stack([c*a[:,0]-sn*a[:,2],a[:,1],sn*a[:,0]+c*a[:,2]],1),1.)
            new.append(least_squares(res,p,loss='soft_l1',f_scale=.25,x_scale=[.01,.01,.01,.02],diff_step=1e-3).x)
        m=np.mean(new,0); P=[a-m for a in new]
    for i,p in enumerate(P): print(f'  copy {i+1}: shift {np.round(p[:3]*100,1)} cm, turn {np.degrees(p[3]):.1f} deg')
    # left-right symmetry: best mirror plane
    Fs=gaussian_filter(F0,1.0); V=surf(np.where(F0<1,F0,0),np.where(F0<1,1.,0),.5); q=V[rng.choice(len(V),8000)]
    def mir(p,A):
        c,s=np.cos(p[1]),np.sin(p[1]); n=np.array([c,0,-s]); d=A@n-p[0]; return A-2*d[:,None]*n
    r=min((least_squares(lambda p:samp(Fs,mir(p,q),1.),[x,y],loss='soft_l1',f_scale=.2,x_scale=[.01,.02],diff_step=1e-3) for x in(-.02,0,.02) for y in(-.06,0,.06)),key=lambda r:r.cost); print('  mirror plane offset %.1f cm, %.1f deg'%(r.x[0]*100,np.degrees(r.x[1])))
    # move so the mirror plane is x=0
    c,s=np.cos(r.x[1]),np.sin(r.x[1]); base=np.stack([c*G[:,0]+s*G[:,2]+r.x[0]*c,G[:,1],-s*G[:,0]+c*G[:,2]-r.x[0]*s],1); Mx=G*[-1,1,1]; bm=np.stack([c*Mx[:,0]+s*Mx[:,2]+r.x[0]*c,Mx[:,1],-s*Mx[:,0]+c*Mx[:,2]-r.x[0]*s],1)
    w=np.minimum(Ws,2).sum(0).reshape(N); In=np.array(Is).sum(0).reshape(N); Vi=np.array(Vs).sum(0).reshape(N); out={}
    a,b=samp(F0,base,1.),samp(F0,bm,1.); wa,wb=samp(w,base,0)+1e-3,samp(w,bm,0)+1e-3; out['F']=((a*wa+b*wb)/(wa+wb)).reshape(N); out['W']=(wa+wb).reshape(N)
    out['H']=((samp(In,base,0)+samp(In,bm,0))/np.maximum(samp(Vi,base,0)+samp(Vi,bm,0),1)).reshape(N); out['V']=(samp(Vi,base,0)+samp(Vi,bm,0)).reshape(N)
    np.savez_compressed(OUT+kind+'_merged.npz',**out,poses=np.array(P),mirror=r.x); return kind
if __name__=='__main__':
    from concurrent.futures import ProcessPoolExecutor
    merge('campus')
