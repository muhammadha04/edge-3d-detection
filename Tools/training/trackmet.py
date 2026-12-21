# Track-level quality on a replay: duplicates, false boxes, overlaps, jumps, churn.
import json,sys,math
import numpy as np
from shapely.geometry import Polygon
import glob,os
_s=os.path.dirname(os.path.abspath(sys.argv[1])); _root=os.path.dirname(os.path.dirname(_s))
gt=json.load(open(glob.glob(_root+'/annotations/*.json')[0]))['objects']
G=[]
for o in gt:
    r=[x for x in o['repetitions'] if x.get('method')=='M1'] or o['repetitions']
    G.append((o['object_id'],r[0]['box']))
def poly(b):
    cx,_,cz=b['bottom_center']; w,_,d=b['size']; a=math.radians(b['yaw_deg'])
    R=np.array([[math.cos(a),math.sin(a)],[-math.sin(a),math.cos(a)]])  # x right, z fwd, yaw toward +x
    pts=[]
    for sx,sz in [(-1,-1),(1,-1),(1,1),(-1,1)]:
        lx,lz=sx*w/2,sz*d/2
        pts.append((cx+lx*math.cos(a)+lz*math.sin(a), cz-lx*math.sin(a)+lz*math.cos(a)))
    return Polygon(pts)
def hd(a,b): return math.hypot(a['bottom_center'][0]-b['bottom_center'][0],a['bottom_center'][2]-b['bottom_center'][2])
L=[json.loads(x) for x in open(sys.argv[1])]
ids=set();conf_ids=set();dup_frames=0;false_frames=0;overlap_pairs=0;frames=0;jumps=0;last={};nconf=[]
for r in L:
    cs=[t for t in r.get('tracks',[]) if t['state']=='Confirmed']
    for t in r.get('tracks',[]): ids.add(t['id'])
    if not cs: continue
    frames+=1; nconf.append(len(cs))
    for t in cs:
        conf_ids.add(t['id']); b=t['box_room']
        if t['id'] in last and hd(last[t['id']],b)>0.15: jumps+=1
        last[t['id']]=b
    # match to GT by centre (<40 cm)
    cnt={};fal=0
    for t in cs:
        d,g=min((hd(t['box_room'],gb),gid) for gid,gb in G)
        if d<0.40: cnt[g]=cnt.get(g,0)+1
        else: fal+=1
    dup_frames+=sum(v-1 for v in cnt.values()); false_frames+=fal
    P=[poly(t['box_room']) for t in cs]
    for i in range(len(P)):
        for j in range(i+1,len(P)):
            inter=P[i].intersection(P[j]).area
            if inter>0.15*min(P[i].area,P[j].area): overlap_pairs+=1
n=max(frames,1)
print(f"{sys.argv[2] if len(sys.argv)>2 else ''} track ids {len(ids)}, ever confirmed {len(conf_ids)} (GT {len(G)}); per frame: confirmed {np.mean(nconf):.2f}, duplicates {dup_frames/n:.3f}, false {false_frames/n:.3f}, overlapping pairs {overlap_pairs/n:.3f}; jumps>15cm {jumps}")

# drawn overlaps: display box + uncertainty inflation (as BoxVisual draws it)
def drawn(t):
    b=dict(t.get('box_room_display') or t['box_room']); cap=t.get('inflation_cap',-1); cap=9 if cap is None or cap<0 else cap
    inf=min(max(2*t.get('uncertainty_cm',0)/100,0),0.25,cap); s=list(b['size']); b['size']=[s[0]+2*inf,s[1],s[2]+2*inf]; return b
dp=0;fr=0
for r in L:
    cs=[t for t in r.get('tracks',[]) if t['state']=='Confirmed']
    if not cs: continue
    fr+=1; P=[poly(drawn(t)) for t in cs]
    for i in range(len(P)):
        for j in range(i+1,len(P)):
            if P[i].intersection(P[j]).area>0.002: dp+=1
print(f"   drawn box pairs touching per frame: {dp/max(fr,1):.3f}")
