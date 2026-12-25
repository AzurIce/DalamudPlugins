"""Publish a still or stream a live UE viewport to RenderLab (Linux x86-64)."""
import argparse
import mmap
import os
import shutil
import signal
import struct
import subprocess
import tempfile
import time
from pathlib import Path

from PIL import Image, ImageOps

SLOT_BYTES = 34 * 1024 * 1024
HEADER_BYTES = 4096
CAPACITY = HEADER_BYTES + 3 * SLOT_BYTES
FORMATS = {28: "RGBA", 29: "RGBA", 87: "BGRA", 91: "BGRA"}


def now_ms():
    return time.time_ns() // 1_000_000


def target(mem):
    magic, version, w, h, fmt, _, game_seq, heartbeat = struct.unpack_from("<6IQq", mem)
    if (magic, version) != (0x424C5258, 1) or abs(now_ms() - heartbeat) > 3000:
        raise SystemExit("No active RenderLab v1 game header")
    if not w or not h or w * h * 4 > SLOT_BYTES or fmt not in FORMATS:
        raise SystemExit(f"Unsupported target {w}x{h} DXGI {fmt}")
    return w, h, fmt, game_seq


def capture(mem, project, game, shm, fps):
    w, h, _, _ = target(mem)
    app = project / "out/bridge-package/Linux/Fiendwater/Binaries/Linux/Fiendwater"
    if not app.is_file() or not (game / "sqpack").is_dir():
        raise SystemExit("Check the packaged Fiendwater executable and --game directory")
    directory = Path(tempfile.mkdtemp(prefix="renderlab-live-", dir=project / "out"))
    shot = directory / "live.png"
    runner = shutil.which("ue-runtime")
    command = ([runner] if runner else []) + [
        str(app), "/Game/XivBridge/DynamicPier", "-XivBridge", "-XivBridgePort=47162",
        f"-XivGameDir={game}", f"-AbsLog={directory / 'live.log'}",
        "-RenderOffscreen", "-windowed", "-ForceRes", f"-ResX={w}", f"-ResY={h}",
        "-vulkan", "-Unattended", "-NoSound", "-DDC=FiendwaterLocalDDC", "-NoZenAutoLaunch",
        "-ExecCmds=t.MaxFPS 30,DisableAllScreenMessages", "-norhithread",
        "-ini:Engine:[/Script/Engine.RendererSettings]:r.GenerateMeshDistanceFields=False",
        "-ini:Engine:[SystemSettings]:r.MeshCardRepresentation=0",
    ]
    if fps:
        command.extend([f"-XivRenderLab={shm}", f"-XivRenderFPS={fps}"])
    else:
        command.append(f"-XivPierScreenshot={shot}")
    print(f"Waiting for RenderLab on 47162/47163. Output: {directory}", flush=True)
    with (directory / "console.log").open("w") as log:
        process = subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            if fps:
                monitor(mem, process, (w, h), directory)
                return None
            deadline = time.monotonic() + 240
            while time.monotonic() < deadline:
                if shot.is_file() and shot.stat().st_size >= 12:
                    with shot.open("rb") as stream:
                        stream.seek(-12, os.SEEK_END)
                        if stream.read() == b"\x00\x00\x00\x00IEND\xaeB`\x82":
                            return shot
                if process.poll() is not None:
                    break
                time.sleep(0.2)
            raise SystemExit(f"No UE frame. Check /renderlab sync on and {directory}/live.log")
        finally:
            if process.poll() is None:
                os.killpg(process.pid, signal.SIGTERM)
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait()


def monitor(mem, process, size, directory):
    start = previous = time.monotonic()
    seq = struct.unpack_from("<Q", mem, 0x120)[0]
    while process.poll() is None:
        time.sleep(1)
        if abs(now_ms() - struct.unpack_from("<q", mem, 0x20)[0]) > 10000:
            return
        if struct.unpack_from("<II", mem, 8) != size:
            raise SystemExit("Game resolution changed. Restart the stream.")
        now = time.monotonic()
        if now - previous < 5:
            continue
        current = struct.unpack_from("<Q", mem, 0x120)[0]
        if current != seq:
            print(f"RenderLab seq={current} {(current-seq)/(now-previous):.1f} FPS", flush=True)
            start = now
        elif now - start > 240:
            raise SystemExit(f"No live frames. Check /renderlab sync on and {directory}/live.log")
        previous, seq = now, current
    raise SystemExit(f"UE exited with {process.returncode}. Check {directory}/live.log")


def publish(mem, image):
    w, h, fmt, game_seq = target(mem)

    frame = ImageOps.pad(image.convert("RGB"), (w, h), Image.Resampling.LANCZOS)
    pixels = frame.convert("RGBA").tobytes("raw", FORMATS[fmt])
    seq, last = struct.unpack_from("<Qq", mem, 0x120)
    if abs(now_ms() - last) <= 1500:
        raise SystemExit("Another renderer is active. Stop it first.")
    slot = (struct.unpack_from("<I", mem, 0x108)[0] + 1) % 3
    start = HEADER_BYTES + slot * SLOT_BYTES
    mem[start:start + len(pixels)] = pixels
    struct.pack_into("<8I", mem, 0x100, 0x55504757, 1, slot, w, h, w * 4, fmt, 0)
    struct.pack_into("<qQ", mem, 0x128, now_ms(), game_seq)
    struct.pack_into("<Q", mem, 0x120, seq + 1)
    print(f"Published {w}x{h} {FORMATS[fmt]}, slot {slot}, seq {seq + 1}", flush=True)
    return seq + 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("image", type=Path, nargs="?")
    source.add_argument("--bridge", type=Path, metavar="FFXIV_UE")
    parser.add_argument("--stream", type=int, metavar="FPS", help="continuous UE output (1-30)")
    parser.add_argument("--game", type=Path, default=Path.home() / "LinuxGames/ffxiv/game")
    parser.add_argument("--shm", type=Path, default=Path("/dev/shm/ffxiv_renderlab.shm"))
    args = parser.parse_args()
    if args.stream is not None and (not args.bridge or not 1 <= args.stream <= 30):
        parser.error("--stream requires --bridge and a rate from 1 to 30")
    with args.shm.open("r+b") as file, mmap.mmap(file.fileno(), CAPACITY) as mem:
        path = args.image
        if args.bridge:
            path = capture(mem, args.bridge.resolve(), args.game.resolve(), args.shm.resolve(), args.stream)
            if path is None:
                return
        with Image.open(path) as image:
            seq = publish(mem, image)
        # Hold the still without copying pixels every tick. Stop when the game exits.
        while struct.unpack_from("<Q", mem, 0x120)[0] == seq:
            if abs(now_ms() - struct.unpack_from("<q", mem, 0x20)[0]) > 10000:
                break
            struct.pack_into("<q", mem, 0x128, now_ms())
            time.sleep(0.25)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
