"""
Feed server for many motors.

One thread per motor. Each thread plays its own dataset files at real speed
(healthy, then a fault, then healthy again, ...) and makes the messages for its motor.
Every message carries "motor": <id>, so Unity can send it to the right motor.

The threads do not talk to Unity themselves. They hand finished messages to one
sender, which owns the single WebSocket connection and sends them in order.
That sender is the one part that stays serial however many motors there are.

Every motor sends model windows by default (--window-motors all). Windows go as raw bytes
in their own lane; readings, shake and sound always go first, so the sound never waits behind them.
Use e.g. --window-motors 1 to send windows from motor 1 only.

Run:  python server_multi.py --motors 2
"""
''''''
import argparse
import asyncio
import base64
import json
import math
import random
import re
import struct
import threading
from collections import deque
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
import websockets
from scipy.signal import resample_poly

try:
    import pandas as pd          # faster csv reading, if it is installed
except ImportError:
    pd = None

# ---------- settings you may want to change ----------
DATA_FOLDER = r"D:\2_CSV_Data_Files"  # folder with the dataset csv files (sub folders are searched)
HEALTHY_SECONDS = 40                  # how long each healthy file plays
FAULT_SECONDS = 20                    # how long each fault file plays
AUDIO_GAIN = 3                        # how loud the sound is sent

SHAKE_RATE = 100        # shake values per second sent to Unity
AUDIO_RATE = 16000      # sound samples per second sent to Unity
BLOCK_SECONDS = 0.1     # how much data goes into each shake/sound message
DATA_RATE = 42000       # sample rate of the dataset files and of the model input
WINDOW_SAMPLES = 21000  # model window: 0.5 s
WINDOW_STEP = 0.25      # a new window is sent every 0.25 s
FILE_SPEEDS = {1: (15, 15), 2: (30, 30), 3: (45, 45), 4: (60, 60),
               5: (15, 45), 6: (30, 60), 7: (45, 15), 8: (60, 30)}
FILE_PATTERN = re.compile(r"^([A-Z])_([A-Z])_(\d)_(\d)$")   # e.g. S_W_6_0

QUEUE_LIMIT = 400       # most small messages allowed to wait for sending; the oldest are dropped past this
WINDOW_QUEUE_LIMIT = 64 # most model windows allowed to wait; the oldest are dropped past this
WINDOW_MAGIC = b"WIN1"  # first 4 bytes of a binary window message


# ---------- one dataset file, ready to play ----------

def read_csv(path):
    with open(path) as f:
        first = f.readline()
    try:
        [float(x) for x in first.strip().split(",")]
        skip = 0
    except ValueError:
        skip = 1                                      # first line is a header
    if pd is not None:
        return pd.read_csv(path, header=None, skiprows=skip, dtype=np.float64).to_numpy()
    return np.loadtxt(path, delimiter=",", skiprows=skip, dtype=np.float64)


class Clip:
    """Everything is worked out once, when the file is loaded."""

    def __init__(self, path):
        m = FILE_PATTERN.match(path.stem.upper())
        if not m:
            raise ValueError("File name should look like S_W_6_0, got " + path.stem)
        self.name = path.stem.upper()
        self.fault = m.group(1) + "-" + m.group(2)
        self.speed_from, self.speed_to = FILE_SPEEDS[int(m.group(3))]
        self.loaded = m.group(4) == "1"

        data = read_csv(path)

        per_block = int(DATA_RATE * BLOCK_SECONDS)    # 4200 samples
        self.n = (data.shape[0] // per_block) * per_block
        self.n_blocks = self.n // per_block
        self.seconds = self.n / DATA_RATE
        data = data[:self.n]

        # for the model: Accel 1, Accel 2, Accel 3, Mic, raw (columns 0, 2, 3, 1)
        self.raw = np.ascontiguousarray(data[:, [0, 2, 3, 1]].T, dtype=np.float32)

        # for the shaking: offset removed, averaged down to SHAKE_RATE
        factor = DATA_RATE // SHAKE_RATE
        self.shake = {}
        for axis, col in zip("xyz", (0, 2, 3)):
            a = data[:, col] - data[:, col].mean()
            self.shake[axis] = a.reshape(-1, factor).mean(axis=1).astype(np.float32)

        # for the sound: offset removed, then 42 000 -> 16 000 per second
        mic = data[:, 1] - data[:, 1].mean()
        self.audio = resample_poly(mic, AUDIO_RATE // 2000, DATA_RATE // 2000).astype(np.float32)

        self.temp = data[:, 4].astype(np.float32) if data.shape[1] >= 5 else None
        del data                                      # the big float64 copy is not kept

    def speed_at(self, t):
        if self.speed_from == self.speed_to:
            return float(self.speed_from)
        frac = min(max(t / self.seconds, 0.0), 1.0)
        return self.speed_from + (self.speed_to - self.speed_from) * frac


# ---------- picking files ----------

def scan_files(folder):
    healthy, faulty = [], []
    for p in Path(folder).rglob("*.csv"):
        m = FILE_PATTERN.match(p.stem.upper())
        if not m:
            continue
        code = m.group(1) + "-" + m.group(2)
        (healthy if code == "H-H" else faulty).append((p, code))
    return healthy, faulty


# ---------- the single sender (the one connection to Unity) ----------

class Sender:
    """Motor threads call post() from anywhere. The asyncio loop sends the messages.

    Two lanes:
      small  - readings, shake and sound (text). Always sent first, so sound never waits.
      bulk   - model windows (binary). Sent when the small lane is empty.
    A big window can no longer hold up the sound behind it.
    """

    def __init__(self, loop):
        self.loop = loop
        self.small = deque()
        self.bulk = deque()
        self.wake = asyncio.Event()
        self.clients = set()
        self.someone_connected = threading.Event()   # motor threads wait on this before playing
        self.dropped = 0

    def post(self, msg):
        """Safe to call from any thread. msg is a str (small lane) or bytes (a window, bulk lane)."""
        self.loop.call_soon_threadsafe(self._put, msg)

    def _put(self, msg):
        if not self.clients:
            return                                    # nobody listening: nothing to keep
        lane, limit = (self.bulk, WINDOW_QUEUE_LIMIT) if isinstance(msg, bytes) else (self.small, QUEUE_LIMIT)
        if len(lane) >= limit:                        # falling behind: drop the oldest message
            lane.popleft()
            self.dropped += 1
        lane.append(msg)
        self.wake.set()

    async def run(self):
        while True:
            if not self.small and not self.bulk:
                self.wake.clear()
                await self.wake.wait()
                continue
            msg = self.small.popleft() if self.small else self.bulk.popleft()
            if self.clients:
                await asyncio.gather(*(c.send(msg) for c in list(self.clients)),
                                     return_exceptions=True)


# ---------- one motor ----------

class MotorPlayer(threading.Thread):
    def __init__(self, motor_id, healthy, faulty, sender, loader, args, send_windows):
        super().__init__(name=f"motor-{motor_id}", daemon=True)
        self.id = motor_id
        self.healthy, self.faulty = healthy, faulty
        self.sender = sender
        self.loader = loader                          # shared pool that loads files ahead of time
        self.healthy_seconds = args.healthy_seconds
        self.fault_seconds = args.fault_seconds
        self.gain = args.gain
        self.send_windows = send_windows
        self.rng = random.Random()                    # own random choices, so motors differ
        self.lock = threading.Lock()                  # the readings are also read by the heartbeat
        self.state = {"fault": "H-H", "speed_hz": 15.0, "loaded": False, "temperature_c": None}
        self.last = {"healthy": None, "fault": None}

    # current readings as a message (called from this thread and from the heartbeat)
    def readings_message(self):
        with self.lock:
            body = {"type": "readings", "motor": self.id}
            body.update({k: v for k, v in self.state.items() if v is not None})
        return json.dumps(body)

    def choose(self, kind):
        if kind == "healthy":
            pool, avoid = self.healthy, ("path", self.last["healthy"])
        else:
            pool, avoid = self.faulty, ("code", self.last["fault"])
        options = [x for x in pool
                   if (x[0] if avoid[0] == "path" else x[1]) != avoid[1]] or pool
        item = self.rng.choice(options)
        if kind == "healthy":
            self.last["healthy"] = item[0]
        else:
            self.last["fault"] = item[1]
        return item

    def run(self):
        self.sender.someone_connected.wait()
        kind = self.rng.choice(["healthy", "fault"])  # motors do not all start the same way
        item = self.choose(kind)
        loading = self.loader.submit(Clip, item[0])

        while True:
            try:
                clip = loading.result()
            except Exception as e:
                print(f"[motor {self.id}] could not load {item[0].name} ({e}), picking another")
                item = self.choose(kind)
                loading = self.loader.submit(Clip, item[0])
                continue

            seconds = self.healthy_seconds if kind == "healthy" else self.fault_seconds

            # load the next file while this one plays, so there is no gap
            next_kind = "fault" if kind == "healthy" else "healthy"
            next_item = self.choose(next_kind)
            next_loading = self.loader.submit(Clip, next_item[0])

            what = "healthy" if clip.fault == "H-H" else clip.fault + " fault"
            print(f"[motor {self.id}] {clip.name}: {what}, "
                  f"{'loaded' if clip.loaded else 'unloaded'}, {clip.speed_from}-{clip.speed_to} Hz, "
                  f"{seconds:.0f} s")
            self.play(clip, seconds)

            del clip                                  # let the old file's memory go
            kind, item, loading = next_kind, next_item, next_loading

    def play(self, clip, seconds):
        """Plays the file at real speed (repeating it if it is shorter than `seconds`)."""
        with self.lock:
            self.state["fault"] = clip.fault
            self.state["loaded"] = clip.loaded
        t0 = time.monotonic()
        k = 0      # next 0.1 s block of shake and sound
        j = 0      # next model window (window j covers 0.25*j to 0.25*j + 0.5 s)
        while True:
            now = time.monotonic() - t0
            if now >= seconds:
                return

            if now > k * BLOCK_SECONDS + 1.0:         # fell far behind: skip ahead
                k = int(now / BLOCK_SECONDS)
            while k * BLOCK_SECONDS <= now:
                self.send_block(clip, k)
                k += 1

            if self.send_windows:
                if now > 0.5 + WINDOW_STEP * j + 1.0:
                    j = max(j, int((now - 0.5) / WINDOW_STEP))
                while 0.5 + WINDOW_STEP * j <= now:
                    start = int(round(WINDOW_STEP * j * DATA_RATE)) % clip.n
                    if start + WINDOW_SAMPLES <= clip.n:   # skip the one window crossing the loop point
                        self.sender.post(self.window_message(clip.raw[:, start:start + WINDOW_SAMPLES]))
                    j += 1

            time.sleep(0.02)

    def send_block(self, clip, k):
        b = k % clip.n_blocks
        per_shake = int(SHAKE_RATE * BLOCK_SECONDS)   # 10
        per_audio = int(AUDIO_RATE * BLOCK_SECONDS)   # 1600
        per_raw = int(DATA_RATE * BLOCK_SECONDS)      # 4200

        with self.lock:
            self.state["speed_hz"] = round(clip.speed_at(b * BLOCK_SECONDS), 3)
            if clip.temp is not None:
                t = float(clip.temp[b * per_raw:(b + 1) * per_raw].mean())
                if not math.isnan(t):
                    self.state["temperature_c"] = round(t, 2)
        self.sender.post(self.readings_message())

        shake = {"type": "shake", "motor": self.id, "rate": SHAKE_RATE}
        for axis in "xyz":
            shake[axis] = [round(float(v), 4) for v in clip.shake[axis][b * per_shake:(b + 1) * per_shake]]
        self.sender.post(json.dumps(shake))

        ints = np.clip(clip.audio[b * per_audio:(b + 1) * per_audio] * self.gain * 32767,
                       -32768, 32767).astype("<i2")
        audio = {"type": "audio", "motor": self.id, "rate": AUDIO_RATE,
                 "pcm16": base64.b64encode(ints.tobytes()).decode("ascii")}
        self.sender.post(json.dumps(audio))

    def window_message(self, window):
        """window: shape (4, 21000) = Accel 1, Accel 2, Accel 3, Microphone, raw values.

        Sent as raw bytes, not text: "WIN1", the motor id (4-byte int), then 4 x 21000 float32,
        little-endian, channel by channel. No base64 and no JSON: about 25% smaller,
        and nothing to decode on either side.
        """
        return (WINDOW_MAGIC + struct.pack("<i", self.id)
                + np.ascontiguousarray(window, dtype="<f4").tobytes())


# ---------- server ----------

async def main(args):
    healthy, faulty = scan_files(args.data)
    if not healthy or not faulty:
        print(f"Could not find the dataset files under {Path(args.data).resolve()}")
        print("Set DATA_FOLDER at the top of this script, or start with:  python server_multi.py --data <folder>")
        return
    print(f"Found {len(healthy)} healthy files and {len(faulty)} fault files")

    sender = Sender(asyncio.get_running_loop())
    if args.window_motors.strip().lower() == "all":
        window_ids = set(range(1, args.motors + 1))
    else:
        window_ids = {int(x) for x in args.window_motors.split(",") if x.strip()}
    loader = ThreadPoolExecutor(max_workers=args.loaders, thread_name_prefix="loader")
    players = [MotorPlayer(i, healthy, faulty, sender, loader, args, i in window_ids)
               for i in range(1, args.motors + 1)]

    async def handler(ws):
        sender.clients.add(ws)
        sender.someone_connected.set()
        print(f"\nUnity connected ({len(sender.clients)} connected)")
        try:
            for p in players:                         # new clients get every motor's readings at once
                await ws.send(p.readings_message())
            async for _ in ws:                        # nothing is expected from Unity
                pass
        except websockets.ConnectionClosed:
            pass
        finally:
            sender.clients.discard(ws)
            print(f"\nUnity disconnected ({len(sender.clients)} connected)")

    async def heartbeat():
        while True:
            await asyncio.sleep(args.heartbeat)
            for p in players:
                sender._put(p.readings_message())     # already on the loop thread

    for p in players:
        p.start()

    # compression off: the model windows are big, and squeezing them every 0.25 s only wastes time
    async with websockets.serve(handler, args.host, args.port, compression=None, max_size=None):
        print(f"Feed server for {args.motors} motors on ws://{args.host}:{args.port}  "
              f"(windows from motor(s) {sorted(window_ids)})  Ctrl+C to stop")
        print("Waiting for Unity to connect ...")
        hb = asyncio.create_task(heartbeat())
        try:
            await sender.run()
        finally:
            hb.cancel()


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--motors", type=int, default=2, help="how many motors (one thread each)")
    ap.add_argument("--window-motors", default="all",
                    help="which motors send model windows: all, or a list such as 1 or 1,2,3")
    ap.add_argument("--loaders", type=int, default=2,
                    help="how many files may load at the same time (keeps memory down)")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--heartbeat", type=float, default=1.0, help="seconds between repeats of the readings")
    ap.add_argument("--data", default=DATA_FOLDER, help="folder with the dataset csv files")
    ap.add_argument("--healthy-seconds", type=float, default=HEALTHY_SECONDS)
    ap.add_argument("--fault-seconds", type=float, default=FAULT_SECONDS)
    ap.add_argument("--gain", type=float, default=AUDIO_GAIN, help="how loud the sound is sent")
    a = ap.parse_args()
    try:
        asyncio.run(main(a))
    except KeyboardInterrupt:
        print("\nStopped")