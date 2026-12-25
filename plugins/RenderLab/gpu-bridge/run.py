"""Linux 3-slot Ring Buffer UE Vulkan -> Wine DXVK bridge supervisor.

Zero hot-path involvement: the Vulkan layer publishes frames directly into the
3-slot lock-free ring buffer header in /dev/shm/ffxiv_renderlab.shm via VkFence
completion, and FF14's GpuFrameBridge consumes directly via D3D11_QUERY_EVENT.
This script only launches/supervises owner.exe + UE, handles resize/generation
rebuilds, refreshes supervisor heartbeat, and performs clean teardown.
"""
import argparse
import contextlib
import fcntl
import hashlib
import mmap
import os
from pathlib import Path
import secrets
import shutil
import signal
import socket
import struct
import subprocess
import tempfile
import time

HERE = Path(__file__).resolve().parent
DEFAULT_CACHE_DIR = Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache")
DEFAULT_FPS = 120

LEGACY_CONTROL = 0x200
RING_OFFSET = 0x700
RING_MAGIC = 0x47524C52  # "RLRG"
RING_VERSION = 2
RING_MAX_SLOTS = 3
RING_SLOT_SIZE = 128
RING_SLOTS_OFFSET = RING_OFFSET + 0xC0
RING_TOTAL_SIZE = 0x240

RING_FLAG_ACTIVE = 1 << 0
RING_FLAG_SHUTTING_DOWN = 1 << 1
RING_INVALID_SLOT = 0xFFFFFFFF

SLOT_FREE = 0


def now():
    return time.time_ns() // 1_000_000


def init_ring_header(mem, w, h, fmt, generation, handles, slot_count=3):
    """Initialize a fresh generation of the backend-agnostic 3-slot ring header."""
    assert 1 <= slot_count <= RING_MAX_SLOTS and len(handles) == slot_count
    # Clear legacy single-slot session so old readers do not collide with ring v2.
    struct.pack_into("<Q", mem, LEGACY_CONTROL, 0)
    # Zero the entire ring header block before populating.
    mem[RING_OFFSET:RING_OFFSET + RING_TOTAL_SIZE] = bytes(RING_TOTAL_SIZE)
    struct.pack_into(
        "<8IQqqQ",
        mem,
        RING_OFFSET,
        RING_MAGIC,
        RING_VERSION,
        slot_count,
        0,  # flags (inactive until session_id published)
        w,
        h,
        fmt,
        generation,
        0,  # session_id (published last)
        now(),
        0,
        0,
    )
    struct.pack_into("<QII", mem, RING_OFFSET + 0x40, 0, RING_INVALID_SLOT, 0)
    for idx, handle in enumerate(handles):
        slot_off = RING_SLOTS_OFFSET + idx * RING_SLOT_SIZE
        struct.pack_into("<IIQ", mem, slot_off, SLOT_FREE, generation, handle)


def activate_ring(mem, session_id):
    struct.pack_into("<q", mem, RING_OFFSET + 0x28, now())
    struct.pack_into("<I", mem, RING_OFFSET + 0x0C, RING_FLAG_ACTIVE)
    struct.pack_into("<Q", mem, RING_OFFSET + 0x20, session_id)


def deactivate_ring(mem):
    struct.pack_into("<I", mem, RING_OFFSET + 0x0C, RING_FLAG_SHUTTING_DOWN)
    struct.pack_into("<Q", mem, RING_OFFSET + 0x20, 0)


def read_ring_telemetry(mem):
    magic, ver, slots, flags, w, h, fmt, gen, sess, prod_hb, cons_hb = struct.unpack_from(
        "<8IQqq", mem, RING_OFFSET
    )
    latest_seq, latest_slot, _, produced, drop_ow, drop_busy, slot_hits, presents, fence_us = (
        struct.unpack_from("<QII5Qq", mem, RING_OFFSET + 0x40)
    )
    ack_seq, consumed, skipped_older, query_us = struct.unpack_from("<3Qq", mem, RING_OFFSET + 0x80)
    return {
        "magic": magic,
        "version": ver,
        "slot_count": slots,
        "flags": flags,
        "width": w,
        "height": h,
        "dxgi_format": fmt,
        "generation": gen,
        "session_id": sess,
        "producer_heartbeat_ms": prod_hb,
        "consumer_heartbeat_ms": cons_hb,
        "latest_ready_seq": latest_seq,
        "latest_ready_slot": latest_slot,
        "produced": produced,
        "dropped_overwrite": drop_ow,
        "dropped_busy": drop_busy,
        "slot_hits": slot_hits,
        "presents": presents,
        "last_fence_wait_us": fence_us,
        "ack_seq": ack_seq,
        "consumed": consumed,
        "skipped_older": skipped_older,
        "last_query_wait_us": query_us,
    }


@contextlib.contextmanager
def child(args, env, directory, name):
    with (directory / (name + ".log")).open("w") as output:
        p = subprocess.Popen(
            args,
            cwd=directory,
            env=env,
            stdout=output,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
        try:
            yield p
        finally:
            if name == "owner":
                (directory / "stop").touch()
                try:
                    p.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    pass
            if p.poll() is None:
                os.killpg(p.pid, signal.SIGTERM)
                try:
                    p.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    os.killpg(p.pid, signal.SIGKILL)
                    p.wait()


def parse_ready_handles(owner_log_path, expected_slots):
    lines = owner_log_path.read_text(errors="replace").splitlines()
    for line in reversed(lines):
        if line.startswith("ready "):
            parts = line.split()
            if len(parts) == 2 + expected_slots and int(parts[1]) == expected_slots:
                return [int(tok, 16) for tok in parts[2:]]
    return None


def read_target_descriptor(mem):
    magic, version, w, h, fmt, flags, _, heartbeat = struct.unpack_from("<6IQq", mem)
    return magic, version, w, h, fmt, flags, heartbeat


def run_generation(args, mem, directory, generation, slots=3):
    magic, version, w, h, fmt, flags, heartbeat = read_target_descriptor(mem)
    if (magic, version, fmt) != (0x424C5258, 1, 28) or abs(now() - heartbeat) > 3000:
        raise SystemExit("Need live RenderLab v1 with an RGBA8_UNORM target")
    if not w or not h or w * h > 34 * 1024 * 1024 // 4 or flags & 1:
        raise SystemExit("Check resolution and disable the old shared memory source")
    if abs(now() - struct.unpack_from("<q", mem, 0x128)[0]) < 1500:
        raise SystemExit("Stop the old UE/wgpu publisher first")

    gen_dir = directory / f"gen-{generation}"
    gen_dir.mkdir(parents=True, exist_ok=True)
    for fname in ("layer.json", "layer.so", "owner.exe", "owner.exe.so", "read.exe", "read.exe.so"):
        src = directory / fname
        if src.exists():
            os.symlink(src, gen_dir / fname)

    sock_path = gen_dir / "fd.sock"
    env = dict(
        os.environ,
        RUN=str(gen_dir),
        RL_UE_EXE=str(args.executable),
        WINEPREFIX=str(args.prefix.resolve()),
        GAME=str(args.game.resolve()),
        RL_WIDTH=str(w),
        RL_HEIGHT=str(h),
        RL_SLOTS=str(slots),
        VK_LAYER_PATH=str(directory),
        VK_INSTANCE_LAYERS="VK_LAYER_RENDERLAB_bridge",
        RL_SOCKET=str(sock_path),
    )
    env.pop("RL_OWNER", None)
    env.pop("RL_ARM", None)
    wine = dict(
        env,
        RL_OWNER="1",
        WINEDEBUG="-all",
        DXVK_LOG_PATH=".",
        WINEDLLOVERRIDES="mscoree,mshtml=;dxgi,d3d11=n",
    )

    with socket.socket(socket.AF_UNIX, socket.SOCK_SEQPACKET) as server, contextlib.ExitStack() as stack:
        server.bind(str(sock_path))
        server.listen(4)
        server.settimeout(0.5)
        owner = stack.enter_context(
            child(["./owner.exe", str(w), str(h), str(slots)], wine, gen_dir, "owner")
        )
        ue = None

        def check_health():
            if owner.poll() is not None:
                raise SystemExit("Wine owner stopped, see owner.log")
            if abs(now() - struct.unpack_from("<q", mem, 32)[0]) > 10000:
                raise SystemExit("RenderLab heartbeat lost")
            if ue is not None and ue.poll() is not None:
                raise SystemExit("UE stopped, see console.log")

        def accept(timeout):
            end = time.monotonic() + timeout
            while time.monotonic() < end:
                check_health()
                try:
                    return server.accept()[0]
                except socket.timeout:
                    pass
            raise SystemExit("Vulkan layer timeout. Check owner.log and console.log")

        with accept(45) as sender:
            sender.settimeout(5)
            data, fds, *_ = socket.recv_fds(sender, 8192, slots)
            for fd in fds:
                stack.callback(os.close, fd)
            if len(fds) != slots:
                raise SystemExit(f"Expected {slots} DXVK memory FDs, got {len(fds)}")

        deadline = time.monotonic() + 20
        handles = None
        while time.monotonic() < deadline:
            check_health()
            handles = parse_ready_handles(gen_dir / "owner.log", slots)
            if handles:
                break
            time.sleep(0.05)
        if not handles:
            raise SystemExit("DXVK handle timeout")

        mem[0x600:0x658] = bytes(0x58)
        init_ring_header(mem, w, h, fmt, generation, handles, slot_count=slots)

        cache_dir = Path(os.environ.get("XIV_ASSET_CACHE_DIR") or DEFAULT_CACHE_DIR)
        cache_dir.mkdir(parents=True, exist_ok=True)
        ue_env = dict(
            env,
            RL_FPS=str(args.fps),
            RL_SHM="/dev/shm/ffxiv_renderlab.shm",
            RL_PROFILE="/dev/shm/ffxiv_renderlab.shm",
            XIV_ASSET_CACHE_DIR=str(cache_dir),
        )
        ue = stack.enter_context(child(["bash", str(HERE / "ue.sh")], ue_env, gen_dir, "console"))
        handle_hex = ",".join(f"{h_:x}" for h_ in handles)
        print(f"DXVK handles [{handle_hex}], {w}x{h} gen={generation} slots={slots}. Waiting for UE scene...", flush=True)

        deadline = time.monotonic() + 240
        while time.monotonic() < deadline:
            check_health()
            log = gen_dir / "ue.log"
            if log.exists():
                with log.open("rb") as stream:
                    stream.seek(max(0, log.stat().st_size - 65536))
                    tail = stream.read()
                    if b"Scene snapshot committed revision=" in tail or b"Scene delta revision=" in tail:
                        break
            time.sleep(0.25)
        else:
            raise SystemExit("No scene updates. Check /renderlab sync on")

        time.sleep(args.warmup)
        check_health()

        session = secrets.randbits(62) + 1
        activate_ring(mem, session)

        # One-time FD handoff to UE Vulkan layer; after this Python exits the frame hot path completely.
        with accept(30) as receiver:
            socket.send_fds(receiver, [data], fds)

        # Wait for first completed ring frame before reporting ready (and optional --verify readback).
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            check_health()
            struct.pack_into("<q", mem, RING_OFFSET + 0x28, now())
            tel = read_ring_telemetry(mem)
            if tel["latest_ready_seq"] >= 1:
                break
            time.sleep(0.05)
        else:
            raise SystemExit("UE did not publish first ring-buffer GPU frame")

        if args.verify:
            tel = read_ring_telemetry(mem)
            slot_idx = tel["latest_ready_slot"] if tel["latest_ready_slot"] < slots else 0
            with (gen_dir / "read.log").open("wb") as rlog:
                pixels = subprocess.check_output(
                    ["./read.exe", f"{handles[slot_idx]:x}"],
                    cwd=gen_dir,
                    env=wine,
                    stderr=rlog,
                    timeout=15,
                )
            if len(pixels) != w * h * 4:
                raise SystemExit("Unexpected readback size")
            print("First RGBA frame SHA-256", hashlib.sha256(pixels).hexdigest(), flush=True)
            del pixels

        print("GPU ready. /renderlab gpu-test or /renderlab gpu", flush=True)

        last_report = time.monotonic()
        last_produced = 0
        last_consumed = 0
        last_game = struct.unpack_from("<Q", mem, 0x18)[0]
        try:
            while True:
                check_health()
                cur_w, cur_h, cur_fmt = struct.unpack_from("<III", mem, 8)
                if (cur_w, cur_h, cur_fmt) != (w, h, fmt):
                    print(f"BackBuffer resized {w}x{h} -> {cur_w}x{cur_h} (fmt {cur_fmt}); rebuilding ring...", flush=True)
                    return True  # signal resize restart

                # Refresh supervisor heartbeat every 250ms (zero hot-path polling).
                struct.pack_into("<q", mem, RING_OFFSET + 0x28, now())

                t = time.monotonic()
                if t - last_report >= 5.0:
                    tel = read_ring_telemetry(mem)
                    game = struct.unpack_from("<Q", mem, 0x18)[0]
                    elapsed = t - last_report
                    prod_fps = (tel["produced"] - last_produced) / elapsed
                    cons_fps = (tel["consumed"] - last_consumed) / elapsed
                    game_hz = max(0, game - last_game) / elapsed
                    total_acq = tel["slot_hits"] + tel["dropped_overwrite"] + tel["dropped_busy"]
                    hit_pct = (100.0 * tel["slot_hits"] / total_acq) if total_acq > 0 else 100.0
                    print(
                        f"GPU gen={generation} produced={tel['produced']} ({prod_fps:.1f} FPS) "
                        f"consumed={tel['consumed']} ({cons_fps:.1f} FPS) "
                        f"drop(ow/busy/skip)={tel['dropped_overwrite']}/{tel['dropped_busy']}/{tel['skipped_older']} "
                        f"slot_hit={hit_pct:.1f}% fence={tel['last_fence_wait_us']}us "
                        f"query={tel['last_query_wait_us']}us game={game_hz:.1f} Hz",
                        flush=True,
                    )
                    last_report = t
                    last_produced = tel["produced"]
                    last_consumed = tel["consumed"]
                    last_game = game
                time.sleep(0.25)
        finally:
            deactivate_ring(mem)


def run(args, mem, directory):
    if shutil.which("ue-runtime") is None:
        raise SystemExit("ue-runtime is missing from PATH. Enter the ffxiv-ue development shell.")
    headers = args.project.resolve() / ".local/UnrealEngine/Engine/Source/ThirdParty/Vulkan/Include"
    build_env = dict(os.environ, RUN=str(directory), VKINC=os.environ.get("VKINC", str(headers)))
    subprocess.run(["sh", "build.sh"], env=build_env, cwd=HERE, check=True)

    # Continue generation counter monotonically if a previous session existed in shm.
    prev_magic, _, _, _, _, _, _, prev_gen = struct.unpack_from("<8I", mem, RING_OFFSET)
    generation = prev_gen if prev_magic == RING_MAGIC else 0

    while True:
        # Wait briefly if window is minimized (0x0) during a resize transition.
        wait_end = time.monotonic() + 15
        while time.monotonic() < wait_end:
            _, _, w, h, fmt, _, _ = read_target_descriptor(mem)
            if w > 0 and h > 0 and fmt == 28:
                break
            time.sleep(0.1)
        generation += 1
        resized = run_generation(args, mem, directory, generation, slots=RING_MAX_SLOTS)
        if not resized:
            break


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", type=Path, default=HERE.parents[3] / "ffxiv-ue")
    parser.add_argument("--game", type=Path, default=Path.home() / "LinuxGames/ffxiv/game")
    parser.add_argument("--prefix", type=Path, default=Path.home() / ".eorzea/prefix")
    parser.add_argument("--fps", type=int, choices=range(1, 241), default=DEFAULT_FPS, metavar="1..240")
    parser.add_argument("--warmup", type=float, default=20)
    parser.add_argument("--verify", action="store_true", help="Read back the first frame on a separate Wine D3D11 device")
    parser.add_argument("--check", action="store_true", help="Resolve the selected ELF and dependencies without opening the game")
    args = parser.parse_args()
    args.executable = args.project.resolve() / "out/bridge-package/Linux/Fiendwater/Binaries/Linux/Fiendwater"
    if not args.executable.is_file() or not os.access(args.executable, os.X_OK) or not (args.game / "sqpack").is_dir():
        parser.error("Check --project and --game")
    print(f"Fiendwater: {args.executable.resolve()}", flush=True)
    if not 0 <= args.warmup <= 240:
        parser.error("--warmup must be between 0 and 240 seconds")
    if not (args.prefix / "system.reg").exists():
        raise SystemExit("Use the running game's Wine prefix")
    if args.check:
        for command in ("ue-runtime", "winegcc", "g++", "wineserver"):
            if not shutil.which(command):
                parser.error(f"{command} missing")
        digest = hashlib.sha256()
        with args.executable.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        print("SHA-256", digest.hexdigest())
        raise SystemExit(0)
    cache = Path.home() / ".cache/rl-vulkan"
    cache.mkdir(mode=0o700, parents=True, exist_ok=True)
    directory = Path(tempfile.mkdtemp(dir=cache, prefix="run-"))
    print(directory, flush=True)
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        with open("/dev/shm/ffxiv_renderlab.shm", "r+b") as f, mmap.mmap(f.fileno(), 4096) as mem:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
            run(args, mem, directory)
    except KeyboardInterrupt:
        pass
