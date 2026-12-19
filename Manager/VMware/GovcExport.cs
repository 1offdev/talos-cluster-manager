using System.Text.Json;

namespace Manager;

internal static class GovcExport
{
    internal static string Render(string json)
    {
        // Escape punctuation in inventory data, even when the caller used a relaxed encoder.
        using var document = JsonDocument.Parse(json);
        var plan = JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        var cleanup = document.RootElement.GetProperty("cleanup").ValueKind == JsonValueKind.Array;
        var guidance = cleanup
            ? "# CLEANUP. Confirm exclusive access, ownership and no dependent deployments before proceeding.\n" +
              "# Never recreate a missing account. Review saved connections and profiles separately."
            : "# SETUP. First create a dedicated local SSO person user in vSphere. Never put passwords in arguments.";
        return Header + "\n" + guidance + "\n" + Start + "\n" + plan + "\n" + Shared + "\n" +
            (cleanup ? Cleanup : Setup) + "\n" + Main + "\n";
    }

    private const string Header = """
#!/usr/bin/env bash
# Standalone vCenter plan. Review on a trusted workstation. No manager connection or saved credentials.
# Requires Bash, Python 3.9+ and govc 0.56.2 on PATH. For a private CA set GOVC_TLS_CA_CERTS to its PEM path.
# --plan prints the plan offline. No arguments checks vCenter without changes. --apply requires confirmation.
# Pause other inventory changes. On interruption inspect vCenter before retrying. No automatic rollback.
""";

    private const string Start = """
set -eu
exec python3 -I - "$@" <<'VCENTER_PYTHON'
import getpass, json, os, re, shutil, subprocess, sys, tempfile, warnings
from urllib.parse import urlsplit

# Reviewed values are data. Only fixed govc operations below are executable.
plan = json.loads(r'''
""";

    private const string Shared = """
''')
layout = plan["layout"]
request = layout["request"]
parent = request["parent"]
template = request["template"]
principal = layout["principal"]
account, domain = principal.split("@")
instance, dc = parent["datacenter"].split("/")
compute = parent["compute"]
targets = layout["targets"]
roles = plan["roles"]
cleanup = plan["cleanup"]
endpoint = plan["endpoint"].rstrip("/")
applying = sys.argv[1:] == ["--apply"]
aliases = {principal.casefold(), (domain + "\\" + account).casefold()}

def require(condition, message):
    if not condition:
        raise SystemExit("Stopped. " + message)

def ask(message):
    print(message, end=" ", file=sys.stderr, flush=True)
    with open("/dev/tty", encoding="utf8") as terminal:
        return terminal.readline().rstrip("\n")

def confirm(phrase):
    require(ask("Type " + phrase + " to confirm:") == phrase, "Confirmation did not match.")

def run(command, *args):
    result = subprocess.run([binary, command, *args], env=env, timeout=60,
                            stdin=subprocess.DEVNULL, capture_output=True)
    require(result.returncode == 0, "govc " + command + " failed. Inspect access, TLS and vCenter tasks before retrying.")
    return result.stdout.decode("utf8")

def query(command, *args):
    return json.loads(run(command, "-json", *args))

def change(command, *args):
    require(applying, "A write was requested outside apply mode.")
    print("Applying", command, *args, flush=True)
    run(command, *args)

def ref(value):
    result = value["type"] + ":" + value["value"]
    require(re.fullmatch(r"[A-Za-z]+:[a-zA-Z0-9_-]+", result), "Invalid inventory reference.")
    return result

def properties(key, *names):
    result = {entry["name"]: entry["val"] for entry in query("collect", key, *names)}
    require(set(result) == set(names), "Missing inventory properties on " + key)
    return result

def refs(value):
    return {ref(obj) for obj in value["_value"] or []}

def path_check(key, expected):
    row, = query("ls", "-L", "-l", key)["elements"]
    require(ref(row["Object"]) == key and row["Path"] == expected, "Path changed for " + key)

def children(key):
    fields = ["vm", "resourcePool"] if key.startswith("ResourcePool:") else ["childEntity"]
    return set().union(*(refs(v) for v in properties(key, *fields).values()))

def identity():
    users = [row["Id"] for row in query("sso.user.ls")]
    require({u["Domain"].casefold() for u in users} == {domain.casefold()}, "Local SSO domain mismatch.")
    matches = [u for u in users if u["Name"].casefold() == account.casefold()]
    require(len(matches) == 1, "Cannot identify the dedicated local SSO user. Review the account in vSphere.")
    data = query("sso.user.id", principal)
    user = data["User"]
    require(user["Kind"] == "person" and user["Id"] == matches[0], "SSO user identity changed.")
    require(all(g["Name"].casefold() in {"users", "everyone"} for g in data["Group"] or []),
            "Review additional SSO group memberships before continuing.")

def role_ids():
    ids = {}
    implicit = {"System.Read", "System.View", "System.Anonymous"}
    for role in query("role.ls"):
        name = role["name"]
        if name.casefold() not in {s.casefold() for s in [*roles, "ReadOnly"]}:
            continue
        require(name not in ids, "Duplicate role " + name)
        if name != "ReadOnly":
            require(name in roles and not role["system"] and set(role["privilege"]) - implicit == set(roles[name]),
                    "Conflicting role " + name + ". No role will be overwritten.")
        ids[name] = role["roleId"]
    require(ids.get("ReadOnly") == -2, "Cannot verify built-in ReadOnly role.")
    return ids

def permissions(key=None):
    result = query("permissions.ls", "-i", "-a=false", key) if key else query("role.usage", "-i")
    require(isinstance(result["Roles"], list), "Cannot verify role assignments.")
    return result.get("Permissions") or []

def own(permission):
    return permission["group"] is False and permission["principal"].casefold() in aliases

def assigned(key, role, number):
    matches = [entry for entry in permissions(key) if own(entry)]
    if not matches:
        return False
    require(len(matches) == 1 and matches[0]["roleId"] == number and
            matches[0]["propagate"] == (role == "TCM-VMs"), "Conflicting direct permission on " + key)
    return True

def verify_inventory():
    about = query("about")["about"]
    require(about["apiType"] == "VirtualCenter" and about["instanceUuid"].lower() == instance,
            "Wrong vCenter instance.")
    labels = layout["labels"]
    path_check(parent["folder"], labels[2])
    path_check(parent["pool"], plan["poolPath"])
    for key, name in [(dc, labels[0]), (compute, labels[1]), (parent["pool"], labels[3]),
                      (parent["datastore"], labels[4]), (parent["network"], labels[5])]:
        require(properties(key, "name")["name"] == name, "Inventory name changed for " + key)
    data = properties(compute, "host", "resourcePool", "network", "datastore")
    require(ref(properties(parent["pool"], "owner")["owner"]) == compute, "Pool owner changed.")
    require(template["createPools"] or ref(data["resourcePool"]) != parent["pool"],
            "Direct grants to the root pool are unsupported. Select a child pool.")
    hosts = refs(data["host"]) if compute.startswith("ClusterComputeResource:") else set()
    require(hosts == {i for i in layout["browse"] if i.startswith("HostSystem:")}, "Host scope changed.")
    for field in ["network", "datastore"]:
        require(parent[field] in refs(data[field]), "Compute placement changed for " + field)
    if parent["network"].startswith("DistributedVirtualPortgroup:"):
        field = "config.distributedVirtualSwitch"
        require(ref(properties(parent["network"], field)[field]) in layout["browse"], "Switch changed.")
""";

    private const string Setup = """
# Resolve direct children only, rejecting case collisions and objects outside the selected compute.
def child(kind, base, name, expected, write):
    if base is None:
        require(expected is None, "Missing reviewed parent.")
        return None
    field = "childEntity" if kind == "Folder" else "resourcePool"
    def lookup():
        matches = []
        for key in refs(properties(base, field)[field]):
            if not key.startswith(kind + ":"):
                continue
            obj = properties(key, "name", "parent")
            if obj["name"].casefold() == name.casefold():
                require(obj["name"] == name and ref(obj["parent"]) == base, "Child name or parent conflicts.")
                matches.append(key)
        require(len(matches) <= 1, "Ambiguous child " + name)
        return matches[0] if matches else None
    key = lookup()
    require(not expected or expected == key, "Reviewed child changed for " + name)
    if key is None and write:
        change("folder.create" if kind == "Folder" else "pool.create", "-dc", dc, base + "/" + name)
        key = lookup()
        require(key, "Could not confirm creation of " + name)
    print(kind, name, "under", base, key or "to create")
    if key and kind == "ResourcePool":
        require(ref(properties(key, "owner")["owner"]) == compute, "Child pool owner changed.")
    return key

def scopes(write=False):
    root = child("Folder", parent["folder"], template["folder"], layout["root"], write)
    result = [(i, "ReadOnly") for i in layout["browse"]] + [(root, "ReadOnly"),
              (parent["datastore"], "TCM-Storage"), (parent["network"], "TCM-Network")]
    folders = []
    if not template["createPools"]:
        result.append((parent["pool"], "TCM-Compute"))
    for target in targets:
        name = target["name"]
        folder = child("Folder", root, name, target["folder"], write)
        if folder:
            require(not children(folder), "Occupied folder " + folder)
            folders.append(folder)
        if template["createPools"]:
            pool = child("ResourcePool", parent["pool"], template["poolPrefix"] + "-" + name, target["pool"], write)
            require(not pool or not children(pool), "Occupied child pool.")
            result.append((pool, "TCM-Compute"))
        result.append((folder, "TCM-VMs"))
    require(not root or children(root) == set(folders), "Unexpected managed root contents.")
    return result

def inspect():
    verify_inventory()
    identity()
    if template["createPools"] and compute.startswith("ClusterComputeResource:"):
        require(properties(compute, "configurationEx")["configurationEx"]["drsConfig"]["enabled"] is True,
                "Creating pools requires DRS on the compute cluster.")
    ids = role_ids()
    for role in roles:
        require(plan["readOnlyReview"] or role in ids or role in layout["newRoles"], "Reviewed role missing: " + role)
        print("Reuse" if role in ids else "Create", role, *roles[role])
    grants = scopes()
    matched = 0
    for key, role in grants:
        exists = key and assigned(key, role, ids.get(role))
        matched += int(bool(exists))
        print("Keep" if exists else "Grant", role, key or "(new object)", "propagate" if role == "TCM-VMs" else "direct")
    require(sum(map(own, permissions())) == matched, "Unexpected direct grants for the service account.")
    return ids, grants

def apply(ids, reviewed):
    for role, privileges in roles.items():
        if role not in ids:
            change("role.create", role, *privileges)
    ids = role_ids()
    require(roles.keys() <= ids.keys(), "Role creation was not confirmed.")
    for (key, role), (expected, _) in zip(scopes(True), reviewed):
        require(key and (not expected or key == expected), "Grant target changed.")
        if assigned(key, role, ids[role]):
            continue
        if role == "TCM-VMs":
            require(not children(key), "Folder is occupied.")
        change("permissions.set", "-i", "-principal", principal, "-role", role,
               "-propagate=" + ("true" if role == "TCM-VMs" else "false"), key)
        require(assigned(key, role, ids[role]), "Grant not confirmed on " + key)
    print("Direct grants verified. Test inventory and effective privileges using the limited service account.")
""";

    private const string Cleanup = """
# Cleanup uses the explicit, ordered removal list only. Never infer ownership from names.
selected = [item for item in cleanup if item["keep"] is None]
grants = [item for item in cleanup if item["kind"] == "Permission"]

def verify_container(item, before):
    key = item["id"]
    path_check(key, item["inventoryPath"])
    obj = properties(key, "parent", "name")
    require(ref(obj["parent"]) == item["parent"] and obj["name"] == item["name"], "Container changed.")
    allowed = {i["id"] for i in selected if i["parent"] == key} if before else set()
    require(children(key) == allowed, "Unexpected contents in " + key)
    expected = int(before and any(i in selected and i["id"] == key for i in grants))
    require(len(permissions(key)) == expected, "Unexpected direct access on " + key)

def verify_grant(item, ids):
    key, role = item["id"], item["name"]
    if item["inventoryPath"]:
        path_check(key, item["inventoryPath"])
    require(ids[role] == item["roleId"] and assigned(key, role, ids[role]), "Grant changed on " + key)

def inspect():
    verify_inventory()
    require(selected, "No eligible resources selected.")
    if grants or any(i["kind"] == "Account" for i in selected):
        identity()
    ids = role_ids()
    usage = permissions()
    require(sum(map(own, usage)) == len(grants), "Service account permissions changed.")
    for item in grants:
        verify_grant(item, ids)
    for item in selected:
        key, kind = item["id"], item["kind"]
        require(item["origin"] != "Reused", "Reused resource selected.")
        if kind in ("Folder", "Pool"):
            verify_container(item, True)
        elif kind == "Role":
            number = ids[item["name"]]
            require(item["name"] in roles and number == item["roleId"], "Role changed.")
            expected = sum(i in selected and i["roleId"] == number for i in grants)
            require(sum(p["roleId"] == number for p in usage) == expected, "Role has other assignments.")
        elif kind == "Account":
            require(key == principal and all(i in selected for i in grants), "Account has retained permissions.")
        else:
            require(kind == "Permission", "Unknown cleanup operation.")
    return ids, selected

def apply(ids, reviewed):
    for item in reviewed:
        key, kind, name = item["id"], item["kind"], item["name"]
        if kind == "Permission":
            verify_grant(item, role_ids())
            change("permissions.remove", "-i", "-principal", principal, key)
            require(not any(map(own, permissions(key))), "Removal not confirmed.")
        elif kind in ("Folder", "Pool"):
            verify_container(item, False)
            change("object.destroy", key)
            require(key not in children(item["parent"]), "Parent still references " + key)
        elif kind == "Role":
            require(role_ids()[name] == ids[name] and not any(p["roleId"] == ids[name] for p in permissions()),
                    "Role changed or is still assigned.")
            change("role.remove", name)
            require(name not in role_ids(), "Role removal not confirmed.")
        elif kind == "Account":
            identity()
            require(not any(map(own, permissions())), "Account still has direct permissions.")
            change("sso.user.rm", account)
            require(not any(u["Id"]["Name"].casefold() == account.casefold() for u in query("sso.user.ls")),
                    "Account removal not confirmed.")
    print("Cleanup verified. Review saved connections and profiles separately.")
""";

    private const string Main = """
def main():
    global binary, env
    require(sys.argv[1:] in ([], ["--apply"], ["--plan"]), "Expected --plan, --apply or no arguments.")
    print(json.dumps(plan, indent=2))
    if sys.argv[1:] == ["--plan"]:
        return
    url = urlsplit(endpoint)
    require(url.scheme == "https" and url.hostname and not url.username and not url.password and
            not url.path and not url.query and not url.fragment, "Use an HTTPS vCenter origin.")
    require(re.fullmatch(r"svc-[a-z0-9][a-z0-9_-]{1,43}", account) and account == request["account"] and
            domain == layout["domain"], "Invalid service account.")
    binary = shutil.which("govc")
    require(binary, "Install govc 0.56.2 on PATH.")
    with tempfile.TemporaryDirectory() as home:
        env = {"HOME": home, "GOVC_INSECURE": "false", "GOVC_PERSIST_SESSION": "false", "GOVC_URL": endpoint + "/sdk"}
        if os.getenv("GOVC_TLS_CA_CERTS"):
            env["GOVC_TLS_CA_CERTS"] = os.environ["GOVC_TLS_CA_CERTS"]
        require(run("version").strip() == "govc 0.56.2", "Use reviewed govc version 0.56.2.")
        user = ask("Temporary administrator for " + endpoint + ":").strip()
        require(user and user.casefold() not in aliases | {account.casefold()}, "Use a separate administrator.")
        warnings.simplefilter("error", getpass.GetPassWarning)
        env["GOVC_USERNAME"] = user
        env["GOVC_PASSWORD"] = getpass.getpass("Administrator password: ")
        require(env["GOVC_PASSWORD"], "Empty password.")
        review = inspect()
        if not applying:
            print("Dry run complete. No changes made. Review the plan before using --apply.")
            return
        if cleanup is not None:
            print("Confirm ownership and exclusive access. Check for dependent deployments. Removal is irreversible.")
            if any(i["origin"].startswith("Unverified") for i in selected):
                confirm("I VERIFIED OWNERSHIP " + principal)
        confirm(("REMOVE " if cleanup is not None else "CONFIGURE ") + principal)
        require(inspect() == review, "Inventory changed during confirmation.")
        apply(*review)

try:
    main()
except (Exception, KeyboardInterrupt):
    raise SystemExit("Stopped. Check credentials, TLS trust, inventory, tool responses and recent tasks before retrying.")
VCENTER_PYTHON
""";
}
