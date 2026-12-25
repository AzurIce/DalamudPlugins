#!/usr/bin/env bash
# Build an independent local trial from an existing staged runtime and isolated Debug output.
set -euo pipefail
if [[ $# != 3 ]]; then
    echo "Usage: $0 PREVIOUS_TRIAL DEBUG_DIRECTORY NEW_DIRECTORY" >&2
    exit 2
fi
source_dir=$(cd "$(dirname "$0")/../plugins/RenderLab" && pwd -P)
previous=$(realpath "$1")
debug=$(realpath "$2")
dest=$(realpath -m "$3")
runtime=$(command -v ue-runtime)
exe=out/bridge-package/Linux/Fiendwater/Binaries/Linux/Fiendwater
(cd "$previous" && awk -v exe="$exe" '$2 == exe' launch.sha256 | sha256sum --check)
python3 - "$debug/RenderLab.json" <<'PY'
import json, sys
with open(sys.argv[1]) as f:
    manifest = json.load(f)
if manifest["InternalName"] != "RenderLab" or manifest["DalamudApiLevel"] != 15:
    sys.exit("Unexpected RenderLab manifest")
PY
mkdir "$dest"
cd "$dest"
# Independent inodes even on filesystems without copy-on-write support.
cp -a --reflink=auto "$previous"/{out,VulkanInclude} .
if find out VulkanInclude -type l -print -quit | grep -q .; then
    echo 'Expected a self-contained runtime without symlinks' >&2
    exit 1
fi
rm -rf out/bridge-package/Linux/{Engine,Fiendwater}/Saved
mkdir -p plugins/RenderLab gpu-bridge
cp "$debug"/RenderLab.{dll,json,deps.json} plugins/RenderLab/
cp "$source_dir"/gpu-bridge/*.{cpp,inc,c,sh,json,py} gpu-bridge/
cp "$source_dir"/UeRenderSettings.md .
cp "$source_dir"/README.md RenderLab.md
cp "$source_dir"/Trial.md README.md
printf '#!/usr/bin/env bash\nset -euo pipefail\nexport PATH=%q:"$PATH"\n' "$(dirname "$runtime")" >start
cat >>start <<'RUN'
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
root=$(pwd -P)
sha256sum --check --quiet launch.sha256
export VKINC="$root/VulkanInclude" RL_PORT=47162 RL_SETTINGS_PORT=47164
exec python3 "$root/gpu-bridge/run.py" "$@" --project "$root"
RUN
chmod +x start
sha256sum start "$exe" plugins/RenderLab/* gpu-bridge/* >launch.sha256
./start --check
