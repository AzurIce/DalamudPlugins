"""Headless integration check. Pass a private staged Fiendwater executable."""
import argparse
import base64
import hashlib
import os
import json
import mmap
from pathlib import Path
import socket
import struct
import subprocess
import tempfile
import time


def harbor(zone):
    names = {"0031.mdl", "0032.mdl", "k5t1_t1_wat02.mdl", "k5t1_mn_base2.mdl", "k5t1_mn_base4.mdl",
             "k5t1_cf_cafe1.mdl", "k5t1_cf_rof01.mdl", "k5t1_a1_pot02.mdl", "k5t1_mn_base5.mdl",
             "k5t1_mn_gate2.mdl", "k5t1_mn_bri01.mdl", "k5t1_mn_bri02.mdl", "k5t1_mn_sryk2.mdl",
             "k5t1_mn_bol01.mdl", "k5t1_b1_stli3.mdl", "k5t1_v1_chgs2.mdl"}
    items = []
    for row in json.loads(zone.read_text())["instances"]:
        name = row["model"].rsplit("/", 1)[-1]
        if name in names:
            items.append(dict(id=len(items)+1, key=row["model"], matrix=row["matrix"],
                              water=name == "k5t1_t1_wat02.mdl"))
    assert items
    return items


def check(exe, port, directory, zone, layer, fixtures):
    for number in range(port, port+3):
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", number))
    env = os.environ.copy()
    items = harbor(zone) if zone else []
    recipes = json.loads(fixtures.read_text()) if fixtures else {}
    hashes = []
    page = directory / "test.shm"
    page.write_bytes(struct.pack("<II", 0x424C5258, 1).ljust(4096, b"\0"))
    args = ["ue-runtime", exe, "/Game/XivBridge/DynamicPier", "-XivBridge",
            f"-XivBridgePort={port}", f"-XivSettingsPort={port+2}", f"-XivProfile={page}",
            f"-AbsLog={directory}/ue.log", f"-UserDir={directory}/user",
            "-RenderOffscreen", "-Unattended", "-NoSound", "-NoSplash",
            "-NoZenAutoLaunch", "-DDC=FiendwaterLocalDDC", "-XivInitialFPS=30"]
    if zone:
        with page.open("r+b") as init:
            init.truncate(4096+3*34*1024*1024)
        args += ["-vulkan", "-norhithread", "-XivBridgeInspection", "-XivBridgeNativeBodies", "-ForceRes", "-ResX=640",
                 "-ResY=360", "-windowed", f"-XivRenderLab={page}", "-XivRenderFPS=6",
                 "-ExecCmds=DisableAllScreenMessages",
                 "-ini:Engine:[/Script/Engine.RendererSettings]:r.GenerateMeshDistanceFields=False",
                 "-ini:Engine:[SystemSettings]:r.MeshCardRepresentation=0"]
        if layer:
            env.update(VK_LAYER_PATH=str(layer.resolve()), VK_INSTANCE_LAYERS="VK_LAYER_RENDERLAB_bridge",
                       RL_WIDTH="640", RL_HEIGHT="360", RL_ARM=str(directory/"never-armed"), RL_PROFILE=str(page))
    else:
        args.append("-NullRHI")
    with page.open("r+b") as f, mmap.mmap(f.fileno(), 0) as mem, \
            (directory / "console").open("w") as log, subprocess.Popen(
                args, env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT) as proc:
        try:
            def connect(offset):
                return socket.create_connection(("127.0.0.1", port+offset), 3)

            for _ in range(600):
                if proc.poll() is not None:
                    raise RuntimeError(f"UE exited {proc.returncode}")
                if struct.unpack_from("<q", mem, 0x410)[0] == port:
                    break
                time.sleep(.1)
            else:
                raise TimeoutError("No UE metrics")
            with connect(2) as settings, settings.makefile("rb") as replies:
                for command in ("get", "set fps 60", "reset all"):
                    settings.sendall(f"RL1 {command}\n".encode())
                    reply = replies.readline()
                    print(command, reply, flush=True)
                    assert reply.startswith(b"RL1 ok fps," + (b"60," if command.startswith("set") else b"30,"))
            with connect(0) as state, connect(1) as scene:
                common = dict(version=1, territoryId=962, sceneEpoch=7)

                def send(sock, **data):
                    sock.sendall((json.dumps(dict(common, **data))+"\n").encode())

                for seq in range(1, 171 if zone else 32):
                    if zone:
                        struct.pack_into("<4I2q", mem, 8, 640, 360, 28, 0, seq, int(time.time()*1000))
                        if seq in (60, 130):
                            with connect(2) as config:
                                config.sendall(b"RL1 set scale 75\n" if seq == 60 else b"RL1 reset all\n")
                                assert config.makefile("rb").readline().startswith(b"RL1 ok ")
                        if seq in (58, 120, 168):
                            slot, w, h = struct.unpack_from("<3I", mem, 0x108)
                            assert (w, h) == (640, 360) and slot < 3
                            start = 4096 + slot*34*1024*1024
                            raw = mem[start:start+4*w*h]
                            assert len(set(raw)) > 2
                            (directory / f"{seq}.bgra").write_bytes(raw)
                            hashes.append(hashlib.sha256(raw).hexdigest())
                            print(w, h, hashes[-1], flush=True)
                    send(state, seq=seq, position=[99, 55, 280], lookAt=[25, -14, 128], aspect=16/9,
                         verticalFovDeg=44, daySeconds=42000, weatherId=1, sentUnixMs=int(time.time()*1000), captureUs=seq*1000)
                    if seq == 3:
                        send(scene, type="pierBegin", revision=5, count=len(items))
                        for i in range(0, len(items), 64):
                            send(scene, type="pierChunk", revision=5, offset=i, instances=items[i:i+64])
                        send(scene, type="pierCommit", revision=5)
                    time.sleep(.04)
                words = struct.unpack_from("<45q", mem, 0x400)
                print("metrics", words)
                assert words[4] >= 20 and words[5] == 7 and words[6] >= 20
                assert words[8] and words[14] and words[20] == 5 and words[44] == 1
                assert words[9] > 0 and words[15] > 0 and words[11] == words[17] == 0
                if zone:
                    assert words[21] == words[22] == len(items)
                    assert hashes[0] != hashes[1] and hashes[0] == hashes[2]
                    marker = struct.unpack_from("<6q", mem, 0x300)
                    assert marker[1] > 0 and marker[2] == 7 and marker[3] == marker[1]*1000
                    print("RT marker", marker)
                    if layer:
                        transitions = struct.unpack_from("<q", mem, 0x650)[0]
                        print("Vulkan transitions", transitions)
                        assert transitions > 0
                    bones = ("j_kosi", "j_asi_a_l", "j_asi_a_r", "j_asi_b_l", "j_asi_b_r", "j_ude_a_l",
                             "j_ude_a_r", "j_kubi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kao")
                    for seq in range(171, 271):
                        struct.pack_into("<2q", mem, 24, seq, int(time.time()*1000))
                        lift = 0 if seq < 230 else .05
                        pose = b"".join(bytes([len(n)])+n.encode()+struct.pack("<7f", 0, lift, 0, 0, 0, 0, 1)
                                        for n in bones)
                        actors = [dict(id=i+1, body=body, yaw=0, position=[1.2*i, 0, 0],
                                       pose=base64.b64encode(pose).decode()) for i, body in enumerate((901, 1201))]
                        if recipes:
                            for actor in actors:
                                actor["appearance"] = json.dumps(recipes[str(actor["body"])], separators=(",", ":"))
                        send(state, seq=seq, position=[.68, 1.25, 4.4], lookAt=[.6, 1.05, 0], aspect=16/9,
                             verticalFovDeg=36, daySeconds=43200, weatherId=2, actors=actors, captureUs=seq*1000)
                        time.sleep(.04)
                        if seq in (225, 270):
                            slot = struct.unpack_from("<I", mem, 0x108)[0]
                            start = 4096 + slot*34*1024*1024
                            (directory / f"{seq}.bgra").write_bytes(mem[start:start+640*360*4])
                    count, mean, p95 = struct.unpack_from("<3q", mem, 0x400+45*8)
                    print("Posed actors on last tick, active tick mean/p95 us", count, mean, p95)
                    assert mean > 0 and p95 > 0
                    assert (directory / "225.bgra").read_bytes() != (directory / "270.bgra").read_bytes()
                state.sendall(b"{}\n")
            time.sleep(.7)
            words = struct.unpack_from("<45q", mem, 0x400)
            assert not words[8] and not words[14] and words[11] == 1
        finally:
            proc.terminate()
            try:
                proc.wait(12)
            except subprocess.TimeoutExpired:
                proc.kill()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--port", type=int, default=55382)
    parser.add_argument("--zone", type=Path, help="Use offscreen Vulkan with the harbor zone.json")
    parser.add_argument("--layer", type=Path, help="Private build directory containing layer.json and layer.so")
    parser.add_argument("--fixtures", type=Path, help="Optional generate_playable_fixtures JSON for Vulkan")
    options = parser.parse_args()
    if (options.layer or options.fixtures) and not options.zone:
        parser.error("--layer and --fixtures require --zone")
    if not 1024 <= options.port <= 65533 or 47160 <= options.port <= 47164:
        parser.error("Use three isolated ports")
    root = Path(tempfile.mkdtemp(dir=Path.home(), prefix="rl-check-"))
    print(root, flush=True)
    check(options.exe.resolve(), options.port, root, options.zone, options.layer, options.fixtures)
