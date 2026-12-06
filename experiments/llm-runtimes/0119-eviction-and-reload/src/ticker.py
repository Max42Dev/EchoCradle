"""Print every gap > 1 s in a 50 ms sleep loop (system-stall detector)."""
import sys
import time

end = time.monotonic() + float(sys.argv[1])
prev = time.monotonic()
while prev < end:
    time.sleep(0.05)
    now = time.monotonic()
    if now - prev > 1.0:
        print(f"{time.strftime('%H:%M:%S')} stall {now - prev:.1f}s", flush=True)
    prev = now
print("ticker end", flush=True)
