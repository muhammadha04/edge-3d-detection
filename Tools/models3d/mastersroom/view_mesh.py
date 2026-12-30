import numpy as np,cv2
def render(V,F,az,el,size=420,span=1.15,col=(110,190,90),C=None):
    """simple z-buffer render of a mesh (x right, y up, z front)"""
    a,e=np.radians(az),np.radians(el); f=np.array([np.sin(a)*np.cos(e),np.sin(e),np.cos(a)*np.cos(e)]); r=np.cross([0,1,0],f); r/=np.linalg.norm(r); u=np.cross(f,r)
    P=V-[0,.45,0]; x=(P@-r)*-1; X=np.stack([(-(P@r)/span+.5)*size,(.5-(P@u)/span)*size],1); z=P@f; T=V[F]; n=np.cross(T[:,1]-T[:,0],T[:,2]-T[:,0]); n/=np.linalg.norm(n,axis=1,keepdims=True)+1e-12
    sh=.35+.65*np.abs(n@(f*.8+u*.5+r*.3)/np.linalg.norm(f*.8+u*.5+r*.3)); o=np.argsort(z[F].mean(1)); im=np.full((size,size,3),28,np.uint8); base=np.array(col,float) if C is None else None
    for i in o: cv2.fillConvexPoly(im,np.round(X[F[i]]*8).astype(np.int32),tuple(float(v) for v in (base if C is None else C[F[i]].mean(0))*sh[i]),cv2.LINE_8,3)
    return im
