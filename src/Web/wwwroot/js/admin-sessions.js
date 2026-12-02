// Admin "Session codes" page: live table over SignalR.

function copyCode(button) {
    const text = document.getElementById('newCode').textContent.trim();
    navigator.clipboard.writeText(text).then(() => {
        button.textContent = 'Copied';
        setTimeout(() => button.textContent = 'Copy', 1500);
    });
}

(function () {
    const body = document.getElementById('sessionsBody');
    const table = document.getElementById('sessionsTable');
    const emptyText = document.getElementById('emptyText');
    const liveDot = document.getElementById('liveDot');

    const connection = new signalR.HubConnectionBuilder()
        .withUrl('/hub/support')
        .withAutomaticReconnect()
        .build();

    let rows = [];

    async function load() {
        const response = await fetch('/Admin?handler=List', { cache: 'no-store' });
        if (response.redirected || !response.ok) {
            location.href = '/Login';
            return;
        }
        const now = Date.now();
        rows = (await response.json()).map(s => ({
            ...s,
            expiresAt: s.secondsLeft >= 0 ? now + s.secondsLeft * 1000 : null
        }));
        render();
    }

    function cell(text, className) {
        const td = document.createElement('td');
        td.textContent = text;
        if (className) td.className = className;
        return td;
    }

    function timeLeft(expiresAt) {
        if (expiresAt === null) return '-';
        const left = Math.max(0, Math.floor((expiresAt - Date.now()) / 1000));
        return left === 0 ? 'expired' : Math.floor(left / 60) + ':' + String(left % 60).padStart(2, '0');
    }

    function render() {
        body.replaceChildren();
        table.hidden = rows.length === 0;
        emptyText.hidden = rows.length > 0;

        for (const s of rows) {
            const tr = document.createElement('tr');
            tr.appendChild(cell(s.formatted, 'code-small'));

            const statusTd = document.createElement('td');
            const badge = document.createElement('span');
            badge.className = 'status status-' + s.status;
            badge.textContent = s.statusText;
            statusTd.appendChild(badge);
            tr.appendChild(statusTd);

            const left = cell(timeLeft(s.expiresAt), 'countdown');
            left.dataset.code = s.code;
            tr.appendChild(left);

            const actionTd = document.createElement('td');
            actionTd.className = 'actions';
            if (s.canConnect) {
                const link = document.createElement('a');
                link.href = '/Admin/Viewer/' + s.code;
                link.target = '_blank';
                link.className = 'button small';
                link.textContent = 'Connect';
                actionTd.appendChild(link);
            }
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'link danger';
            button.textContent = s.live ? 'End' : (s.status === 'waiting' || s.status === 'codeentered' ? 'Cancel' : 'Remove');
            button.onclick = () => connection.invoke('EndSession', s.code).catch(err => console.error(err));
            actionTd.appendChild(button);
            tr.appendChild(actionTd);

            body.appendChild(tr);
        }
    }

    setInterval(() => {
        for (const td of body.querySelectorAll('.countdown')) {
            const s = rows.find(r => r.code === td.dataset.code);
            if (s) td.textContent = timeLeft(s.expiresAt);
        }
    }, 1000);

    function setLive(on) {
        liveDot.classList.toggle('on', on);
    }

    connection.on('SessionsChanged', load);
    connection.onreconnecting(() => setLive(false));
    connection.onreconnected(() => { setLive(true); load(); });
    connection.onclose(() => setLive(false));

    load();
    connection.start()
        .then(() => setLive(true))
        .catch(err => console.error(err));
})();
