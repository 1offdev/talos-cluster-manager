const mode = document.getElementById("sso-only");
if (mode) {
    const local = document.getElementById("local-credentials");
    const subject = document.getElementById("member-subject");
    function update() {
        local.hidden = mode.checked;
        for (const field of local.querySelectorAll("input")) {
            field.disabled = mode.checked;
            if (mode.checked && field.type === "password") field.value = "";
        }
        if (subject) subject.required = mode.checked;
    }
    mode.addEventListener("change", update);
    update();
}
