"""One systemd socket activation owns exactly one RenderLab runtime."""
import hashlib
import hmac
import os
from pathlib import Path
import secrets
import select
import socket
import subprocess
import time

PACKAGE = Path.home() / "XivUE-RenderLab-20261217"
KEY = Path(__file__).resolve().parents[1] / "bin/Debug/RenderLab.key"
DEFAULT_CACHE_DIR = Path("/home/azurice/Files/_ffxiv/.xiv-ue-cache")
DEFAULT_UE_SAVED_DIR = DEFAULT_CACHE_DIR / "ue-saved"
PORTS = (47162, 47163, 47164, 47166, 47167)


def authenticate(client, key):
    nonce = secrets.token_bytes(32)
    client.sendall(nonce)
    reply = bytearray()
    until = time.monotonic() + 3
    while len(reply) < 33:
        client.settimeout(max(.01, until - time.monotonic()))
        part = client.recv(33 - len(reply))
        if not part or time.monotonic() > until:
            return None
        reply.extend(part)
    expected = hmac.digest(key, nonce + reply[:1], hashlib.sha256)
    if 1 <= reply[0] <= 240 and hmac.compare_digest(expected, reply[1:]):
        return reply[0]
    return None


def send(client, message):
    client.sendall((message[:500] + "\n").encode())


def supervise(client, listener, fps):
    for port in PORTS:
        with socket.socket() as probe:
            probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                send(client, f"错误：端口 {port} 暂不可用，请停止其他实例或等端口释放后重试")
                return
    send(client, "校验试用包及 UE 可执行文件")
    cache_dir = Path(os.environ.get("XIV_ASSET_CACHE_DIR") or DEFAULT_CACHE_DIR)
    ue_saved_dir = Path(os.environ.get("XIV_UE_SAVED_DIR") or (cache_dir / "ue-saved"))
    cache_dir.mkdir(parents=True, exist_ok=True)
    ue_saved_dir.mkdir(parents=True, exist_ok=True)
    env = dict(
        os.environ,
        XIV_ASSET_CACHE_DIR=str(cache_dir),
        XIV_UE_SAVED_DIR=str(ue_saved_dir),
    )
    process = subprocess.Popen([PACKAGE / "start", "--fps", str(fps)], cwd=PACKAGE, env=env,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    try:
        stage = "校验试用包"
        directory = last = ""
        started = time.monotonic()
        next_update = started
        pending = b""
        while True:
            ready, _, _ = select.select([client, listener, process.stdout], [], [], .25)
            if listener in ready:
                # Never queue a second start behind the current session.
                listener.accept()[0].close()
            if client in ready:
                client.recv(1)
                break
            if process.stdout in ready:
                chunk = os.read(process.stdout.fileno(), 4096)
                if not chunk:
                    send(client, f"错误：{last or '运行时退出'}，请检查日志后重试 {directory}")
                    return
                pending += chunk
                while b"\n" in pending:
                    line, pending = pending.split(b"\n", 1)
                    last = line.decode(errors="replace").strip() or last
                    print(last, flush=True)
                    if last.startswith("/"):
                        directory = last
                        stage = "构建 GPU 桥，等待 Wine / DXVK"
                    elif last.startswith("DXVK handle"):
                        stage = "UE 启动 / 等待场景及预热，请进图并保持同步"
                    elif last.startswith("GPU ready"):
                        stage = "GPU ready"
            now = time.monotonic()
            if now >= next_update:
                send(client, f"{stage} · {int(now-started)} 秒 {directory}")
                next_update = now + 1
            if now - started > 400 and stage != "GPU ready":
                send(client, "错误：启动超时，请检查同步与日志后重试 " + directory)
                return
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
        process.stdout.close()
    send(client, "已停止")


def main():
    if os.environ.get("LISTEN_PID") != str(os.getpid()) or os.environ.get("LISTEN_FDS") != "1":
        raise SystemExit("Requires systemd socket activation")
    with socket.socket(fileno=3) as listener, listener.accept()[0] as client:
        try:
            fps = authenticate(client, KEY.read_bytes())
            if fps:
                client.settimeout(2)
                supervise(client, listener, fps)
        except (TimeoutError, ConnectionError):
            pass
        except OSError as exc:
            send(client, f"错误：{exc}，请核对本机部署")


if __name__ == "__main__":
    main()
