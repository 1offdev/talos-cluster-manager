const settings = document.getElementById("directory-settings");
if (settings) {
    const { kind, secret, confirmed } = settings.elements;
    function showFields() {
        for (const group of settings.querySelectorAll("[data-kind]")) {
            group.hidden = !group.dataset.kind.split(" ").includes(kind.value);
            for (const field of group.querySelectorAll("input, select")) {
                field.disabled = group.hidden;
                field.required = !group.hidden;
            }
        }
        secret.labels[0].textContent = kind.value === "scim" ? "Bearer token" : "Directory client secret";
    }
    kind.addEventListener("change", () => {
        secret.value = "";
        confirmed.checked = false;
        settings.elements.client.value = "";
        settings.elements.endpoint.value = "";
        settings.elements.mapping.value = "";
        showFields();
    });
    showFields();
}

const search = document.getElementById("directory-search");
if (search) {
    const panel = document.getElementById("discover");
    const status = search.querySelector("[role=status]");
    const list = search.querySelector("ul");
    const button = search.querySelector("button");
    const { field, term } = search.elements;
    const username = document.getElementById("username");
    const subject = document.getElementById("member-subject");
    if (location.hash === "#discover") {
        panel.open = true;
        term.focus();
    }
    button.disabled = false;

    function select(user) {
        subject.value = user.subject;
        subject.form.elements["directory-revision"].value = search.elements.revision.value;
        if (search.dataset.new === "yes") {
            const suggestion = user.username.split("@")[0].toLowerCase();
            username.value = /^[a-z0-9][a-z0-9._-]{0,47}$/.test(suggestion) && suggestion !== "admin" ? suggestion : "";
            const mode = document.getElementById("sso-only");
            if (!document.getElementById("member-password").value && !document.getElementById("member-confirm").value) {
                mode.checked = true;
                mode.dispatchEvent(new Event("change"));
            }
        }
        list.replaceChildren();
        status.textContent = "Selected " + user.username + ". Review and save the account to apply this link.";
        (username.readOnly ? subject : username).focus();
    }
    function result(user) {
        const row = document.createElement("li");
        const info = document.createElement("div");
        const title = document.createElement("strong");
        title.textContent = [user.username, user.name].filter(Boolean).join(" · ");
        info.append(title);
        for (const value of [user.email, user.subject]) {
            if (!value) continue;
            const line = document.createElement("p");
            line.textContent = value;
            info.append(line);
        }
        const action = document.createElement("button");
        action.type = "button";
        action.textContent = user.reason || "Select";
        action.disabled = Boolean(user.reason);
        action.setAttribute("aria-label", action.textContent + " " + user.username);
        action.addEventListener("click", () => select(user));
        row.append(info, action);
        return row;
    }
    for (const control of [field, term]) {
        control.addEventListener("input", () => {
            list.replaceChildren();
            status.textContent = "";
        });
    }
    search.addEventListener("submit", async event => {
        event.preventDefault();
        if (button.disabled) return;
        const body = new FormData(search);
        button.disabled = field.disabled = term.disabled = true;
        list.replaceChildren();
        status.textContent = "Searching…";
        try {
            const response = await fetch(search.action, { method: "POST", body, mode: "same-origin", redirect: "error" });
            if (!response.ok) {
                status.textContent = response.status === 429 ? "Too many searches. Wait a minute." :
                    response.status === 400 ? "Enter at least two characters without wildcards." : "Reload the page and check directory settings.";
                return;
            }
            const data = await response.json();
            if (data.error) {
                status.textContent = data.error;
                return;
            }
            status.textContent = data.more ? "Showing the first 20 matches. Refine your search." :
                data.users.length ? "Matches found: " + data.users.length : "No matches. Try a different field or spelling.";
            list.replaceChildren(...data.users.map(result));
        } catch {
            status.textContent = "Search failed. Check your session and try again.";
        } finally {
            button.disabled = field.disabled = term.disabled = false;
        }
    });
}
