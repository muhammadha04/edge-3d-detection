"""Mastersroom chair model: body (seat + back) from the fused depth + outlines (as the lobby chairs); armrests, gas column and
5-star base built from measured positions (thin / adjustable / swivelling parts that blur across the 6 copies)."""
import numpy as np,cv2,trimesh,json,struct,warnings
from concurrent.futures import ProcessPoolExecutor
from scipy.ndimage import zoom,gaussian_filter
from scipy.spatial import cKDTree
from skimage.measure import marching_cubes
from common import *
from merge_chair import O
from fuse2 import tf
from body import body
from view_mesh import render
NAME='mastersroom_swivel_chair'
def tube(P,r,sec=10):
    M=[trimesh.creation.cylinder(r,segment=[a,b],sections=sec) for a,b in zip(P[:-1],P[1:])]
    for p in P: s=trimesh.creation.icosphere(1,r); s.apply_translation(p); M.append(s)
    return M
def rbox(c,size):
    b=trimesh.creation.box(extents=size); b.apply_translation(c); return b
def parts():
    """measured (2026-12-30, campus_f2 hit share): armrest pads at x ±0.29-0.30, y 0.65-0.73, z 0.03-0.20; posts under them at
    x 0.28, z 0.06 from the seat (y 0.46); base hits fall off past r ≈ 0.33 m; seat underside y ≈ 0.42."""
    M=[]
    for sx in(1,-1):
        M.append(rbox([.30*sx,.69,.105],[.07,.035,.23]))                       # pad
        M+=tube([np.array([.28*sx,.44,.05]),np.array([.285*sx,.67,.07])],.018)   # post
        M+=tube([np.array([.12*sx,.43,.04]),np.array([.28*sx,.44,.05])],.015)    # bracket under the seat
    M.append(trimesh.creation.cylinder(.028,segment=[[0,.10,0],[0,.42,0]],sections=16))   # gas column
    M.append(trimesh.creation.cylinder(.040,segment=[[0,.10,0],[0,.22,0]],sections=16))   # column shroud
    M.append(trimesh.creation.cylinder(.055,segment=[[0,.075,0],[0,.115,0]],sections=20)) # hub
    for k in range(5):
        a=np.radians(90+72*k); d=np.array([np.sin(a),0,np.cos(a)])
        M+=tube([np.array([0,.095,0]),d*.30+[0,.075,0]],.024)                    # spoke
        M+=tube([d*.30+[0,.075,0],d*.315+[0,.05,0]],.012)                        # caster stem
        w=trimesh.creation.cylinder(.03,height=.026,sections=16); w.apply_transform(trimesh.transformations.rotation_matrix(np.pi/2,[np.cos(a),0,-np.sin(a)])); w.apply_translation(d*.315+[0,.031,0]); M.append(w)  # wheel
    return trimesh.util.concatenate(M)
def build(lv):
    A=body(lv); A=gaussian_filter(zoom(A,2,order=1),1.6); V,F,_,_=marching_cubes(A,lv*.9)
    V=V*(VS/2)*np.array([(n-1)/(2*n-1)*2 for n in (len(GX),len(GY),len(GX))])+O
    m=trimesh.Trimesh(V,F); c=max(m.split(only_watertight=False),key=lambda q:len(q.faces)); trimesh.smoothing.filter_taubin(c,iterations=15)
    c=c.simplify_quadric_decimation(face_count=7000); return c,parts()
def check(a):
    """model silhouette vs SAM outline in photos where the chair is not hidden"""
    k,sess,V,F,n=a; t=tf('campus',k); i=f'campus_chair_0{k}'; out=[]
    for s,r,b,cam,d,dr,mk in views(i,(sess,),step=n):
        if mk is None: continue
        P=w2(b,t(V)); px,ok=cam.world_to_pixel(P); en,ch=mk; W,H=en['W'],en['H']
        if not ok.all() or (px<4).any() or (px[:,0]>W-4).any() or (px[:,1]>H-4).any(): continue
        u,v,z,va=world_to_depth_pixel(P,dr['reprojection_matrix'],dr['zbuffer_params'],d.shape); ui,vi=np.clip(np.round(u).astype(int),0,319),np.clip(np.round(v).astype(int),0,319)
        D=d[vi,ui]/1000.; Zm=np.full(d.shape,9.); np.minimum.at(Zm,(vi,ui),z); Zm=-cv2.dilate(-Zm,np.ones((9,9))); nz=Zm[vi,ui]
        if ((D>0)&(D<nz-.10)).mean()>.02: continue
        S=np.zeros((H,W),np.uint8)
        for q in np.round(px[F]).astype(np.int32): cv2.fillConvexPoly(S,q,1)
        M=sam_mask(ch,W,H); out.append((r['frame_id'],i,(S&M).sum()/max(1,(S|M).sum()),(S&M).sum()/S.sum(),(S&M).sum()/max(1,M.sum())))
    return out
def colours(a):
    k,V,N=a; t=tf('campus',k); acc=[]
    for s,r,b,cam,d,dr,mk in views(f'campus_chair_0{k}',(SA,),step=3):
        if mk is None: continue
        P=w2(b,t(V)); Nw=w2(b,t(V+N*.01))-P; px,ok=cam.world_to_pixel(P); im=cv2.imread(mk[0]['image']); H,W=im.shape[:2]; u,v,z,va=world_to_depth_pixel(P,dr['reprojection_matrix'],dr['zbuffer_params'],d.shape)
        ui,vi=np.round(u).astype(int),np.round(v).astype(int); g=ok&(px>1).all(1)&(px[:,0]<W-1)&(px[:,1]<H-1)&(ui>=0)&(ui<320)&(vi>=0)&(vi<320); j=np.where(g)[0]; D=d[vi[j],ui[j]]/1000.
        M=sam_mask(mk[1],W,H); eye=np.array(cam.position); vd=eye-P[j]; cs=(Nw[j]*vd).sum(1)/np.linalg.norm(Nw[j],axis=1)/np.linalg.norm(vd,axis=1); pi=px[j].astype(int); kp=(abs(D-z[j])<.05)&(cs>.25)&(M[pi[:,1],pi[:,0]]>0)
        c=np.full((len(V),3),np.nan,np.float32); c[j[kp]]=im[pi[kp,1],pi[kp,0]]; acc.append(c)
    return np.array(acc)
def score(sess,V,F,n,ex):
    o=sum(ex.map(check,[(k,sess,V,F,n) for k in range(1,7)]),[]); q=np.array([[a[2],a[3],a[4]] for a in o]); return o,(np.median(q,0) if len(q) else np.zeros(3))
if __name__=='__main__':
    best=None
    with ProcessPoolExecutor(2) as ex:
        for lv in (.06,.10,.16):
            b,l=build(lv); m=trimesh.util.concatenate([b,l]); o,s=score(SA,m.vertices.copy(),m.faces.copy(),3,ex)
            print(f'level {lv}: {len(o)} photos, overlap {s[0]:.3f}, model inside outline {s[1]:.3f}, outline covered {s[2]:.3f}',flush=True)
            if best is None or s[0]>best[0]: best=(s[0],lv,b,l)
        s,lv,b,l=best; b.fix_normals(); C=np.concatenate(list(ex.map(colours,[(k,b.vertices.copy(),b.vertex_normals.copy()) for k in range(1,7)])))
        warnings.simplefilter('ignore'); c=np.nanmedian(C,0); bad=np.isnan(c).any(1); print('chosen level',lv,'vertices without a photo colour',bad.mean().round(3))
        tr=cKDTree(b.vertices[~bad]); c[bad]=c[~bad][tr.query(b.vertices[bad],k=8)[1]].mean(1)
        # seat: the cushion is one colour; dark patches are shadows / the black back or armrests in front of it
        Vb=b.vertices; seat=(Vb[:,1]<.57)&(Vb[:,2]>-.14); lum=c.mean(1); med=np.median(c[seat],0); dark=seat&((lum<.8*np.median(lum[seat]))|(np.linalg.norm(c-med,axis=1)>35))
        c[dark]=med; print('seat vertices recoloured',dark.sum(),'of',seat.sum())
        tr=cKDTree(b.vertices); c=c[tr.query(b.vertices,k=10)[1]].mean(1)
        np.savez(OUT+'campus_final.npz',V=b.vertices,F=b.faces,C=c,LV=l.vertices,LF=l.faces)
