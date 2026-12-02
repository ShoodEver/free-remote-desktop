# AvantRD - Free Open Source Remote Desktop

Self-hosted remote support, like AnyDesk or Google Remote Desktop, running on your own server.
Free and open source (MIT). Written in C# (.NET 10).

## How it works

1. The technician logs in to the admin page on your server and clicks **Generate** - a 9-digit code (valid 10 minutes, single use).
2. The technician sends the code to the user.
3. The user opens your site, clicks **Download**, runs the small signed agent and types the code.
4. The user clicks **Approve**.
5. The technician clicks **Connect** and sees and controls the user's screen from the browser.

Video and input go directly between the two PCs (WebRTC, end-to-end encrypted). When a direct connection is not possible, your own TURN server (coturn) relays the encrypted data.

## Screenshots

Admin page - generate a code and connect:

![Admin page](Screenshot/admin.png)

Viewer - the user's screen with the commands panel:

![Viewer](Screenshot/remote-user.png)

## Features

- Screen view and mouse / keyboard control from any modern browser (Chrome, Edge).
- **Full control mode** (when the user accepts the Windows admin prompt): UAC prompts, admin windows, lock screen and **Ctrl+Alt+Del**. Uses a temporary Windows service that is **removed after every session** - nothing stays installed.
- **Limited mode** when the user declines the admin prompt (normal windows only).
- Commands panel: Ctrl+Alt+Del, Win+R, Win+E, Open Apps, Task Manager.
- Shared clipboard both ways (text and images).
- File copy both ways: drop files on the viewer -> Paste on the remote PC; copy on the remote PC -> Download.
- Remote cursor shape shown in the viewer.
- No user accounts: one admin login; users only need the code.
- The agent is downloaded once and reused - the user types a new code each time.

## Limits

- Windows agent only for now (macOS agent planned).
- Primary monitor only.
- Full control asks for admin rights (UAC) on every connection, by design.
- Sessions are kept in memory - restarting the web app ends active sessions and codes.
- One admin account.
- Some antivirus products may flag remote-control tools by their behaviour. Sign the agent and report false positives to your antivirus vendor.

## Repository layout

```
src/
  AvantRD.slnx              Visual Studio solution
  Web/                      ASP.NET Core site: admin page, viewer, download, SignalR hub
  Agent.Core/               Shared agent code (hub connection, WebRTC)
  Agent.Windows/            Windows agent (one exe: user window + temporary service)
Screenshot/                 images used in this README
deploy/
  avantrd-web.service       systemd service for the web app
  nginx/avantrd.conf        plain nginx example
  nginx/avantrd.tpl/.stpl   HestiaCP proxy template (optional)
  coturn/turnserver.example.conf
  sign-agent.cmd            signs the agent with signtool (optional)
```

## Requirements

- **Server:** Linux x64 VPS with a domain name and HTTPS (e.g. Let's Encrypt), nginx (or any reverse proxy that passes WebSockets) and coturn. .NET is not needed on the server (self-contained build).
- **Build PC:** Windows with Visual Studio 2026 (or the .NET 10 SDK).
- **Code signing certificate** for the agent (strongly recommended - an unsigned agent gets SmartScreen and antivirus warnings).

## Setup

### 1. Web settings

In `src/Web/`:

- Copy `appsettings.Development.example.json` to `appsettings.Development.json` (local testing).
- Copy `appsettings.Production.example.json` to `appsettings.Production.json` (server).

Admin password: run the Web project locally (Development), open `http://localhost:5050/DevTools/PasswordHash`, type your password and copy the result into `Admin:PasswordHash`. Also set `Admin:Username`. (DevTools pages only work in Development.)

In `appsettings.Production.json` also set:

- `AllowedHosts` - your domain.
- `Ice:TurnUrls` - your server IP (`turn:<ip>:3478?transport=udp` and `?transport=tcp`).
- `Ice:TurnSecret` - a long random secret, the same as `static-auth-secret` in coturn.

These two files hold your secrets and are ignored by git.

### 2. Publish and install the web app

1. Visual Studio: right-click **Web** > Publish > **LinuxServer** (self-contained linux-x64) -> `publish/web/`.
2. Copy the files to `/opt/avantrd/web/` on the server and make `Web` executable (`chmod +x Web`).
3. Protect the settings: `chown root:www-data appsettings*.json && chmod 640 appsettings*.json`.
4. Install `deploy/avantrd-web.service` to `/etc/systemd/system/`, then `systemctl daemon-reload && systemctl enable --now avantrd-web`.

The app listens on `127.0.0.1:5050` only.

### 3. nginx

Use `deploy/nginx/avantrd.conf` (plain nginx) or the HestiaCP templates. The WebSocket lines (`Upgrade` / `Connection`) are required.

### 4. coturn (TURN relay)

1. Install coturn and copy `deploy/coturn/turnserver.example.conf` to `/etc/turnserver.conf`; fill in the `CHANGE_ME` values.
2. Open in the firewall: **3478 UDP + TCP** and the relay range **49152-49251 UDP**.

### 5. Build, sign and upload the agent

1. In `src/Agent.Windows/`, copy `AgentServer.example.props` to `AgentServer.props` and set your server URL (e.g. `https://rd.example.com`). A Release build stops with an error until you do.
2. Visual Studio: right-click **Agent.Windows** > Publish > **WinX64** -> `publish/agent/Agent.Windows.exe` (one self-contained exe).
3. Sign it (e.g. `deploy/sign-agent.cmd` - set your certificate name at the top).
4. Upload it to the server as `/opt/avantrd/web/AgentFiles/AvantRD-Support.exe`.

Open your site: the home page now shows the **Download** button. Log in at `/Login`.

## Local testing

- Run **Web** from Visual Studio (Development, `http://localhost:5050`).
- Run the Debug agent (`src/Agent.Windows/bin/Debug/net10.0-windows/Agent.Windows.exe`) - Debug builds connect to localhost.
- Agent test arguments: `--server <url>`, `--key <key>`, `--relay` (TURN only), `--limited` (no admin prompt).
- Logs: Debug next to the exe; Release in `%TEMP%` (full control: `C:\Windows\SystemTemp`).

## Security notes

- Only the logged-in admin can open a viewer, and only after the user clicked **Approve**.
- Codes: random 9 digits, 10-minute expiry, single use; 10 wrong codes lock the IP for 15 minutes. 5 wrong admin logins lock the IP for 15 minutes.
- Keep `appsettings.Production.json`, `turnserver.conf` and the login keys folder readable only by root and the app.

## License

MIT - see [LICENSE](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
