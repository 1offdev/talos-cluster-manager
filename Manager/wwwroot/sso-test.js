// Keep the credential form intact. Only the issuer, public CA and antiforgery token
// go to the manager's test endpoint.
const button = document.getElementById('sso-test');
const status = document.getElementById('sso-result');
const link = document.getElementById('sso-log');
const fields = button.form.elements;
const hint = status.textContent;

function reset() {
    status.textContent = hint;
    status.className = '';
    link.hidden = true;
}

button.disabled = false;
fields.issuer.addEventListener('input', reset);
fields.ca.addEventListener('input', reset);
button.addEventListener('click', async () => {
    if (button.disabled || !fields.issuer.reportValidity()) return;
    reset();
    const issuer = fields.issuer.value;
    const ca = fields.ca.value;
    button.disabled = true;
    status.textContent = 'Checking discovery and signing keys…';
    try {
        const response = await fetch('/security/sso/test', {
            method: 'POST', mode: 'same-origin', referrerPolicy: 'same-origin', redirect: 'error',
            body: new URLSearchParams({ issuer, ca, __RequestVerificationToken: fields.__RequestVerificationToken.value })
        });
        if (response.status === 429) {
            status.textContent = 'Too many attempts. Wait a minute and try again.';
            return;
        }
        if (!response.ok) throw new Error();
        const result = await response.json();
        status.textContent = result.message;
        status.className = result.ok ? 'success' : 'error';
        if (/^[0-9a-f]{16}$/.test(result.reference)) {
            link.href = '/logs?ref=' + result.reference;
            link.hidden = false;
        }
    } catch {
        status.textContent = 'Could not run the test. Check your session and reload Single sign-on.';
        status.className = 'error';
    } finally {
        if (issuer !== fields.issuer.value || ca !== fields.ca.value) reset();
        button.disabled = false;
    }
});
