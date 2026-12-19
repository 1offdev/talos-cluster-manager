// Send large files directly over HTTP, outside the Blazor circuit.
document.addEventListener("submit", event => {
    const form = event.target;
    if (!form.matches("form[data-ova-size], form[data-artifact-size]")) return;
    event.preventDefault();
    const button = form.querySelector("button");
    const input = form.querySelector("input[type=file]");
    const output = form.querySelector("output");
    const file = input.files[0];
    if (button.disabled || !file) return;
    const artifact = form.hasAttribute("data-artifact-size");
    if (artifact && (!file.size || file.size > Number(form.dataset.artifactSize))) {
        output.value = "Choose a nonempty file within the size limit.";
        return;
    }
    if (!artifact && file.size !== Number(form.dataset.ovaSize)) {
        output.value = "File size mismatch. Use the matching OVA link above.";
        return;
    }
    const request = new XMLHttpRequest();
    request.open("POST", form.action);
    request.setRequestHeader("RequestVerificationToken", form.elements.__RequestVerificationToken.value);
    request.setRequestHeader("Content-Type", "application/octet-stream");
    request.responseType = "json";
    request.timeout = 15 * 60 * 1000;
    input.disabled = button.disabled = true;
    output.value = "Uploading…";
    request.upload.onprogress = e => {
        output.value = e.loaded === file.size ? "Verifying SHA-256…" :
            "Uploading… " + Math.floor(100 * e.loaded / file.size) + "%";
    };
    request.onloadend = () => {
        input.disabled = button.disabled = false;
        const messages = {
            204: artifact ? "SHA-256 verified. File cached." : "SHA-256 verified. Image cached. Resume the paused operation when ready.",
            400: artifact ? "Invalid upload. Reload and select the approved file." : "File size mismatch. Use the matching OVA link above.",
            401: "Session expired. Sign in again.",
            403: "Administrator session required. Reload and sign in again.",
            409: artifact ? "Cache busy. Try again after the current operation." : "The deployment changed. Refresh deployment details.",
            413: "Upload too large for this server. Check the reverse proxy upload limit.",
            422: request.response?.error,
            429: "Upload busy or rate limited. Try again in a minute."
        };
        output.value = messages[request.status] || "Upload unconfirmed. Check your session, network and proxy limits.";
    };
    request.send(file);
});
