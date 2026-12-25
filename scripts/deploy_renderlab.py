"""Local development deployment for the merged RenderLab on Linux/Wine."""
import argparse
import json
import os
from pathlib import Path, PureWindowsPath
import secrets
import shutil
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1] / "plugins/RenderLab"
DLL = ROOT / "bin/Debug/RenderLab.dll"
CONFIG = Path.home() / ".eorzea/dalamud/dalamudConfig.json"
NAMES = {"renderlab", "unrealscenebridge"}


def migrate(data, dll):
    target = str(PureWindowsPath("Z:" + str(dll)))
    settings = data["DevPluginSettings"]
    locations = data["DevPluginLoadLocations"]["$values"]
    profile = data["DefaultProfile"]["Plugins"]["$values"]

    def name(path):
        return PureWindowsPath(path).stem.lower()

    previous = next(path for path in settings if name(path) == "renderlab")
    current = settings.get(target, settings[previous])
    current["StartOnBoot"] = current["AutomaticReloading"] = True
    for path in list(settings):
        if name(path) in NAMES and path != target:
            del settings[path]
    settings[target] = current
    location = next(item for item in locations if name(item["Path"]) == "renderlab")
    locations[:] = [item for item in locations if item is location or name(item["Path"]) not in NAMES]
    location.update(Path=target, IsEnabled=True)
    entry = next(item for item in profile if item["InternalName"] == "RenderLab")
    profile[:] = [item for item in profile if item is entry or item["InternalName"].lower() not in NAMES]
    entry.update(WorkingPluginId=current["WorkingPluginId"], IsEnabled=True)
    # SeenPluginInternalName is history, unrelated to discovery or activation.


def save(path=CONFIG, dll=DLL):
    if not dll.is_file() or json.loads(dll.with_suffix(".json").read_bytes())["InternalName"] != "RenderLab":
        raise ValueError("Build the Debug DLL and manifest first")
    original = path.read_bytes()
    data = json.loads(original)
    migrate(data, dll)
    if data == json.loads(original):
        print("Already migrated")
        return
    newline = "\r\n" if b"\r\n" in original else "\n"
    payload = json.dumps(data, ensure_ascii=False, indent=2, allow_nan=False).replace("\n", newline).encode()
    backup = path.with_name(f"{path.name}.renderlab-{time.time_ns()}.bak")
    with backup.open("xb") as out:
        os.fchmod(out.fileno(), 0o600)
        out.write(original)
        out.flush()
        os.fsync(out.fileno())
    print("Backup", backup, flush=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as out:
        out.write(payload)
        out.flush()
        os.fsync(out.fileno())
    temp = Path(out.name)
    try:
        shutil.copymode(path, temp)
        if path.read_bytes() != original:
            raise RuntimeError("Dalamud configuration changed during migration")
        temp.replace(path)
        if json.loads(path.read_bytes()) != data:
            raise RuntimeError("Read-back failed")
    finally:
        temp.unlink(missing_ok=True)


def install():
    subprocess.run([Path.home() / "XivUE-RenderLab-20261217/start", "--check"], check=True)
    key = DLL.with_suffix(".key")
    if not key.exists():
        with key.open("xb") as out:
            os.fchmod(out.fileno(), 0o600)
            out.write(secrets.token_bytes(32))
    if len(key.read_bytes()) != 32:
        raise ValueError("Invalid RenderLab.key")
    key.chmod(0o600)
    units = Path.home() / ".config/systemd/user"
    units.mkdir(exist_ok=True, parents=True)
    (units / "renderlab.socket").write_text("""[Socket]
ListenStream=127.0.0.1:47165
[Install]
WantedBy=sockets.target
""")
    (units / "renderlab.service").write_text(f"""[Unit]
Description=RenderLab local UE and GPU bridge
[Service]
ExecStart=/usr/bin/env python3 "{ROOT}/gpu-bridge/host.py"
KillMode=control-group
TimeoutStopSec=15
UMask=0077
""")
    for args in (["daemon-reload"], ["enable", "--now", "renderlab.socket"]):
        subprocess.run(["systemctl", "--user", *args], check=True)


if __name__ == "__main__":
    argparse.ArgumentParser(description=__doc__).parse_args()
    install()
    save()
