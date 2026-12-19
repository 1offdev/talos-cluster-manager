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

function show(index) {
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
    line(node, resume ? "Verify existing account" : "Create local SSO account", plan.principal);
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
        line(details, (plan.newRoles.includes(role) ? "Create " : "Reuse ") + role, scopes[role] + " · " + privileges.join(", "));
    }
    node.append(details);
    line(node, fields.handoff.selectedOptions[0].text, effects[fields.handoff.value]);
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
        else touch();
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
    if (busy) return;
    for (const input of panels[page].querySelectorAll("input, select, textarea")) if (!input.reportValidity()) return;
    if (page === 0) {
        fill("datacenter", []);
        resetChildren(true);
        return run("Reading inventory…", inventory);
    }
    if (page === 1) return show(2);
    if (page === 2) return run("Checking account, roles and target locations…", async () => {
        const result = await send("review");
        ticket = result.ticket;
        if (cleanup) reviewCleanup(result); else review(result);
        show(3);
    });
    if (fields["service-password"].value !== fields.repeat.value) return message("Service passwords must match.", true);
    if (fields.confirmation.value !== document.getElementById("setup-principal").textContent)
        return message("Enter the complete account name, including the domain.", true);
    run(cleanup ? "Rechecking inventory and removing reviewed resources. Keep this page open…" : "Applying and verifying setup. Keep this page open…", async () => {
        const result = await send("apply");
        const done = document.getElementById("setup-complete");
        const info = done.querySelector("div");
        if (cleanup) {
            for (const item of result.removed) line(info, "Removed", item);
        } else {
            line(info, result.principal, {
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
    }, true);
});
next.disabled = false;
