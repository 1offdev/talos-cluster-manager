// Password-manager extensions can return a credential with a missing or
// incomplete toJSON(). Encode the original WebAuthn bytes for Identity.
function encodeBuffer(value) {
    if (!value || typeof value.byteLength !== 'number')
        throw new Error('The passkey provider returned an incomplete response. Update the extension or try the browser’s built-in provider.');
    const bytes = ArrayBuffer.isView(value)
        ? new Uint8Array(value.buffer, value.byteOffset, value.byteLength)
        : new Uint8Array(value);
    let binary = '';
    for (const byte of bytes) binary += String.fromCharCode(byte);
    return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
}

function serializeCredential(credential, register) {
    const r = credential.response;
    const response = { clientDataJSON: encodeBuffer(r.clientDataJSON) };
    if (register) {
        response.attestationObject = encodeBuffer(r.attestationObject);
        response.transports = r.getTransports?.() ?? [];
    } else {
        response.authenticatorData = encodeBuffer(r.authenticatorData);
        response.signature = encodeBuffer(r.signature);
        response.userHandle = r.userHandle == null ? null : encodeBuffer(r.userHandle);
    }
    return JSON.stringify({
        id: encodeBuffer(credential.rawId),
        type: credential.type,
        clientExtensionResults: credential.getClientExtensionResults?.() ?? {},
        response
    });
}

async function post(path, fields) {
    const response = await fetch('/passkeys/' + path, {
        method: 'POST',
        body: new URLSearchParams(fields),
        mode: 'same-origin',
        // WebKit otherwise inherits no-referrer and sends Origin: null on POST.
        referrerPolicy: 'same-origin',
        redirect: 'error'
    });
    const id = response.headers.get('X-Request-ID');
    const reference = /^[0-9a-f]{16}$/.test(id) ? ' Reference ' + id + '.' : '';
    if (response.status === 409) throw new Error((await response.text()) + reference);
    if (response.status === 429) throw new Error('Too many attempts. Wait a minute and try again.' + reference);
    if (response.status === 400) {
        const messages = {
            origin: 'The browser did not send the expected origin. Open the manager directly and check your browser privacy settings.',
            csrf: 'This page has an outdated security token. Reload it and try again.',
            challenge: 'The passkey request expired or was replaced. Retry in one tab within two minutes.',
            credential: 'Passkey verification failed. Try again or sign in with your password.'
        };
        throw new Error((messages[response.headers.get('Passkey-Error')] || 'Invalid passkey request. Reload the page and try again.') + reference);
    }
    if (!response.ok) throw new Error('Passkey request failed (HTTP ' + response.status + '). Check the manager and try again.' + reference);
    return response;
}

async function ceremony(action, fields) {
    if (action === 'remove') {
        await post('remove', fields);
        return;
    }
    const options = await (await post(action + '/options', fields)).json();
    fields.delete('password');
    const credential = action === 'register'
        ? await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) })
        : await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });
    await post(action + '/verify', {
        __RequestVerificationToken: fields.get('__RequestVerificationToken'),
        credential: serializeCredential(credential, action === 'register')
    });
}

for (const form of document.querySelectorAll('form[data-passkey]')) {
    const action = form.dataset.passkey;
    const submit = form.querySelector('button[type=submit]');
    const status = form.querySelector('[role=status]');
    if (action !== 'remove' && (!isSecureContext || !window.PublicKeyCredential?.parseCreationOptionsFromJSON ||
        !PublicKeyCredential.parseRequestOptionsFromJSON)) {
        status.textContent = 'Use a current browser with passkey support, or sign in with your password.';
        continue;
    }
    submit.disabled = false;
    status.hidden = true;
    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (submit.disabled) return;
        submit.disabled = true;
        status.hidden = false;
        status.textContent = action === 'remove' ? 'Removing passkey…' : 'Waiting for verification…';
        const fields = new FormData(form);
        if (form.elements.password) form.elements.password.value = '';
        try {
            await ceremony(action, fields);
            location.assign(action === 'login' ? '/' : location.pathname);
        } catch (error) {
            status.textContent = error.constructor === Error
                ? error.message
                : 'The passkey operation did not finish. Try again or use your local password.';
            submit.disabled = false;
        }
    });
}
