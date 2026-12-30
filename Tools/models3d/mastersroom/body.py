import numpy as np,cv2
from scipy.ndimage import gaussian_filter,label,binary_dilation
from skimage.measure import marching_cubes
from common import *
from merge_chair import O
from view_mesh import render
def fields():
    d=np.load(OUT+'campus_f2.npz'); E=d['Hit']/(d['Hit']+d['Free']+3); S=np.where(d['Vis']>15,d['In']/np.maximum(d['Vis'],1),1); return E,S
KEEP=.004
def body(lv,cut=.40,sg=.9,smin=.6,smax=.8):
    E,S=fields(); A=E*np.clip((S-smin)/(smax-smin),0,1); A[:,GY<cut]=0; A=gaussian_filter(A,sg)
    L,n=label(A>lv); s=np.bincount(L.ravel()); s[0]=0; keep=np.isin(L,np.where(s>KEEP*s.max())[0]) if n else L>0
    return np.where(binary_dilation(keep,iterations=2),A,0)
def mesh(A,lv): V,F,_,_=marching_cubes(A,lv); return V*VS+O,F
if __name__=='__main__':
    E,S=fields(); c=len(GX)//2
    prof=E[c-3:c+3,:,c-10:c+10].mean((0,2)); print('centre column hit share by height:',' '.join(f'{GY[i]:.2f}:{prof[i]:.2f}' for i in range(0,len(GY),4)))
    R=[]
    for lv in (.06,.10,.16):
        V,F=mesh(body(lv),lv); print(lv,len(F),V.min(0).round(3),V.max(0).round(3)); row=np.hstack([render(V,F,a,e,span=1.4) for a,e in((30,25),(90,5),(0,10),(200,30))]); cv2.putText(row,f'{lv}',(10,30),0,.9,(255,255,255),2); R.append(row)
    cv2.imwrite(X+'results/campus_body.jpg',cv2.resize(np.vstack(R),None,fx=.75,fy=.75))
