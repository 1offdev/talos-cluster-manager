"""Check a clean, framework-dependent Manager publish against reviewed inputs."""
import hashlib
import json
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(__file__).resolve().parents[1]


def require(condition, message):
    if not condition:
        raise SystemExit(f"License review required: {message}")


def digest(path):
    data = path.read_bytes()
    if path.suffix != ".woff2":
        data = data.replace(b"\r\n", b"\n")
    return hashlib.sha256(data).hexdigest()


def check(output):
    review = json.loads((root / "Checks/licenses.json").read_text())
    for path, expected in review["sha256"].items():
        source = root / path
        require(source.is_file() and digest(source) == expected, path)

    def verify(source, target):
        dest = output / target
        require(dest.is_file() and source.read_bytes() == dest.read_bytes(), f"missing or changed {target}")

    for path in ("LICENSE", "THIRD-PARTY.md"):
        verify(root / path, path)
    for source in (root / "notices").glob("*.txt"):
        verify(source, "notices/" + source.name)
    for name in ("packages.lock.json", "tools.lock.json"):
        verify(root / "Manager" / name, "notices/" + name)
    for path in review["sha256"]:
        if path.startswith("Manager/wwwroot/"):
            verify(root / path, path.removeprefix("Manager/"))

    cache = Path(subprocess.check_output(
        ["dotnet", "msbuild", "Manager", "-getProperty:NuGetPackageRoot"], cwd=root, text=True).strip())
    packages = json.loads((root / "Manager/packages.lock.json").read_text())["dependencies"]["net11.0"]
    notices = {p.read_bytes() for p in (output / "notices").glob("*.txt")}
    for name, package in packages.items():
        folder = cache / name.lower() / package["resolved"]
        manifest = ET.parse(folder / (name.lower() + ".nuspec"))
        license_node = manifest.find(".//{*}license")
        require(license_node is not None, name)
        if name == "SQLite":
            require(license_node.get("type") == "file" and license_node.text == "LICENSE.txt", name)
            require((folder / "LICENSE.txt").read_text().strip() ==
                    (output / "notices/SQLite.txt").read_text().strip(), name)
        else:
            expected = "Apache-2.0" if name.startswith(("AWSSDK.", "SQLitePCLRaw.")) else "MIT"
            require(license_node.get("type") == "expression" and license_node.text == expected, name)
        for path in folder.rglob("*"):
            if path.is_file() and "notice" in path.name.lower():
                require(path.read_bytes() in notices, f"{name} {path.name}")

    cli = (output / "notices/cli-upstream.txt").read_text()
    tools = json.loads((root / "Manager/tools.lock.json").read_text())
    for key, version in tools.items():
        if key != "Platforms":
            label = "Argo CD CLI" if key == "ArgoCd" else key.lower()
            require(f"{label} v{version} (" in cli, key)
    print(f"PASS reviewed inputs, {len(packages)} packages, {len(tools)-1} CLI pins and published notices")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python3 Checks/licenses.py PUBLISH_DIRECTORY")
    check(Path(sys.argv[1]))
