"""Exercise approved or upstream candidate CLI contracts in a disposable repository copy."""
import argparse
import contextlib
import copy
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


def release(project, target=None):
    ref = "tags/v" + version("v" + target) if target else "latest"
    data = json.loads(fetch(f"https://api.github.com/repos/{project}/releases/{ref}"))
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


required = ("Govc", "Talosctl", "Kubectl", "Helm", "Litestream")


def resolve(approved, selected, requested=None):
    """Resolve only official stable assets. Rebuild exact proposals independently on each runner."""
    candidate = copy.deepcopy(approved)
    projects = {"Govc": "vmware/govmomi", "Talosctl": "siderolabs/talos", "Helm": "helm/helm",
                "Litestream": "benbjohnson/litestream"}
    for name in selected:
        target = version("v" + requested[name]) if requested else None
        if name == "Kubectl":
            tag = target or version(fetch("https://dl.k8s.io/release/stable.txt").decode().strip())
        else:
            tag, assets = release(projects[name], target)
        if tuple(map(int, tag.split("."))) < tuple(map(int, approved[name].split("."))):
            raise ValueError(f"Refusing downgrade of {name}")
        candidate[name] = tag
        for platform, pins in candidate["Platforms"].items():
            system, arch = platform.split("-")
            cpu = "x86_64" if arch == "amd64" else arch
            if name == "Kubectl":
                url = f"https://dl.k8s.io/release/v{tag}/bin/{system}/{arch}/kubectl.sha256"
                pins[name] = digest(fetch(url).decode().strip())
            elif name == "Talosctl":
                pins[name] = digest(assets["talosctl-" + platform].removeprefix("sha256:"))
            else:
                if name == "Helm":
                    url = f"https://get.helm.sh/helm-v{tag}-{platform}.tar.gz"
                    archive = digest(fetch(url + ".sha256").decode().strip())
                    member = platform + "/helm"
                else:
                    file = (f"govc_{system.title()}_{cpu}.tar.gz" if name == "Govc"
                            else f"litestream-{tag}-{system}-{cpu}.tar.gz")
                    url = f"https://github.com/{projects[name]}/releases/download/v{tag}/{file}"
                    archive = digest(assets[file].removeprefix("sha256:"))
                    member = name.lower()
                pins[name] = archived_tool(name, approved["Platforms"][platform], url, member, archive)
                pins[name + "Archive"] = archive
            old = approved["Platforms"][platform]
            if tag == approved[name] and any(old[key] != pins[key] for key in (name, name + "Archive") if key in old):
                raise ValueError(f"Unexpected digest change for {name} on {platform}")
    if requested is not None and candidate != requested:
        raise ValueError("Candidate does not match official metadata and unchanged pins")
    return candidate


def encoded(pins):
    return json.dumps(pins, indent=2) + "\n"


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
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--latest", action="store_true", help="Test stable candidates without changing installed tools")
    mode.add_argument("--resolve", type=Path, help="Write a new proposal file without running it")
    mode.add_argument("--candidate", type=Path, help="Recheck an exact proposal against official digests, then test it")
    parser.add_argument("--tool", choices=(*required, "all"), default="all", help="Limit discovery to one required CLI")
    parser.add_argument("--catalog", action="store_true", help="Render and check every pinned catalog integration")
    parser.add_argument("--s3", action="store_true", help="Also run the browser and loopback S3 recovery exercise")
    args = parser.parse_args()
    selected = required if args.tool == "all" else (args.tool,)
    if args.resolve:
        if args.s3 or args.catalog:
            parser.error("Resolution only writes the proposal. Use --candidate to run tests.")
        proposal = resolve(json.loads((repo / "Manager/tools.lock.json").read_text()), selected)
        with args.resolve.open("x", encoding="utf-8") as output:
            output.write(encoded(proposal))
        return
    testing = args.latest or args.candidate is not None
    if not testing and args.tool != "all":
        parser.error("Choose --resolve, --latest or --candidate with --tool")
    with tempfile.TemporaryDirectory(prefix="manager-cli-") as tmp:
        work = Path(tmp)
        for name in ("Manager", "Checks", "VmwareChecks", "notices"):
            shutil.copytree(repo/name, work/name, ignore=shutil.ignore_patterns("bin", "obj", ".*", "__pycache__"))
        for name in ("global.json", "Directory.Build.props", "Talos.slnx", "LICENSE", "THIRD-PARTY.md"):
            shutil.copy2(repo/name, work/name)
        lock = work/"Manager/tools.lock.json"
        pins = json.loads(lock.read_text())
        approved = pins
        if testing:
            requested = json.loads(args.candidate.read_text()) if args.candidate else None
            if args.candidate and not isinstance(requested, dict):
                raise ValueError("Invalid tool proposal")
            pins = resolve(approved, selected, requested)
            lock.write_text(encoded(pins))
        fingerprint = hashlib.sha256(lock.read_bytes()).hexdigest()
        print("Tool manifest SHA-256", fingerprint, flush=True)
        if summary := os.getenv("GITHUB_STEP_SUMMARY"):
            with open(summary, "a", encoding="utf-8") as report:
                report.write("### " + ("Candidate" if testing else "Pinned") + " toolset\n\n")
                report.write(f"Manifest SHA-256 `{fingerprint}`\n\n")
                report.write("| CLI | Pinned | Selected |\n|---|---|---|\n")
                for tool in required:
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
        if args.catalog:
            checks, = (work / ".artifacts").glob("*/bin/Checks/release/Checks.dll")
            run("dotnet", str(checks), "--check-catalog")
        if args.s3 or not testing:
            run("dotnet", "publish", "Manager", "-c", "Release", "--no-restore", "-o", str(work / "publish"))
        if not testing:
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
