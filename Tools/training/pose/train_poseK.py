from ultralytics import YOLO
m = YOLO('/tmp/ft/yolo26n-pose.pt')
m.train(data='/tmp/pose/dsK/data.yaml', epochs=25, imgsz=320, batch=16, lr0=0.002, lrf=0.1, warmup_epochs=1, fliplr=0.0,
        workers=2, device='cpu', project='/tmp/pose/runs', name='pose26K', exist_ok=True, patience=0, plots=False, verbose=False)
