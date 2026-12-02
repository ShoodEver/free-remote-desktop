// Technician viewer: receives the user's screen (WebRTC video) and sends
// mouse/keyboard over a WebRTC data channel named "input".
//
// Input messages (JSON), x/y are 0..1 relative to the remote screen:
//   { t: 'mm', x, y }            mouse move
//   { t: 'md', b, x, y }         mouse down  (b: 0 left, 1 middle, 2 right)
//   { t: 'mu', b, x, y }         mouse up
//   { t: 'wh', dx, dy }          wheel
//   { t: 'kd', code, key }       key down    (code = KeyboardEvent.code)
//   { t: 'ku', code, key }       key up
//   { t: 'cad' }                 Ctrl+Alt+Del (agent in full control mode only)
//   { t: 'keys', codes: [...] }  shortcut from the commands panel (pressed in order, released in reverse)
// From the agent on the same channel:
//   { t: 'cur', c }              remote cursor shape as a CSS cursor name (resize arrows, text, hand, ...)
//
// Clipboard: second data channel "clipboard", both ways, text and images (PNG), base64 in chunks:
//   { t: 'clip', id, k: 'text'|'image', i, n, d }
// Your PC -> remote: read when the mouse enters the screen / the page gets focus / on click (if changed).
// Remote -> your PC: written to your clipboard right away (or when this page gets focus again).
//
// Files: third data channel "files" (JSON control + binary chunks), see Agent.Windows\FileTransfer.cs.
// Your PC -> remote: drop files on the screen -> they land on the remote clipboard -> Paste there.
// Remote -> your PC: files copied on the remote PC are offered in the panel -> Download (browser downloads).

(function () {
    const viewer = document.getElementById('viewer');
    const code = viewer.dataset.code;
    const iceServers = JSON.parse(document.getElementById('iceServers').textContent);
    const video = document.getElementById('remoteVideo');
    const stage = document.getElementById('stage');
    const statusEl = document.getElementById('viewerStatus');
    const screenArea = document.getElementById('screenArea');
    const tools = document.getElementById('tools');
    const toolsToggle = document.getElementById('toolsToggle');
    const clipNote = document.getElementById('clipNote');
    const offerBox = document.getElementById('offerBox');
    const offerText = document.getElementById('offerText');
    const progressBox = document.getElementById('progressBox');
    const progressText = document.getElementById('progressText');
    const progressBar = document.getElementById('progressBar');

    const connection = new signalR.HubConnectionBuilder()
        .withUrl('/hub/support')
        .withAutomaticReconnect()
        .build();

    let pc = null;
    let channel = null;
    let clipChannel = null;
    let filesChannel = null;
    let pendingIce = [];
    let finished = false;

    function setStatus(text) {
        statusEl.textContent = text;
    }

    function closePeer() {
        if (channel) { channel.close(); channel = null; }
        if (clipChannel) { clipChannel.close(); clipChannel = null; }
        if (filesChannel) { filesChannel.close(); filesChannel = null; }
        resetFiles();
        if (pc) { pc.close(); pc = null; }
        video.srcObject = null;
    }

    function finish(text) {
        finished = true;
        setStatus(text);
        closePeer();
    }

    // ---------- Signaling ----------

    connection.on('Signal', (type, data) => onSignal(type, data).catch(err => setStatus('Error: ' + err)));
    connection.on('AgentLeft', () => finish('User disconnected.'));
    connection.on('SessionEnded', () => finish('Session ended.'));
    connection.on('ViewerReplaced', () => { finish('Opened in another tab.'); connection.stop(); });
    connection.onreconnecting(() => setStatus('Reconnecting...'));
    connection.onreconnected(() => { if (!finished) join(); });

    async function join() {
        setStatus('Joining session...');
        pendingIce = [];
        const ok = await connection.invoke('ViewerJoin', code);
        if (!ok) finish('Session is not available (not approved yet, ended or user disconnected).');
        else setStatus('Waiting for video...');
    }

    function sendSignal(type, payload) {
        return connection.invoke('SignalToAgent', code, type, JSON.stringify(payload));
    }

    async function onSignal(type, data) {
        const msg = JSON.parse(data);

        if (type === 'offer') {
            closePeer();
            pc = new RTCPeerConnection({ iceServers });

            pc.ontrack = e => {
                video.srcObject = e.streams[0] ?? new MediaStream([e.track]);
            };
            pc.ondatachannel = e => {
                if (e.channel.label === 'files') {
                    filesChannel = e.channel;
                    filesChannel.binaryType = 'arraybuffer';
                    filesChannel.bufferedAmountLowThreshold = 256 * 1024;
                    filesChannel.onmessage = ev => onFilesMessage(ev.data);
                    return;
                }
                if (e.channel.label === 'clipboard') {
                    clipChannel = e.channel;
                    clipChannel.bufferedAmountLowThreshold = 256 * 1024;
                    clipChannel.onmessage = ev => onClipboardMessage(ev.data);
                    return;
                }
                channel = e.channel;
                channel.onmessage = ev => onInputChannelMessage(ev.data);
                channel.onopen = () => setStatus('Connected');
                channel.onclose = () => { if (!finished) setStatus('Control channel closed.'); };
            };
            pc.onicecandidate = e => {
                if (e.candidate) sendSignal('ice', e.candidate).catch(() => { });
            };
            pc.onconnectionstatechange = () => {
                if (pc && pc.connectionState === 'failed') setStatus('Connection failed (network). TURN server may be needed.');
            };

            await pc.setRemoteDescription(msg);
            for (const candidate of pendingIce) await pc.addIceCandidate(candidate);
            pendingIce = [];

            const answer = await pc.createAnswer();
            await pc.setLocalDescription(answer);
            await sendSignal('answer', pc.localDescription);
            setStatus('Connecting video...');
        } else if (type === 'ice') {
            if (pc && pc.remoteDescription) await pc.addIceCandidate(msg);
            else pendingIce.push(msg);
        }
    }

    // ---------- Input ----------

    const CURSORS = ['default', 'text', 'wait', 'crosshair', 'nwse-resize', 'nesw-resize', 'ew-resize', 'ns-resize',
        'move', 'not-allowed', 'pointer', 'progress', 'help'];

    function onInputChannelMessage(data) {
        let m;
        try { m = JSON.parse(data); } catch { return; }
        if (m.t === 'cur' && CURSORS.includes(m.c))
            video.style.cursor = m.c;
    }

    function send(message) {
        if (channel && channel.readyState === 'open')
            channel.send(JSON.stringify(message));
    }

    // Mouse position as 0..1 of the remote screen (handles letterboxing).
    function position(e) {
        const vw = video.videoWidth, vh = video.videoHeight;
        if (!vw || !vh) return null;
        const r = video.getBoundingClientRect();
        const scale = Math.min(r.width / vw, r.height / vh);
        const w = vw * scale, h = vh * scale;
        const left = r.left + (r.width - w) / 2;
        const top = r.top + (r.height - h) / 2;
        const x = (e.clientX - left) / w;
        const y = (e.clientY - top) / h;
        if (x < 0 || y < 0 || x > 1 || y > 1) return null;
        return { x: Math.round(x * 10000) / 10000, y: Math.round(y * 10000) / 10000 };
    }

    // Mouse moves: at most one per animation frame.
    let pendingMove = null;
    video.addEventListener('mousemove', e => {
        const p = position(e);
        if (!p) return;
        const schedule = pendingMove === null;
        pendingMove = p;
        if (schedule) {
            requestAnimationFrame(() => {
                send({ t: 'mm', x: pendingMove.x, y: pendingMove.y });
                pendingMove = null;
            });
        }
    });

    video.addEventListener('mousedown', e => {
        const p = position(e);
        if (!p) return;
        e.preventDefault();
        stage.focus();
        send({ t: 'md', b: e.button, x: p.x, y: p.y });
    });

    video.addEventListener('mouseup', e => {
        const p = position(e);
        if (!p) return;
        send({ t: 'mu', b: e.button, x: p.x, y: p.y });
    });

    video.addEventListener('wheel', e => {
        e.preventDefault();
        send({ t: 'wh', dx: Math.round(e.deltaX), dy: Math.round(e.deltaY) });
    }, { passive: false });

    video.addEventListener('contextmenu', e => e.preventDefault());

    stage.addEventListener('keydown', e => {
        e.preventDefault();
        send({ t: 'kd', code: e.code, key: e.key });
    });

    stage.addEventListener('keyup', e => {
        e.preventDefault();
        send({ t: 'ku', code: e.code, key: e.key });
    });

    // ---------- Clipboard (both ways) ----------

    const CHUNK_CHARS = 16000;
    const MAX_BYTES = 16 * 1024 * 1024;
    let lastClipHash = null;     // content last sent or received - never sent back
    let pendingWrite = null;     // from the remote PC, waiting for this page to get focus
    let clipBusy = false;
    let lastClipRead = 0;
    let clipId = 0;
    let incoming = null;

    function showClipNote(text) {
        clipNote.textContent = text;
    }

    async function hashOf(kind, bytes) {
        const prefix = new TextEncoder().encode(kind + ':');
        const all = new Uint8Array(prefix.length + bytes.length);
        all.set(prefix, 0);
        all.set(bytes, prefix.length);
        const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', all));
        return Array.from(digest, b => b.toString(16).padStart(2, '0')).join('');
    }

    function toBase64(bytes) {
        let binary = '';
        for (let i = 0; i < bytes.length; i += 0x8000)
            binary += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
        return btoa(binary);
    }

    function fromBase64(text) {
        const binary = atob(text);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
        return bytes;
    }

    function waitForBuffer(ch) {
        if (ch.bufferedAmount < 1024 * 1024) return Promise.resolve();
        return new Promise(resolve => ch.addEventListener('bufferedamountlow', resolve, { once: true }));
    }

    // Your PC -> remote PC (only if the content changed).
    async function syncToRemote() {
        const ch = clipChannel;
        if (!ch || ch.readyState !== 'open' || clipBusy || !document.hasFocus()) return;
        const now = Date.now();
        if (now - lastClipRead < 500) return;
        lastClipRead = now;

        clipBusy = true;
        try {
            await writePending();

            let kind = null, bytes = null;
            const items = await navigator.clipboard.read();
            for (const item of items) {
                if (item.types.includes('image/png')) {
                    kind = 'image';
                    bytes = new Uint8Array(await (await item.getType('image/png')).arrayBuffer());
                    break;
                }
                if (item.types.includes('text/plain')) {
                    kind = 'text';
                    bytes = new TextEncoder().encode(await (await item.getType('text/plain')).text());
                    break;
                }
            }
            if (!kind || bytes.length === 0) return;

            const hash = await hashOf(kind, bytes);
            if (hash === lastClipHash) return;
            lastClipHash = hash;

            if (bytes.length > MAX_BYTES) {
                showClipNote('Clipboard too big to send (max 16 MB).');
                return;
            }

            const base64 = toBase64(bytes);
            const n = Math.max(1, Math.ceil(base64.length / CHUNK_CHARS));
            const id = ++clipId;
            for (let i = 0; i < n; i++) {
                if (ch.readyState !== 'open') return;
                await waitForBuffer(ch);
                ch.send(JSON.stringify({ t: 'clip', id, k: kind, i, n, d: base64.substr(i * CHUNK_CHARS, CHUNK_CHARS) }));
            }
            showClipNote(kind === 'image' ? 'Image copied to the remote PC.' : 'Text copied to the remote PC.');
        } catch (err) {
            if (err && err.name === 'NotAllowedError')
                showClipNote('Clipboard blocked: allow Clipboard for this site in Chrome (lock icon > Site settings).');
        } finally {
            clipBusy = false;
        }
    }

    // Remote PC -> your PC.
    function onClipboardMessage(data) {
        let m;
        try { m = JSON.parse(data); } catch { return; }
        if (m.t !== 'clip') return;

        if (m.i === 0) incoming = { id: m.id, k: m.k, n: m.n, parts: [] };
        if (!incoming || incoming.id !== m.id || incoming.parts.length !== m.i) return;
        incoming.parts.push(m.d);
        if (incoming.parts.length < incoming.n) return;

        const done = incoming;
        incoming = null;
        const bytes = fromBase64(done.parts.join(''));
        hashOf(done.k, bytes).then(hash => {
            lastClipHash = hash;
            pendingWrite = { kind: done.k, bytes };
            return writePending();
        });
    }

    async function writePending() {
        const item = pendingWrite;
        if (!item || !document.hasFocus()) return;
        pendingWrite = null;
        try {
            if (item.kind === 'image')
                await navigator.clipboard.write([new ClipboardItem({ 'image/png': new Blob([item.bytes], { type: 'image/png' }) })]);
            else
                await navigator.clipboard.writeText(new TextDecoder().decode(item.bytes));
            showClipNote(item.kind === 'image' ? 'Image from the remote PC is on your clipboard.' : 'Text from the remote PC is on your clipboard.');
        } catch {
            pendingWrite = item; // try again when the page has focus
        }
    }

    stage.addEventListener('mouseenter', () => syncToRemote());
    stage.addEventListener('mousedown', () => syncToRemote());
    window.addEventListener('focus', () => { writePending().then(syncToRemote); });

    // ---------- Files (drop -> remote clipboard, remote copy -> Download) ----------

    const FILE_CHUNK = 16 * 1024;
    const READ_BLOCK = 1024 * 1024;
    const ACK_EVERY = 256 * 1024;
    let upload = null;    // { cancelled }
    let download = null;  // { total, received, sinceAck, current: { name, parts } }
    let offer = null;

    function formatSize(bytes) {
        if (bytes >= 1024 * 1024) return (bytes / 1024 / 1024).toFixed(1) + ' MB';
        return Math.max(1, Math.round(bytes / 1024)) + ' KB';
    }

    function openTools() {
        if (tools.classList.contains('collapsed')) toolsToggle.click();
    }

    function showProgress(text, done, total) {
        progressBox.hidden = false;
        progressText.textContent = text;
        progressBar.value = total > 0 ? done / total : 0;
    }

    function hideProgress() {
        progressBox.hidden = true;
    }

    function resetFiles() {
        if (upload) upload.cancelled = true;
        upload = null;
        download = null;
        offer = null;
        offerBox.hidden = true;
        hideProgress();
    }

    function sendFilesText(message) {
        if (filesChannel && filesChannel.readyState === 'open')
            filesChannel.send(JSON.stringify(message));
    }

    // Your PC -> remote PC.
    async function uploadFiles(list) {
        const ch = filesChannel;
        if (!ch || ch.readyState !== 'open') { showClipNote('Not connected.'); return; }
        if (upload || download) { showClipNote('Wait for the current copy to finish.'); return; }

        const total = list.reduce((sum, f) => sum + f.size, 0);
        const job = upload = { cancelled: false };
        openTools();
        let sent = 0;
        try {
            ch.send(JSON.stringify({ t: 'up-start', count: list.length, total }));
            for (let i = 0; i < list.length; i++) {
                const f = list[i];
                ch.send(JSON.stringify({ t: 'file', i, name: f.name, size: f.size }));
                for (let offset = 0; offset < f.size; offset += READ_BLOCK) {
                    const block = new Uint8Array(await f.slice(offset, offset + READ_BLOCK).arrayBuffer());
                    for (let p = 0; p < block.length; p += FILE_CHUNK) {
                        if (job.cancelled || ch.readyState !== 'open') throw new Error('cancelled');
                        await waitForBuffer(ch);
                        const piece = block.subarray(p, p + FILE_CHUNK);
                        ch.send(piece);
                        sent += piece.length;
                        showProgress(`Sending ${list.length} file(s): ${formatSize(sent)} of ${formatSize(total)}`, sent, total);
                    }
                }
                ch.send(JSON.stringify({ t: 'file-end', i }));
            }
            ch.send(JSON.stringify({ t: 'up-end' }));
            showProgress('Finishing on the remote PC...', 1, 1);
        } catch {
            sendFilesText({ t: 'up-cancel' });
            hideProgress();
            showClipNote('File copy cancelled.');
        } finally {
            if (upload === job) upload = null;
        }
    }

    // Messages from the agent.
    function onFilesMessage(data) {
        if (data instanceof ArrayBuffer) {
            const d = download;
            if (!d || !d.current) return;
            d.current.parts.push(data);
            d.received += data.byteLength;
            d.sinceAck += data.byteLength;
            if (d.sinceAck >= ACK_EVERY) {
                d.sinceAck = 0;
                sendFilesText({ t: 'ack', bytes: d.received });
            }
            showProgress(`Receiving: ${formatSize(d.received)} of ${formatSize(d.total)}`, d.received, d.total);
            return;
        }

        let m;
        try { m = JSON.parse(data); } catch { return; }
        switch (m.t) {
            case 'up-done':
                hideProgress();
                showClipNote(`${m.count} file(s) copied. On the remote PC: right-click > Paste.`);
                break;
            case 'up-failed':
                hideProgress();
                showClipNote('File copy failed on the remote PC: ' + m.error);
                break;
            case 'offer':
                if (!m.files.length) {
                    offer = null;
                    offerBox.hidden = true;
                    if (m.skipped) showClipNote('Folders can\'t be copied - zip them first.');
                    break;
                }
                offer = m;
                offerText.textContent = `Copied on the remote PC: ${m.files.length} file(s), ${formatSize(m.total)}` +
                    (m.skipped ? ` (${m.skipped} folder(s) skipped - zip them first)` : '');
                offerBox.hidden = false;
                openTools();
                break;
            case 'down-start':
                download = { total: m.total, received: 0, sinceAck: 0, current: null };
                showProgress(`Receiving: 0 of ${formatSize(m.total)}`, 0, m.total);
                break;
            case 'file':
                if (download) download.current = { name: m.name, parts: [] };
                break;
            case 'file-end':
                if (download && download.current) {
                    const blob = new Blob(download.current.parts);
                    const link = document.createElement('a');
                    link.href = URL.createObjectURL(blob);
                    link.download = download.current.name;
                    document.body.appendChild(link);
                    link.click();
                    link.remove();
                    setTimeout(() => URL.revokeObjectURL(link.href), 60000);
                    download.current = null;
                }
                break;
            case 'down-end':
                download = null;
                hideProgress();
                showClipNote('Files saved to your Downloads folder.');
                break;
            case 'down-cancelled':
            case 'down-failed':
                download = null;
                hideProgress();
                showClipNote(m.t === 'down-failed' ? 'Download failed: ' + m.error : 'Download cancelled.');
                break;
        }
    }

    document.getElementById('offerBtn').onclick = () => {
        if (!offer || upload || download) return;
        offerBox.hidden = true;
        sendFilesText({ t: 'get' });
        showProgress('Starting download...', 0, 1);
        stage.focus();
    };

    document.getElementById('cancelBtn').onclick = () => {
        if (upload) upload.cancelled = true;
        if (download) {
            sendFilesText({ t: 'down-cancel' });
            download = null;
            hideProgress();
            showClipNote('Download cancelled.');
        }
        stage.focus();
    };

    // Drop files on the remote screen. Folders are skipped (zip them first).
    stage.addEventListener('dragover', e => {
        if (!e.dataTransfer.types.includes('Files')) return;
        e.preventDefault();
        e.dataTransfer.dropEffect = 'copy';
        stage.classList.add('dropping');
    });
    stage.addEventListener('dragleave', () => stage.classList.remove('dropping'));
    stage.addEventListener('drop', e => {
        e.preventDefault();
        stage.classList.remove('dropping');
        const list = [];
        let folders = 0;
        for (const item of e.dataTransfer.items) {
            if (item.kind !== 'file') continue;
            const entry = item.webkitGetAsEntry ? item.webkitGetAsEntry() : null;
            if (entry && entry.isDirectory) { folders++; continue; }
            const f = item.getAsFile();
            if (f) list.push(f);
        }
        if (folders) showClipNote(`${folders} folder(s) skipped - zip them first.`);
        if (list.length) uploadFiles(list);
    });
    // A file dropped next to the screen must not open in the browser.
    window.addEventListener('dragover', e => e.preventDefault());
    window.addEventListener('drop', e => e.preventDefault());

    // ---------- Buttons ----------

    toolsToggle.onclick = () => {
        const collapsed = tools.classList.toggle('collapsed');
        toolsToggle.innerHTML = collapsed ? '&#9664;' : '&#9654;';
        stage.focus();
    };

    for (const button of tools.querySelectorAll('[data-keys]')) {
        button.onclick = () => {
            send({ t: 'keys', codes: button.dataset.keys.split(',') });
            stage.focus();
        };
    }

    document.getElementById('cadBtn').onclick = () => {
        send({ t: 'cad' });
        stage.focus();
    };

    document.getElementById('fullscreenBtn').onclick = async () => {
        await screenArea.requestFullscreen();
        stage.focus();
        // In full screen, Chrome/Edge can also capture keys like Alt+Tab and Win.
        if (navigator.keyboard && navigator.keyboard.lock)
            navigator.keyboard.lock().catch(() => { });
    };

    document.getElementById('endBtn').onclick = async () => {
        if (!confirm('End this session?')) return;
        await connection.invoke('EndSession', code).catch(() => { });
        finish('Session ended.');
    };

    connection.start()
        .then(join)
        .catch(err => setStatus('Cannot connect to server: ' + err));
})();
