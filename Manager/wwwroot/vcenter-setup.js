const form = document.getElementById("vc-setup");
const fields = form.elements;
const cleanup = form.dataset.mode === "cleanup";
document.getElementById("copy-principal").onclick = async () => {
    const feedback = document.getElementById("copy-result");
    try {
        await navigator.clipboard.writeText(document.getElementById("setup-principal").textContent);
        feedback.textContent = "Copied";
    } catch { feedback.textContent = "Select the account name and copy it manually."; }
    setTimeout(() => feedback.textContent = "", 2000);
};
const panels = Array.from(form.querySelectorAll("[data-panel]"));
const steps = document.querySelectorAll(".setup-progress li");
const next = form.querySelector("button[type=submit]");
const back = document.getElementById("setup-back");
const status = document.getElementById("setup-status");
const inputs = document.getElementById("setup-fields");
const names = ["Read inventory", "Continue", cleanup ? "Review removals" : "Review changes", cleanup ? "Remove reviewed items" : "Apply setup"];
let page = 0, ticket = "", busy = false, timer;
form.noValidate = true;

const workflow = document.getElementById("setup-mode");
let mode = form.dataset.mode;
const initialHelp = new Map(["setup-intro", "setup-parents", "setup-pools-label", "setup-pool-help", "setup-shared", "setup-env-help"]
    .map(id => [id, document.getElementById(id)?.textContent]));
function configure() {
    if (cleanup) return;
    const verify = mode === "verify";
    const exporting = mode === "export";
    const title = verify ? "Verify service account access" : exporting ? "Export vCenter setup scripts" : "Prepare vCenter";
    document.querySelector(".vc-setup h1").textContent = title;
    document.title = title + " · Talos Cluster Manager";
    const operatorLabel = verify ? "Service account" : exporting ? "Inventory reader" : "Temporary administrator";
    form.querySelector("label[for=setup-operator]").textContent = operatorLabel;
    form.querySelector("label[for=setup-temp]").textContent = operatorLabel + " password";
    fields.operator.placeholder = verify ? "svc-talos-manager@sso.example.invalid" : "";
    document.getElementById("setup-intent").textContent = {
        prepare: "Use an account with local SSO user administration, inventory, role and permission management rights. Review the plan before applying it.",
        export: "Sign in with read access to the target inventory. A vCenter administrator can review and run the exported script independently. No administrator password is needed here.",
        verify: "Sign in with the limited account, including its local SSO domain. TCM checks inventory visibility and required permissions without changing vCenter or saving the connection."
    }[mode];
    const verifyHelp = {
        "setup-intro": "Check access after independent setup or a permissions change. This check cannot rule out extra privileges.",
        "setup-parents": "Select the original placement. The account must see the folder above the managed folder and the pool above the environment pools.",
        "setup-pools-label": "Setup used dedicated child pools",
        "setup-pool-help": "Clear this option if all environments use the selected pool.",
        "setup-shared": "Use the original network and datastore. No VMs will be created.",
        "setup-env-help": "Enter the existing environment names, separated by commas."
    };
    for (const [id, text] of initialHelp)
        document.getElementById(id).textContent = verify ? verifyHelp[id] : text;
    document.getElementById("setup-template-options").hidden = verify;
    form.querySelectorAll("[data-apply]").forEach(node => node.hidden = mode !== "prepare");
    document.getElementById("setup-sso").hidden = !exporting;
    fields.domain.required = exporting;
    fields.account.readOnly = verify;
    document.getElementById("setup-identity").textContent = verify
        ? "Use the original template below to check access to each environment."
        : exporting ? "An administrator must create this dedicated user in vSphere before applying the script."
        : "The local SSO domain is detected from vCenter. Use a dedicated account outside administrative groups.";
    document.getElementById("setup-export-note").hidden = !exporting;
    document.getElementById("setup-approval").hidden = exporting;
    steps[3].textContent = verify ? "4. Results" : exporting ? "4. Export" : "4. Review";
    names[2] = verify ? "Verify access" : exporting ? "Review scripts" : "Review changes";
}
if (workflow) {
    workflow.value = mode;
    configure();
    workflow.addEventListener("change", () => {
        clearCredentials();
        fields.account.value = fields.account.defaultValue;
        fields.resume.checked = false;
        mode = workflow.value;
        configure();
        message("");
    });
}

const tabs = Array.from(form.querySelectorAll('[role="tab"]'));
const summaryPanel = document.getElementById("panel-summary");
const scriptPanel = document.getElementById("panel-script");
const scriptCode = document.getElementById("setup-script");
const download = document.getElementById("download-script");
let scripts;

function selectTab(tab) {
    for (const option of tabs) {
        option.setAttribute("aria-selected", String(option === tab));
        option.tabIndex = option === tab ? 0 : -1;
    }
    const summary = tab === tabs[0];
    summaryPanel.hidden = !summary;
    scriptPanel.hidden = summary;
    next.hidden = !summary || mode === "export";
    if (download.hasAttribute("href")) URL.revokeObjectURL(download.href);
    download.removeAttribute("href");
    scriptCode.textContent = "";
    scriptPanel.querySelectorAll('[role="status"]').forEach(status => status.textContent = "");
    if (summary) return;

    scriptPanel.setAttribute("aria-labelledby", tab.id);
    const bash = tab.id === "tab-govc";
    const filename = "tcm-" + (cleanup ? "cleanup" : "prepare") + (bash ? ".sh" : ".ps1");
    document.getElementById("setup-script-name").textContent = filename;
    document.getElementById("setup-script-guide").textContent = bash
        ? "Use a trusted workstation with Bash, Python 3.9 or later and govc 0.56.2. Trust the vCenter CA locally or set GOVC_TLS_CA_CERTS to the PEM file path."
        : "Use a fresh PowerShell 7.4 or newer session with VMware.VimAutomation.Core and a trusted vCenter certificate.";
    document.querySelector("#setup-check code").textContent = (bash ? "bash ./" : "pwsh -NoProfile -File ./") + filename;
    scriptCode.textContent = bash ? scripts.govc : scripts.powercli;
    scriptCode.parentElement.scrollTop = scriptCode.parentElement.scrollLeft = 0;
    download.href = URL.createObjectURL(new Blob([scriptCode.textContent], {type: "text/plain;charset=utf-8"}));
    download.download = filename;
}

for (const [index, tab] of tabs.entries()) {
    tab.addEventListener("click", () => selectTab(tab));
    tab.addEventListener("keydown", event => {
        const target = {ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: tabs.length - 1}[event.key];
        if (target === undefined) return;
        event.preventDefault();
        const selected = tabs[(target + tabs.length) % tabs.length];
        selectTab(selected);
        selected.focus();
    });
}

function reviewScripts(result) {
    scripts = result.scripts;
    const available = !!(scripts?.govc && scripts?.powercli);
    tabs[0].parentElement.hidden = !available;
    const warning = document.getElementById("setup-scripts-error");
    warning.textContent = result.scriptsError || "Scripts are unavailable for this plan.";
    warning.hidden = available;
    document.getElementById("setup-export-note").hidden = !available || mode !== "export";
    selectTab(tabs[0]);
}

function clearScripts() {
    scripts = null;
    selectTab(tabs[0]);
    next.hidden = false;
}

function show(index) {
    if (index !== 3) clearScripts();
    page = index;
    panels.forEach((panel, i) => {
        panel.hidden = i !== index;
        if (i === index) steps[i].setAttribute("aria-current", "step");
        else steps[i].removeAttribute("aria-current");
    });
    next.textContent = names[index];
    next.className = cleanup && index === 3 ? "danger" : "primary";
    if (cleanup) fields.exclusive.checked = false;
    back.hidden = index === 0;
    message("");
    if (index === 2) tree();
    panels[index].querySelector("h2").focus();
}

function clearCredentials() {
    clearTimeout(timer);
    for (const name of ["operator", "temporary", "service-password", "repeat", "confirmation"]) fields[name].value = "";
    ticket = "";
    clearScripts();
}
function touch() {
    clearTimeout(timer);
    timer = setTimeout(() => {
        clearCredentials();
        show(0);
        message("Setup expired. Temporary credentials cleared. Sign in again.", true);
    }, 600000);
}
window.addEventListener("pagehide", clearCredentials);
window.addEventListener("pageshow", e => { if (e.persisted) location.reload(); });
form.addEventListener("input", touch);
function message(text, error = false) {
    status.className = error ? "error" : "";
    status.textContent = text;
    if (error) status.focus();
}
function line(parent, label, text) {
    const row = document.createElement("div");
    const heading = document.createElement("strong");
    heading.textContent = label;
    row.append(heading, document.createTextNode(" · " + text));
    parent.append(row);
}
function tree() {
    const preview = document.getElementById("setup-tree");
    preview.replaceChildren();
    for (const name of fields.environments.value.split(",").slice(0, 8).map(v => v.trim()).filter(Boolean)) {
        line(preview, fields.root.value + " / " + name, fields.pools.checked ? fields.prefix.value + "-" + name : "Selected pool");
    }
}
panels[2].addEventListener("input", tree);

let revision = "";
const effects = {
    create: "Save the verified service account and create one placement profile per environment.",
    replace: "Replace the saved username, password and certificate trust with those verified here. Existing profiles stay unchanged. Check their access before deploying.",
    keep: "Prepare vCenter only. Keep manager settings unchanged and share the service credentials securely."
};
function describeHandoff() {
    document.getElementById("setup-effect").textContent = effects[fields.handoff.value];
}
fields.handoff.addEventListener("change", describeHandoff);
function handoffOptions(state) {
    revision = state.revision;
    const saved = !!state.username;
    const current = document.getElementById("setup-current");
    current.textContent = saved ? "Saved account " + state.username + " · Profiles " + state.profiles.length : "No saved connection for this vCenter.";
    const select = fields.handoff;
    select.replaceChildren();
    if (state.dependencies.length) {
        current.textContent += " Settings are protected while these deployments depend on them — " + state.dependencies.join(", ") + ".";
    } else if (!saved && !state.profiles.length) {
        select.add(new Option("Create connection and profiles", "create"));
    } else if (!saved) {
        current.textContent += " Existing profiles prevent automatic creation.";
    }
    select.add(new Option(saved ? "Keep existing connection" : "Leave connection unsaved", "keep"));
    if (saved && !state.dependencies.length)
        select.add(new Option("Replace credentials with the service account", "replace"));
    describeHandoff();
}

function review({plan, permissions}) {
    const node = document.getElementById("setup-review");
    const {template, resume} = plan.request;
    node.replaceChildren();
    line(node, mode === "export" ? "Required local SSO account" : resume ? "Verify existing account" : "Create local SSO account", plan.principal);
    line(node, fields.endpoint.value, plan.labels.join(" · "));
    line(node, template.folder, plan.root ? "Reuse " + plan.root : "Create managed folder");
    for (const target of plan.targets) {
        const pool = template.createPools ? template.poolPrefix + "-" + target.name : plan.labels[3];
        line(node, target.name, (target.folder ? "Reuse " + target.folder : "Create folder") +
            " · " + (target.pool ? "Use " : "Create ") + pool + (target.pool ? " (" + target.pool + ")" : ""));
    }
    line(node, "Read-only visibility", "Managed root and " + plan.browse.join(", ") + " · no propagation");
    const details = document.createElement("details");
    const summary = document.createElement("summary");
    summary.textContent = "Role assignments and privilege IDs";
    details.append(summary);
    const scopes = { "TCM-VMs": "Environment folders and descendants", "TCM-Compute": "Target pools only",
        "TCM-Storage": "Selected datastore only", "TCM-Network": "Selected network only" };
    for (const [role, privileges] of Object.entries(permissions)) {
        line(details, (mode === "export" ? "Create or verify " : plan.newRoles.includes(role) ? "Create " : "Reuse ") + role, scopes[role] + " · " + privileges.join(", "));
    }
    node.append(details);
    if (mode !== "export") line(node, fields.handoff.selectedOptions[0].text, effects[fields.handoff.value]);
    document.getElementById("setup-principal").textContent = plan.principal;
}

// vSphere Client inventory routes. Unknown object types retain their selectable ID.
const inventoryRoutes = new Map([
    ["Datacenter", "datacenter"], ["ClusterComputeResource", "cluster"], ["HostSystem", "host"],
    ["Folder", "folder"], ["ResourcePool", "resourcepool"], ["Datastore", "datastore"],
    ["Network", "network"], ["DistributedVirtualPortgroup", "dvportgroup"],
    ["DistributedVirtualSwitch", "dvs"], ["VmwareDistributedVirtualSwitch", "dvs"], ["OpaqueNetwork", "opaquenetwork"]
]);

function inventoryLink(endpoint, instance, item, name) {
    const permission = item.kind === "Permission";
    if (!permission && item.kind !== "Pool" && item.kind !== "Folder" && item.kind !== "Inventory") return;
    const route = inventoryRoutes.get(item.id.split(":")[0]);
    if (!route || !/^[A-Za-z]+:[A-Za-z0-9_-]+$/.test(item.id) ||
        !/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(instance)) return;
    const url = new URL(endpoint);
    if (url.protocol !== "https:" || url.username || url.password) return;
    const tab = permission ? "permissions" : "summary";
    const link = document.createElement("a");
    link.href = url.origin + "/ui/app/" + route + ";nav=t/urn:vmomi:" + item.id + ":" + instance + "/" + tab;
    link.target = "_blank";
    link.rel = "noopener noreferrer";
    link.textContent = permission ? "Permissions ↗" : "Summary ↗";
    link.setAttribute("aria-label", "Open " + tab + " for " + name + " in vSphere (new tab)");
    return link;
}

function retainedInfrastructure(node, endpoint, instance, dc, plan) {
    const {layout, poolPath} = plan;
    const {parent, template} = layout.request;
    const [datacenter, compute, folder, pool, datastore, network] = layout.labels;
    const cluster = parent.compute.startsWith("ClusterComputeResource:");
    const group = document.createElement("section");
    group.className = "cleanup-group retained-infrastructure";
    const heading = document.createElement("h3");
    heading.textContent = "Existing infrastructure — retained";
    const note = document.createElement("p");
    note.textContent = "These objects stay in vCenter. Only the service account permissions listed below are revoked.";
    group.append(heading, note);

    function resource(label, name, id, location, description, path, linkId = id) {
        const row = document.createElement("div");
        const identity = document.createElement("div");
        const purpose = document.createElement("div");
        const context = document.createElement("small");
        const details = document.createElement("small");
        const title = document.createElement("strong");
        title.textContent = label;
        identity.append(title, document.createElement("br"), name);
        context.textContent = location;
        purpose.append(description, context);
        details.textContent = [path, id].filter(Boolean).join(" · ");
        identity.append(details);
        row.append(identity, purpose);
        const link = inventoryLink(endpoint, instance, {kind: "Inventory", id: linkId}, name);
        if (link) row.append(link);
        group.append(row);
    }

    resource("Datacenter", datacenter, dc, "All inventory views", "Groups the compute, storage and network inventory.");
    resource(cluster ? "Compute cluster" : "Standalone host", compute, parent.compute,
        "Hosts and Clusters", "Provides CPU and memory for virtual machines.");
    resource("Parent VM folder", layout.rootFolder ? datacenter + " (root)" : folder.split("/").at(-1), parent.folder,
        "VMs and Templates", layout.rootFolder
            ? "vSphere shows VM folders directly under the datacenter. The vm folder is implicit."
            : "Contains the managed folder and its environment folders.", folder, layout.rootFolder ? dc : parent.folder);
    resource("Parent resource pool", layout.rootPool ? compute + " (root)" : pool, parent.pool,
        "Hosts and Clusters", layout.rootPool
            ? "Resources is the implicit root pool. vSphere shows its children under the " + (cluster ? "cluster." : "host.")
            : template.createPools ? "Contains the environment pools." : "Shares CPU and memory across the environments.",
        poolPath, layout.rootPool ? parent.compute : parent.pool);
    resource("Datastore", datastore, parent.datastore, "Storage", "Stores VM files and virtual disks.");
    resource("Network", network, parent.network, "Networking", "Connects VM network adapters to the network.");
    node.append(group);
}

function reviewCleanup({cleanup: plan, endpoint, local, profiles}) {
    const node = document.getElementById("setup-review");
    const {layout, items} = plan;
    const [instance, dc] = layout.request.parent.datacenter.split("/");
    const {parent} = layout.request;
    const names = new Map([dc, parent.compute, parent.folder, parent.pool, parent.datastore, parent.network]
        .map((id, index) => [id, layout.labels[index]]));
    const deleting = new Set(items.filter(i => !i.keep && (i.kind === "Folder" || i.kind === "Pool")).map(i => i.id));
    for (const item of items) {
        if (item.inventoryPath) names.set(item.id, item.inventoryPath);
    }
    node.replaceChildren();
    line(node, endpoint, layout.principal);
    retainedInfrastructure(node, endpoint, instance, dc, plan);
    const note = document.createElement("p");
    note.textContent = "Check objects in a new vSphere tab using your own session. If your client opens the home page, use the object ID below to verify the target.";
    node.append(note);
    if (local) line(node, "Remove saved connection", "Profiles · " + (profiles.join(", ") || "None"));

    function section(title, rows, description) {
        if (!rows.length) return;
        const group = document.createElement("section");
        group.className = "cleanup-group";
        const heading = document.createElement("h3");
        heading.textContent = title + " (" + rows.length + ")";
        group.append(heading);
        if (description) {
            const help = document.createElement("p");
            help.textContent = description;
            group.append(help);
        }
        const permissions = rows.filter(item => item.kind === "Permission");
        if (permissions.length) {
            const table = document.createElement("table");
            table.className = "cleanup-access";
            table.setAttribute("aria-label", title);
            const header = table.createTHead().insertRow();
            const columns = ["Resource", "User/Group", "Role", "vSphere"];
            for (const column of columns) {
                const th = document.createElement("th");
                th.scope = "col";
                th.textContent = column;
                header.append(th);
            }
            const body = table.createTBody();
            for (const item of permissions) {
                const row = body.insertRow();
                const [resource, identity, role, target] = columns.map(column => {
                    const cell = row.insertCell();
                    cell.dataset.column = column;
                    return cell;
                });
                const name = names.get(item.id) ?? item.id;
                resource.textContent = name;
                const detail = document.createElement("small");
                detail.textContent = [name !== item.id ? item.id : "", item.origin, item.keep].filter(Boolean).join(" · ");
                resource.append(detail);
                const [user, domain] = item.principal.split("@");
                identity.textContent = domain ? domain.toUpperCase() + "\\" + user : item.principal;
                role.textContent = item.name === "ReadOnly" ? "Read-only" : item.name;
                const link = inventoryLink(endpoint, instance, item, name);
                if (link) target.append(link);
            }
            group.append(table);
        }
        for (const item of rows.filter(item => item.kind !== "Permission")) {
            const row = document.createElement("div");
            const label = document.createElement("div");
            const detail = document.createElement("small");
            const action = item.keep ? "Keep " : "Remove ";
            const name = names.get(item.id) ?? item.id;
            label.textContent = action + item.kind.toLowerCase() + " · ";
            if (item.inventoryPath) {
                const path = document.createElement("bdi");
                path.dir = "ltr";
                path.className = "cleanup-path";
                path.textContent = item.inventoryPath.slice(0, -item.name.length);
                const leaf = document.createElement("strong");
                leaf.textContent = item.name;
                path.append(leaf);
                label.append(path);
            } else label.append(item.name);
            const parent = item.inventoryPath ? (deleting.has(item.parent) ? "Parent also selected for deletion" : "Parent retained") : "";
            const showId = item.id !== item.name;
            detail.textContent = [showId ? item.id : "", parent, item.origin, item.keep].filter(Boolean).join(" · ");
            label.append(detail);
            row.append(label);
            const link = inventoryLink(endpoint, instance, item, name);
            if (link) row.append(link);
            group.append(row);
        }
        node.append(group);
    }
    section("Access to revoke", items.filter(i => !i.keep && i.kind === "Permission"),
        "Only the listed user loses these direct permissions. Other users and groups keep their access. The datacenter, cluster, hosts, datastore and network stay in place.");
    section("Resources to delete", items.filter(i => !i.keep && i.kind !== "Permission"));
    section("Resources and permissions to keep", items.filter(i => i.keep));
    document.getElementById("setup-principal").textContent = layout.principal;
}

async function send(step) {
    const body = new URLSearchParams({ step, __RequestVerificationToken: fields.__RequestVerificationToken.value });
    const keys = ["root", "prefix", "environments", "pools"];
    if (cleanup) {
        body.set("mode", "cleanup");
        keys.push("remove-access", "remove-folders", "remove-pools", "remove-roles", "remove-account", "exclusive");
    }
    if (step !== "template") keys.push("endpoint", "operator", "temporary", "ca", "datacenter", "compute", "pool", "folder", "datastore", "network", "account", "resume", "handoff");
    if (!cleanup) body.set("mode", mode);
    if (step === "export") keys.push("domain");
    if (step === "review" || step === "apply") body.set("revision", revision);
    if (step === "apply") {
        keys.push("service-password", "repeat", "confirmation");
        body.set("ticket", ticket);
    }
    for (const key of keys) {
        const input = fields[key];
        if (input.type !== "checkbox" || input.checked) body.set(key, input.value);
    }
    const response = await fetch(form.action, { method: "POST", mode: "same-origin", redirect: "error", body });
    if (response.status === 429) throw new Error("Wait a minute before retrying.");
    if (!response.ok) throw new Error("Check your administrator session and reload the page.");
    const result = await response.json();
    if (result.error) throw new Error(result.error + (result.changes?.length ? " Completed steps: " + result.changes.join(" · ") : ""));
    return result;
}
function fill(key, items) {
    const select = fields[key];
    const previous = select.value;
    select.replaceChildren(new Option(items.length ? "Select…" : "No resources available", ""));
    for (const item of items) select.add(new Option(item.name + " · " + item.id, item.id));
    select.value = items.length === 1 ? items[0].id : items.some(x => x.id === previous) ? previous : "";
}
function resetChildren(dc) {
    if (dc) for (const key of ["compute", "folder"]) fill(key, []);
    for (const key of ["pool", "network", "datastore"]) fill(key, []);
}
async function inventory() {
    const notice = document.getElementById("setup-suggested");
    if (cleanup) notice.hidden = true;
    let prefilled = false;
    for (let attempt = 0; attempt < 3; attempt++) {
        const dc = fields.datacenter.value, compute = fields.compute.value;
        const {inventory: data, state, suggested} = await send("inventory");
        handoffOptions(state);
        if (!data.datacenters.length) throw new Error("No datacenters visible. Check inventory permissions.");
        fill("datacenter", data.datacenters);
        fill("compute", data.computes);
        fill("folder", data.folders);
        fill("pool", data.pools);
        fill("network", data.networks);
        fill("datastore", data.datastores);
        if (cleanup) {
            const account = state.username?.split("\\").pop().split("@")[0];
            if (page === 0 && account?.startsWith("svc-")) fields.account.value = account;

            for (const [key, id] of Object.entries(suggested ?? {})) {
                if (!id || fields[key].value) continue;
                fields[key].value = id;
                prefilled = true;
            }
            const owner = data.computes.find(c => c.id === suggested?.compute);
            const mismatch = owner && fields.compute.value && fields.compute.value !== owner.id;
            notice.hidden = !mismatch && !prefilled;
            notice.className = mismatch ? "warning" : "";
            notice.textContent = mismatch
                ? "The detected layout points to " + owner.name + " · " + owner.id + ". Verify the compute resource before continuing."
                : "Placement suggested from vCenter inventory and available setup history. Verify the selections before continuing.";
        }
        if (dc === fields.datacenter.value && compute === fields.compute.value) break;
    }
    if (page === 0) show(1);
}
async function run(label, task, applying = false) {
    if (busy) return;
    busy = inputs.disabled = next.disabled = back.disabled = true;
    clearTimeout(timer);
    message(label);
    const spinner = document.createElement("span");
    spinner.className = "work-spinner";
    spinner.setAttribute("aria-hidden", "true");
    status.prepend(spinner);
    try {
        await task();
        if (status.textContent === label) message("");
    } catch (e) {
        if (applying) show(0);
        message(e.message + (applying ? " Check the audit log and vCenter before retrying." : ""), true);
    } finally {
        spinner.remove();
        if (applying) clearCredentials();
        else if (!form.hidden) touch();
        busy = inputs.disabled = next.disabled = back.disabled = false;
        if (!form.hidden && !status.textContent) panels[page].querySelector("h2").focus();
    }
}
for (const key of ["datacenter", "compute"]) {
    fields[key].addEventListener("change", () => {
        resetChildren(key === "datacenter");
        run("Reading inventory…", inventory);
    });
}
document.getElementById("setup-template").addEventListener("click", () => run("Saving…", async () => {
    await send("template");
    message("Default layout saved.");
}));
back.addEventListener("click", () => {
    ticket = "";
    for (const key of ["service-password", "repeat", "confirmation"]) fields[key].value = "";
    show(page - 1);
});
form.addEventListener("submit", event => {
    event.preventDefault();
    if (busy || next.hidden) return;
    for (const input of panels[page].querySelectorAll("input, select, textarea")) if (!input.reportValidity()) return;
    if (page === 0) {
        if (mode === "verify" && !/^svc-[a-z0-9][a-z0-9_-]{1,43}@[^@\\\s]+$/i.test(fields.operator.value.trim()))
            return message("Use the dedicated account in svc-name@domain format.", true);
        fill("datacenter", []);
        resetChildren(true);
        return run("Reading inventory…", inventory);
    }
    if (page === 1) {
        if (mode === "verify") fields.account.value = fields.operator.value.trim().split("@")[0].toLowerCase();
        return show(2);
    }
    if (page === 2 && mode === "verify") return run("Checking service account access…", async () => {
        const result = await send("verify");
        if (!result.verified) throw new Error("Could not confirm service account access.");
        complete(result);
        clearCredentials();
    });
    if (page === 2) return run(mode === "export" ? "Preparing scripts…" : "Checking account, roles and target locations…", async () => {
        const result = await send(mode === "export" ? "export" : "review");
        ticket = result.ticket;
        if (cleanup) reviewCleanup(result); else review(result);
        reviewScripts(result);
        show(3);
    });
    if (!ticket || mode === "export" || mode === "verify") return;
    if (fields["service-password"].value !== fields.repeat.value) return message("Service passwords must match.", true);
    if (fields.confirmation.value !== document.getElementById("setup-principal").textContent)
        return message("Enter the complete account name, including the domain.", true);
    run(cleanup ? "Rechecking inventory and removing reviewed resources. Keep this page open…" : "Applying and verifying setup. Keep this page open…", async () => {
        complete(await send("apply"));
    }, true);
});

function complete(result) {
    const done = document.getElementById("setup-complete");
    const info = done.querySelector("div");
    if (cleanup) {
        for (const item of result.removed) line(info, "Removed", item);
    } else {
        if (result.verified) {
            line(info, result.principal, "Required access verified. This check cannot rule out additional privileges. Save the connection separately in vCenter settings.");
        } else line(info, result.principal, {
            create: "Limited connection and profiles saved.",
            replace: "Credentials and certificate trust updated. Existing profiles retained.",
            keep: "Manager settings unchanged. Share the service credentials securely."
        }[result.handoff]);
        for (const profile of result.profiles) line(info, profile.name, profile.placement.folder + " · " + profile.placement.pool);
    }
    form.hidden = true;
    document.querySelector(".setup-progress").hidden = true;
    if (cleanup) document.getElementById("cleanup-warning").hidden = true;
    done.hidden = false;
    done.querySelector("h2").focus();
}
next.disabled = false;
