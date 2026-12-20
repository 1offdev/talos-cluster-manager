"""Scan publishable source and the Git index. Report locations only, never matching content."""
from pathlib import Path
import hashlib
import re
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
# Published upstream copyright contacts only. Any edit restores full email scanning.
notice_contacts = {
    "notices/cli-dependencies.txt": "1a9836cb4ae180099b9b55b337d1fc2b34592c04e9eaf4803e6abdf9643794eb",
    "notices/cli-kubectl.txt": "b0f8f68aa878bdd34674e1da583f883b2a597302e45b53836f2af778810650c2",
    "notices/dotnet-host.txt": "63602f4e12a4521c80c921faf58bd2abaabb376a5895dfe87857d4547c1c1179",
}
patterns = {
    "private IPv4 address": r"(?<![\w.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}\b",
    "local path": r"(?i)(?:/(?:Users|Volumes|home)/[^/\s]+/|[a-z]:[\\/]+Users[\\/]+)",
    "email": r"(?i)\b[\w.+-]+@(?!(?:[\w-]+\.)*example\.(?:com|net|org|invalid)\b)[\w.-]+\.[a-z]{2,}\b",
    "local hostname": r"(?i)\b[\w-]+\.(?:lan|local|home\.arpa)\b",
    "key or certificate": r"-----BEGIN (?:[A-Z0-9 ]*PRIVATE KEY|CERTIFICATE)-----\s+[A-Za-z0-9+/]{16}",
    "access token": r"\b(?:gh[pousr]_[\w]{30,}|github_pat_[\w]{40,}|AKIA[A-Z0-9]{16})\b",
    "embedded credentials": r"(?i)https?://[^\s/@]+:[^\s/@]+@",
}
rules = {name: re.compile(pattern) for name, pattern in patterns.items()}


def git(*args):
    return subprocess.check_output(["git", *args], cwd=root)


def names(*args):
    return [n.decode() for n in git("ls-files", "-z", *args).split(b"\0") if n]


def inspect(path, content, *, staged=False):
    if path == "Manager/wwwroot/InterVariable.woff2":
        return True
    upstream = path in notice_contacts and hashlib.sha256(content.replace(b"\r\n", b"\n")).hexdigest() == notice_contacts[path]
    if staged:
        path = "index/" + path
    if b"\0" in content:
        print(f"{path}: review unexpected binary")
        return False
    text = content.decode("utf-8", errors="replace")
    ok = True
    for label, rule in rules.items():
        if upstream and label == "email":
            continue
        match = rule.search(text)
        if match:
            print(f"{path}:{1 + text.count(chr(10), 0, match.start())}: review {label}")
            ok = False
    return ok


def main():
    staged = names("--cached")
    files = names("--cached", "--others", "--exclude-standard")
    ok = True
    for path in files:
        source = root / path
        if source.is_file() and not source.is_symlink():
            ok &= inspect(path, source.read_bytes())
    for path in staged:
        ok &= inspect(path, git("show", ":" + path), staged=True)
    if ok:
        print(f"PASS privacy patterns in {len(files)} source paths and {len(staged)} index entries")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
