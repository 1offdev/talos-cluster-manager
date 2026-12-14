"""Exercise approved or upstream candidate CLI contracts in a disposable repository copy."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile

repo = Path(__file__).resolve().parents[1]


def fetch(url):
    result = subprocess.run(["curl", "--proto", "=https", "--proto-redir", "=https", "--fail-with-body",
                             "--retry", "2", "-sSL", "--max-time", "180", url], stdout=subprocess.PIPE)
    if result.returncode:
        raise RuntimeError(f"Download failed for {url} {result.stdout[:512]!r}")
    return result.stdout


def version(tag):
    if not re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", tag):
        raise ValueError("Expected a stable release tag")
    return tag[1:]


def digest(text):
    if not re.fullmatch("[a-f0-9]{64}", text):
        raise ValueError("Expected an official SHA-256 digest")
    return text


def release(project):
    data = json.loads(fetch(f"https://api.github.com/repos/{project}/releases/latest"))
    if data["draft"] or data["prerelease"]:
        raise ValueError("Only stable releases can be tested")
    return version(data["tag_name"]), {a["name"]: a["digest"] for a in data["assets"]}


def latest(approved):
    govc, gov = release("vmware/govmomi")
    talos, ctl = release("siderolabs/talos")
    kube = version(fetch("https://dl.k8s.io/release/stable.txt").decode().strip())
    platforms = {}
    for target, pins in approved["Platforms"].items():
        system, arch = target.split("-")
        file = f"govc_{system.title()}_{'x86_64' if arch == 'amd64' else arch}.tar.gz"
        archive = digest(gov[file].removeprefix("sha256:"))
        binary = pins["Govc"]
        if archive != pins["GovcArchive"]:
            raw = fetch(f"https://github.com/vmware/govmomi/releases/download/v{govc}/{file}")
            if hashlib.sha256(raw).hexdigest() != archive:
                raise ValueError("govc archive verification failed")
            with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as tar:
                if not tar.getmember("govc").isfile():
                    raise ValueError("Invalid govc archive")
                binary = hashlib.sha256(tar.extractfile("govc").read()).hexdigest()
        url = f"https://dl.k8s.io/release/v{kube}/bin/{system}/{arch}/kubectl.sha256"
        platforms[target] = dict(GovcArchive=archive, Govc=binary,
                                 Helm=pins["Helm"], HelmArchive=pins["HelmArchive"],
                                 Litestream=pins["Litestream"], LitestreamArchive=pins["LitestreamArchive"],
                                 Talosctl=digest(ctl["talosctl-" + target].removeprefix("sha256:")),
                                 Kubectl=digest(fetch(url).decode().strip()))
    candidate = dict(Govc=govc, Talosctl=talos, Kubectl=kube, Litestream=approved["Litestream"], Helm=approved["Helm"], Platforms=platforms)
    for name in ("Govc", "Talosctl", "Kubectl"):
        if candidate[name] == approved[name]:
            for target in platforms:
                if platforms[target][name] != approved["Platforms"][target][name]:
                    raise ValueError(f"Unexpected digest change for approved {name} on {target}")
    return candidate


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--latest", action="store_true", help="Test stable candidates without changing approved pins")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="manager-cli-") as tmp:
        work = Path(tmp)
        for name in ("Manager", "Checks", "VmwareChecks"):
            shutil.copytree(repo/name, work/name, ignore=shutil.ignore_patterns("bin", "obj", ".*", "__pycache__"))
        for name in ("global.json", "Directory.Build.props", "Talos.slnx"):
            shutil.copy2(repo/name, work/name)
        lock = work/"Manager/tools.lock.json"
        pins = json.loads(lock.read_text())
        if args.latest:
            pins = latest(pins)
            lock.write_text(json.dumps(pins, indent=2) + "\n")
        print("Testing", {k: v for k, v in pins.items() if k != "Platforms"}, flush=True)
        env = dict(os.environ, TALOS_MANAGER_TOOLS=str(work/"tools"), TALOS_MANAGER_BUNDLED="0",
                   TALOS_MANAGER_HOME=str(work/"data"), TALOS_MANAGER_KEYS=str(work/"keys"),
                   TALOS_MANAGER_KEYCHAIN="off", TALOS_MANAGER_VM_ROOT="")
        def run(*cmd):
            subprocess.run(cmd, env=env, cwd=work, check=True)
        run("dotnet", "restore", "--locked-mode")
        run("dotnet", "run", "--project", "Checks", "-c", "Release", "--no-restore")
        tool_dir, = (work/"tools").glob("*/*")
        env["PATH"] = str(tool_dir) + os.pathsep + env["PATH"]
        run(sys.executable, "Checks/kubectl_probe.py")
        if sys.platform == "linux":
            run("sh", "VmwareChecks/run.sh")
        print("PASS isolated CLI checks. No pins promoted.")


if __name__ == "__main__":
    main()
