from ultralytics import YOLO
m = YOLO('/tmp/yseg/yolo11n.pt')
m.train(data='/tmp/ft/ds/data.yaml', epochs=30, imgsz=320, batch=16, lr0=0.002, lrf=0.1, warmup_epochs=1, freeze=10,
        workers=2, device='cpu', project='/tmp/ft/runs', name='det_ft', exist_ok=True, patience=10, plots=False, verbose=False)
