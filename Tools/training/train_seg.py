import sys
from ultralytics import YOLO
data, name = sys.argv[1], sys.argv[2]
m = YOLO('/tmp/yseg/yolo11n-seg.pt')
m.train(data=data, epochs=30, imgsz=320, batch=16, lr0=0.002, lrf=0.1, warmup_epochs=1, freeze=10,
        workers=2, device='cpu', project='/tmp/ft/runs', name=name, exist_ok=True, patience=10, plots=False, verbose=False)
