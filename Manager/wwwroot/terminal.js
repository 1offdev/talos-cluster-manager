const root = document.querySelector('.terminal');
const grid = root.querySelector('.term-grid');
const add = root.querySelector('#add-terminal');
const expand = root.querySelector('#expand-terminal');
const layouts = [...root.querySelectorAll('[data-mode]')];
const examples = [...root.querySelectorAll('#term-examples option')].map(o => o.value);
const sessions = [];
let visible = [], active, serial = 0;
let mode = 'tabs';

function render() {
    grid.dataset.mode = mode;
    for (const button of layouts) button.setAttribute('aria-pressed', button.dataset.mode === mode);
    for (const s of sessions) {
        s.pane.hidden = !visible.includes(s);
        s.pane.style.order = visible.indexOf(s);
        s.pane.classList.toggle('active', s === active);
        s.tab.setAttribute('aria-pressed', s === active);
        s.tab.title = (s.request ? 'Running · ' : '') + s.target.selectedOptions[0].text;
        s.tab.classList.toggle('running', !!s.request);
        s.tab.textContent = s.number + ' · ' + s.target.selectedOptions[0].text;
        s.button('close').disabled = sessions.length === 1;
    }
    add.disabled = sessions.length >= 8;
}
function activate(s, focus = true) {
    if (!visible.includes(s)) visible[visible.indexOf(active)] = s;
    active = s;
    render();
    s.tab.scrollIntoView({block:"nearest",inline:"nearest"});
    if (focus) s.input.focus();
}
function layout(next) {
    mode = next;
    const count = {tabs:1, columns:2, rows:2, quad:4}[mode];
    while (sessions.length < count) create();
    visible = [...new Set([active, ...visible, ...sessions])].slice(0, count);
    activate(active);
}
function create() {
    const pane = document.querySelector('#term-pane').content.firstElementChild.cloneNode(true);
    const tab = document.createElement('button');
    tab.type = 'button';
    add.before(tab);
    grid.append(pane);
    const target = pane.querySelector('select');
    const requested = target.dataset.cluster;
    const selected = requested === undefined ? (target.options.length === 2 ? target.options[1].value : '0')
        : [...target.options].find(o => o.dataset.flux && o.value === requested)?.value ?? '0';
    target.value = active?.target.value ?? selected;
    const input = pane.querySelector('input');
    const output = pane.querySelector('.term-output');
    const status = pane.querySelector('.term-status');
    const button = name => pane.querySelector('[data-action="' + name + '"]');
    const s = {number: ++serial, pane, tab, input, output, target, button};
    sessions.push(s);
    pane.setAttribute('aria-label', 'Terminal ' + s.number);
    const history = [];
    let cursor = 0, draft = '', size = 0, frame = 0, pending = '';
    function message(text, error = false) {
        status.textContent = text;
        status.classList.toggle('term-error', error);
    }
    function print(text, kind = '') {
        const follow = output.scrollHeight - output.scrollTop - output.clientHeight < 24;
        const span = document.createElement('span');
        span.className = kind;
        span.textContent = text;
        output.append(span);
        size += text.length;
        while (size > 1048576 || output.childElementCount > 1800) {
            size -= output.firstChild.textContent.length;
            output.firstChild.remove();
        }
        if (follow) output.scrollTop = output.scrollHeight;
    }
    function flush() {
        cancelAnimationFrame(frame);
        frame = 0;
        if (pending) print(pending.replace(/[\x00-\x08\x0b-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]/g, ''));
        pending = '';
    }
    function clear() {
        output.replaceChildren();
        pending = '';
        size = 0;
        input.focus();
    }
    function commands() {
        const option = target.selectedOptions[0];
        return examples.filter(line => {
            if (line.startsWith('flux ')) return option.dataset.flux === 'yes';
            if (line.startsWith('argocd ')) return option.dataset.argo === 'yes';
            if (line.includes('help') || line.includes('version --client') ||
                ['helm version','govc version','litestream version'].includes(line)) return true;
            return line.startsWith('govc ') ? target.value !== '0' : Number(target.value) > 0;
        });
    }
    function help() {
        const start = output.lastChild?.getBoundingClientRect().bottom - output.getBoundingClientRect().top + output.scrollTop || 0;
        print('Select a cluster for Kubernetes, Helm, Talos and its vCenter. Select a vCenter for inventory alone.\n' +
            'GitOps clients download on first use for installed controllers. Talos queries all active nodes, etcd queries control planes.\n' +
            'Use -n NAME or -A for namespaces, -o wide for details and -w to watch kubectl get results.\n' +
            'Use govc ls or govc vm.info with an absolute inventory path without spaces.\n' +
            'Only approved read commands run. No pipes, secrets or host shell.\n\n', 'term-intro');
        print([...commands(), 'help', 'clear', 'history'].join('\n') + '\n');
        output.scrollTop = start;
        input.focus();
    }
    async function stream(line, signal) {
        const response = await fetch('/terminal/run', {
            method:'POST', signal, redirect:'manual',
            body:new URLSearchParams({
                line, cluster:Number(target.value) || 0, center:target.value.startsWith('https://') ? target.value : '',
                __RequestVerificationToken:document.querySelector('#term-token input').value
            })
        });
        if (response.status === 400) return 'Unsupported command. Type help for read-only commands.';
        if (response.status === 429) return 'Command limit reached. Stop a watch or wait a minute.';
        if (!response.ok || !response.headers.get('content-type')?.startsWith('application/x-ndjson'))
            return 'Access unavailable. Reload and sign in again.';
        const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
        let tail = '';
        for (;;) {
            const {done, value} = await reader.read();
            if (done) return 'Stream ended unexpectedly. Check the connection.';
            const records = (tail + value).split('\n');
            tail = records.pop();
            for (const record of records) {
                const item = JSON.parse(record);
                if (item.done) return item.error;
                pending += item.text;
                if (pending.length > 65536) flush();
                else if (!frame) frame = requestAnimationFrame(flush);
            }
        }
    }
    async function run() {
        if (s.request) { s.request.abort(); return; }
        const line = input.value.trim();
        input.value = '';
        input.focus();
        if (!line) return;
        if (history.at(-1) !== line) history.push(line);
        if (history.length > 100) history.shift();
        cursor = history.length;
        draft = '';
        output.scrollTop = output.scrollHeight;
        print(target.selectedOptions[0].text + ' > ' + line + '\n', 'prompt');
        if (line === 'clear') return clear();
        if (line === 'help') return help();
        if (line === 'history') return print(history.join('\n') + '\n');
        s.request = new AbortController();
        input.readOnly = target.disabled = true;
        button('run').textContent = 'Stop';
        message(/^(flux|argocd) /.test(line) ? 'Verifying GitOps client and running…' : 'Running…');
        render();
        const started = performance.now();
        let error;
        try { error = await stream(line, s.request.signal); }
        catch { error = s.request.signal.aborted ? 'Stopped' : 'Connection interrupted. Check the manager and proxy.'; }
        finally {
            flush();
            if (!output.lastChild?.textContent.endsWith('\n')) print('\n');
            if (error) print(error + '\n', 'term-error');
            message((error ? 'Ended' : 'Done') + ' · ' + Math.round(performance.now() - started) + ' ms', !!error);
            s.request = null;
            input.readOnly = target.disabled = false;
            button('run').textContent = 'Run';
            render();
        }
    }
    function paste(text) {
        if (s.request) return;
        input.focus();
        const line = text.trimEnd();
        if (/[\r\n\x00-\x08\x0b-\x1f\x7f]/.test(line) ||
            input.value.length + line.length - (input.selectionEnd - input.selectionStart) > 512)
            return message('Paste one command up to 512 characters.', true);
        input.setRangeText(line.replaceAll('\t', ' '), input.selectionStart, input.selectionEnd, 'end');
    }
    input.onpaste = e => { e.preventDefault(); paste(e.clipboardData.getData('text/plain')); };
    button('paste').onclick = async () => {
        try { paste(await navigator.clipboard.readText()); }
        catch { input.focus(); message('Use Ctrl+V or ⌘V to paste.', true); }
    };
    button('copy').onmousedown = e => e.preventDefault();
    button('copy').onclick = async () => {
        const sel = getSelection();
        const text = output.contains(sel.anchorNode) && !sel.isCollapsed ? sel.toString() : output.textContent;
        try { await navigator.clipboard.writeText(text); message('Copied'); }
        catch { sel.selectAllChildren(output); message('Use Ctrl+C or ⌘C to copy.'); }
    };
    input.onkeydown = e => {
        if (e.isComposing) return;
        if (e.key === 'Enter') { e.preventDefault(); if (!e.repeat && !s.request) run(); }
        if (s.request) return;
        if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
            e.preventDefault();
            if (cursor === history.length) draft = input.value;
            cursor = Math.max(0, Math.min(history.length, cursor + (e.key === 'ArrowUp' ? -1 : 1)));
            input.value = history[cursor] ?? draft;
            input.setSelectionRange(input.value.length, input.value.length);
        }
        if (e.key === 'Tab' && !e.shiftKey && input.value) {
            const options = commands().filter(c => c.startsWith(input.value));
            if (!options.length || options.includes(input.value)) return;
            let prefix = options[0];
            while (!options.every(c => c.startsWith(prefix))) prefix = prefix.slice(0, -1);
            if (prefix === input.value) { print(options.join('\n') + '\n'); return; }
            e.preventDefault();
            input.value = prefix;
        }
    };
    pane.onkeydown = e => {
        if (!e.ctrlKey || e.metaKey) return;
        if (e.shiftKey && ['C','V'].includes(e.key)) {
            e.preventDefault();
            button(e.key === 'C' ? 'copy' : 'paste').click();
            return;
        }
        if (e.key === 'c' && getSelection().isCollapsed && input.selectionStart === input.selectionEnd) {
            if (s.request) s.request.abort();
            else input.value = '';
        }
        if (e.key === 'l') { e.preventDefault(); clear(); }
    };
    pane.addEventListener('focusin', () => { if (active !== s) activate(s, false); });
    output.onclick = () => { if (getSelection().isCollapsed) input.focus(); };
    tab.onclick = () => activate(s);
    target.onchange = () => { render(); message('Target changed'); input.focus(); };
    button('clear').onclick = clear;
    button('run').onclick = run;
    button('help').onclick = help;
    button('close').onclick = () => {
        if (sessions.length === 1 || (s.request && !confirm('Stop this command and close its terminal?'))) return;
        s.request?.abort();
        sessions.splice(sessions.indexOf(s), 1);
        visible = visible.filter(v => v !== s);
        pane.remove();
        tab.remove();
        active = visible[0] ?? sessions[0];
        layout(sessions.length === 1 ? 'tabs' : mode === 'quad' && sessions.length < 4 ? 'columns' : mode);
    };
    if (requested !== undefined && selected === '0')
        print('Requested cluster unavailable. Select a completed cluster above.\n', 'term-error');
    print('Type help for available commands. Paste one line, then press Enter.\n', 'term-intro');
    return s;
}
layouts.forEach(button => button.onclick = () => layout(button.dataset.mode));
add.onclick = () => activate(create());
function preference(id, className, update) {
    const button = root.querySelector(id);
    const key = 'talos.terminal.' + className;
    function apply(enabled) {
        root.classList.toggle(className, enabled);
        update(button, enabled);
    }
    let saved = false;
    try { saved = localStorage.getItem(key) === 'true'; } catch { /* Session only. */ }
    apply(saved);
    button.onclick = () => {
        const enabled = !root.classList.contains(className);
        const following = visible.filter(s => s.output.scrollHeight - s.output.scrollTop - s.output.clientHeight < 24);
        apply(enabled);
        for (const s of following) s.output.scrollTop = s.output.scrollHeight;
        try { localStorage.setItem(key, String(enabled)); } catch { /* Session only. */ }
    };
}
preference('#wrap-terminal', 'wrap-lines', (button, enabled) => button.setAttribute('aria-pressed', enabled));
preference('#terminal-sidebar', 'sidebar-hidden', (button, hidden) => {
    button.setAttribute('aria-expanded', !hidden);
    button.textContent = hidden ? 'Show sidebar' : 'Hide sidebar';
});
expand.onclick = () => {
    const full = root.classList.toggle('expanded');
    expand.textContent = full ? 'Restore' : 'Expand';
    expand.setAttribute('aria-pressed', full);
    active.input.focus();
};
document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && root.classList.contains('expanded')) expand.click();
    if (e.altKey && /^[1-8]$/.test(e.key) && sessions[e.key - 1]) {
        e.preventDefault();
        activate(sessions[e.key - 1]);
    }
});
window.addEventListener('resize', () => active.tab.scrollIntoView({block:'nearest',inline:'nearest'}));
window.addEventListener('pagehide', () => sessions.forEach(s => s.request?.abort()));
active = create();
layout('tabs');
