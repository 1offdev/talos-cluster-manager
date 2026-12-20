"""Exercise approved or upstream candidate CLI contracts in a disposable repository copy."""
import argparse
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import sys
import tarfile
import tempfile

repo = Path(__file__).resolve().parents[1]


# Only metadata requests to the GitHub API receive the workflow token. Never
# pass it to redirect targets, unapproved executables or build processes.
api_token = os.environ.pop("COMPATIBILITY_GITHUB_TOKEN", "")


def fetch(url):
    authenticated = url.startswith("https://api.github.com/") and api_token
    options = ["--header", "@-"] if authenticated else ["--location"]
    header = f"Authorization: Bearer {api_token}\n".encode() if authenticated else None
    result = subprocess.run(["curl", "--proto", "=https", "--proto-redir", "=https", "--fail-with-body",
                             "--retry", "2", "-sS", "--max-time", "180", *options, url], input=header, stdout=subprocess.PIPE)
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


def archived_tool(name, pins, url, member, archive):
    expected = digest(archive)
    if expected == pins[name + "Archive"]:
        return pins[name]
    raw = fetch(url)
    if hashlib.sha256(raw).hexdigest() != expected:
        raise ValueError(f"{name} archive verification failed")
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as tar:
        entries = [e for e in tar if e.name == member]
        if len(entries) != 1 or not entries[0].isfile() or not 0 < entries[0].size <= 256 << 20:
            raise ValueError(f"Invalid {name} executable")
        with tar.extractfile(entries[0]) as executable:
            return hashlib.file_digest(executable, "sha256").hexdigest()


def latest(approved):
    govc, gov = release("vmware/govmomi")
    talos, ctl = release("siderolabs/talos")
    kube = version(fetch("https://dl.k8s.io/release/stable.txt").decode().strip())
    helm, _ = release("helm/helm")
    litestream, assets = release("benbjohnson/litestream")
    platforms = {}
    for target, pins in approved["Platforms"].items():
        system, arch = target.split("-")
        file = f"govc_{system.title()}_{'x86_64' if arch == 'amd64' else arch}.tar.gz"
        archive = digest(gov[file].removeprefix("sha256:"))
        binary = archived_tool("Govc", pins,
                               f"https://github.com/vmware/govmomi/releases/download/v{govc}/{file}",
                               "govc", archive)
        helm_url = f"https://get.helm.sh/helm-v{helm}-{target}.tar.gz"
        helm_archive = digest(fetch(helm_url + ".sha256").decode().strip())
        helm_binary = archived_tool("Helm", pins, helm_url, target + "/helm", helm_archive)
        cpu = "x86_64" if arch == "amd64" else arch
        file = f"litestream-{litestream}-{system}-{cpu}.tar.gz"
        ls_archive = digest(assets[file].removeprefix("sha256:"))
        ls_binary = archived_tool("Litestream", pins,
                                  f"https://github.com/benbjohnson/litestream/releases/download/v{litestream}/{file}",
                                  "litestream", ls_archive)
        url = f"https://dl.k8s.io/release/v{kube}/bin/{system}/{arch}/kubectl.sha256"
        platforms[target] = dict(GovcArchive=archive, Govc=binary,
                                 Helm=helm_binary, HelmArchive=helm_archive,
                                 Litestream=ls_binary, LitestreamArchive=ls_archive,
                                 Talosctl=digest(ctl["talosctl-" + target].removeprefix("sha256:")),
                                 Kubectl=digest(fetch(url).decode().strip()))
    # Optional terminal clients follow the reviewed controller compatibility pins.
    for target, pins in approved["Platforms"].items():
        for key in ("ArgoCd", "Flux", "FluxArchive"):
            platforms[target][key] = pins[key]
    candidate = dict(Flux=approved["Flux"], ArgoCd=approved["ArgoCd"], Govc=govc, Talosctl=talos, Kubectl=kube, Litestream=litestream, Helm=helm, Platforms=platforms)
    for name in ("Govc", "Talosctl", "Kubectl", "Helm", "Litestream"):
        if candidate[name] == approved[name]:
            for target in platforms:
                if any(value != approved["Platforms"][target][key] for key, value in platforms[target].items()
                       if key in (name, name + "Archive")):
                    raise ValueError(f"Unexpected digest change for approved {name} on {target}")
    return candidate


def verify_commands(tool_dir, env, work):
    contracts = {
        ("helm", "install"): ["--wait", "watcher", "--values", "--wait-for-jobs", "--namespace", "--timeout"],
        ("litestream", "list"): ["-socket", "-json"],
        ("litestream", "sync"): ["-socket", "-wait", "-timeout"],
        ("litestream", "ltx"): ["-config", "-no-expand-env", "-level", "-json"],
        ("litestream", "restore"): ["-config", "-no-expand-env", "-timestamp", "-o"],
        ("litestream", "replicate"): ["-config", "-no-expand-env", "-once", "-force-snapshot", "-enforce-retention"],
        ("litestream", "reset"): ["-config", "-no-expand-env"],
    }
    for (tool, command), flags in contracts.items():
        result = subprocess.run([tool_dir / tool, command, "-h"], env=env, cwd=work,
                                capture_output=True, text=True, timeout=15)
        help_text = result.stdout + result.stderr
        missing = [flag for flag in flags if not re.search(r"(?<![\w-])" + re.escape(flag) + r"(?![\w-])", help_text)]
        if missing:
            raise ValueError(f"{tool} {command} no longer advertises {missing}")
    print("PASS Helm and Litestream command contracts")


def verify_replication(binary, env, work):
    directory = work / "roundtrip"
    directory.mkdir()
    source, restored = directory / "source.db", directory / "restored.db"
    config = json.dumps({"dbs": [{"path": str(source), "replica": {
        "type": "file", "path": str(directory / "replica")}}]})

    def run(*args):
        subprocess.run([binary, args[0], "-no-expand-env", "-config", "-", *args[1:]],
                       cwd=directory, env=env, input=config, text=True, check=True, timeout=45)

    with contextlib.closing(sqlite3.connect(source)) as db:
        db.execute("PRAGMA journal_mode=WAL")
        db.execute("CREATE TABLE probe (id INTEGER PRIMARY KEY, value TEXT)")
        db.execute("INSERT INTO probe VALUES (1, 'before')")
        db.commit()
        run("replicate", "-once", "-force-snapshot")
        db.execute("INSERT INTO probe VALUES (2, 'after')")
        db.commit()
        run("replicate", "-once")
    run("restore", "-o", str(restored), str(source))
    with contextlib.closing(sqlite3.connect(restored.as_uri() + "?mode=ro", uri=True)) as db:
        if db.execute("PRAGMA integrity_check").fetchall() != [("ok",)] or db.execute(
                "SELECT * FROM probe ORDER BY id").fetchall() != [(1, "before"), (2, "after")]:
            raise ValueError("Litestream restore integrity or committed data mismatch")
    print("PASS Litestream snapshot, second replication, restore and SQLite integrity")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--latest", action="store_true", help="Test stable candidates without changing approved pins")
    parser.add_argument("--s3", action="store_true", help="Also run the browser and loopback S3 recovery exercise")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="manager-cli-") as tmp:
        work = Path(tmp)
        for name in ("Manager", "Checks", "VmwareChecks", "notices"):
            shutil.copytree(repo/name, work/name, ignore=shutil.ignore_patterns("bin", "obj", ".*", "__pycache__"))
        for name in ("global.json", "Directory.Build.props", "Talos.slnx", "LICENSE", "THIRD-PARTY.md"):
            shutil.copy2(repo/name, work/name)
        lock = work/"Manager/tools.lock.json"
        pins = json.loads(lock.read_text())
        approved = pins
        if args.latest:
            pins = latest(pins)
            lock.write_text(json.dumps(pins, indent=2) + "\n")
        if summary := os.getenv("GITHUB_STEP_SUMMARY"):
            with open(summary, "a", encoding="utf-8") as report:
                report.write("### " + ("Candidate" if args.latest else "Approved") + " toolset\n\n")
                report.write("| CLI | Approved | Selected |\n|---|---|---|\n")
                for tool in ("Govc", "Talosctl", "Kubectl", "Helm", "Litestream"):
                    report.write(f"| {tool} | {approved[tool]} | {pins[tool]} |\n")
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
        verify_commands(tool_dir, env, work)
        verify_replication(tool_dir / "litestream", env, work)
        run(sys.executable, "Checks/kubectl_probe.py")
        if args.s3 or not args.latest:
            run("dotnet", "publish", "Manager", "-c", "Release", "--no-restore", "-o", str(work / "publish"))
        if not args.latest:
            run(sys.executable, "Checks/licenses.py", str(work / "publish"))
        if args.s3:
            checks, = (work / ".artifacts").glob("*/bin/Checks/release/Checks.dll")
            run(sys.executable, "Checks/backups.py", str(work / "publish/Manager.dll"), str(checks))
        if sys.platform == "linux":
            run("sh", "VmwareChecks/run.sh")
        print("PASS isolated CLI checks. No pins promoted.")
        if summary:
            with open(summary, "a", encoding="utf-8") as report:
                report.write("\nAll tool checks passed. No versions promoted.\n")


if __name__ == "__main__":
    main()
