# Elio in a web browser

A running Elio can serve itself to a web browser. The browser shows the same window as the desktop app, built
as WebAssembly. The connections are made by the Elio that serves it, so servers, keys and saved passwords stay on
that computer.

## Turning it on

In **Settings**, tick **Use Elio in a web browser** and save. The first time, Elio downloads the web version of
its own release (about 9 MB). No other download of Elio carries it, and it is only taken if the release's signed
manifest names it, as an update is.

Settings then shows the address, by default `http://127.0.0.1:47910/`. Press **New setup code**, open the address
and type the code with a password of at least 10 characters. The code works once, for ten minutes, and can also
be used to replace a forgotten password.

Without a screen, on a server:

```sh
elio --web [--port 47910] [--listen 127.0.0.1] [--host elio.example.com] [--shells] [--reset]
```

The setup code is printed. `ELIO_VAULT_PASSWORD` opens a vault that has a password of its own.

## In a container

`build/docker/Dockerfile` makes an image of the released program, serving only the web version:

```sh
docker build -t elio-web build/docker
docker run -d --name elio -p 127.0.0.1:47910:47910 -v elio:/data -e ELIO_VAULT_PASSWORD=... elio-web
docker logs elio
```

The log has the setup code. A container has no keyring, so `ELIO_VAULT_PASSWORD` is what keeps the saved passwords
encrypted; without it none can be saved. It needs a release that has the web version.

## On a phone

The Android and iOS apps have the same setting. On Android, Elio keeps running behind other apps while it is on, and
says so in a notification. iOS stops an app that is not in front, so there it serves only while Elio is on the screen.
In a phone's browser the window is laid out as in the phone apps, with their row of extra keys.

## Reaching it from outside

Elio listens on this computer only. To reach it from elsewhere, publish the port through a tunnel such as
Localtonet, or through a reverse proxy that serves it over HTTPS, and give Elio the name it is reached by
(**Names it is reached by**, or `--host`). Requests under any other name are turned away.

Whoever logs in can use every saved server and password. Treat the password accordingly, and do not put Elio on
the internet without HTTPS. **Log out all browsers** in Settings ends every session at once.

## What the browser keeps and what it shares

- Servers, groups, snippets, known hosts and workspaces are the same as in the desktop app, and changes go both ways.
- Settings, open tabs, command history and themes of the web version are its own, and never change the desktop app's.
- Saved passwords and keys are not sent to the browser. It holds names for them, which the serving Elio puts the
  secrets in for when it connects. Private keys are only ever used on that computer.

A saved password goes to the server it is used with, and the browser says which server that is. So whoever has the
password of the web version can get saved passwords out, and passphrases and the keys of one-time codes with them, by
sending them to a server of their own. Guard it as you would guard the passwords themselves.

## API

A program, such as a website of yours, can keep Elio's list of servers and run commands on them over HTTP. Elio
keeps the passwords; the API takes them in and never gives them out. It is served by the same Elio as the web
version, under `/api/v1/`, and there is no API until a key is made.

```sh
elio --web --add-api-key site               # servers: list, add, change, delete
elio --web --add-api-key deploy --allow-run # the same, and run commands on them
elio --web --api-keys
elio --web --remove-api-key site
```

The key is printed once, and Elio keeps only its hash. In a container it is `docker exec elio elio --web
--add-api-key site`, and on Windows the output has to be piped on (`.\elio.exe --web --add-api-key site | Out-Host`).
A key made or removed counts at once, without starting Elio anew.

```sh
curl -H "Authorization: Bearer $KEY" https://elio.example.com/api/v1/servers
curl -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
     -d '{"name":"web-1","address":"203.0.113.10","user":"root","password":"..."}' \
     https://elio.example.com/api/v1/servers
curl -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
     -d '{"command":"uptime"}' https://elio.example.com/api/v1/servers/$ID/run
```

| Request | What it does |
| --- | --- |
| `GET /servers` | The saved servers. `?q=` searches name, address and tags; `?tag=` takes one tag. |
| `GET /servers/{id}` | One server. |
| `POST /servers` | Adds one. `name` and `address` are needed; `kind` (`ssh`, `telnet`, `rdp`, `vnc`, `ftp`), `port`, `user`, `tags`, `notes`, `password` may be given. |
| `PATCH /servers/{id}` | Changes what is given. `"password": ""` removes it. |
| `DELETE /servers/{id}` | Deletes it. |
| `POST /servers/{id}/run` | `command`, and `timeout` in seconds (60, at most 600). SSH only; answers `exitCode`, `output`, `errorOutput`. |
| `POST /servers/{id}/host-key` | `algorithm` and `fingerprint` of a server that is not known yet, as `run` answered them. |

A refusal is `{"error":"...","message":"..."}` with a matching HTTP status.

The first command on a new server answers `host_key_unknown` with the server's fingerprint. Send it to `host-key`
once you have seen that it is the right one. A key that has changed can only be accepted in Elio itself.

Things to know:

- Changing a server's address, port or user forgets its saved password, so that it cannot be sent somewhere new.
  Give the password again with the change. Servers with a shared identity, forwards, scripts and the like are moved
  in Elio only.
- Local shells, serial ports and Localtonet devices are not part of the API.
- A password manager reference (`bw://`, `op://`) cannot be saved through the API.
- The key belongs on your server, never in a web page. Requests from pages are refused.
- A key with `--allow-run` can do anything on every saved SSH server. Use HTTPS, and give out such a key only where
  that is meant.

## More than one person

Elio has one list of servers, one vault and one password of the web version, so whoever logs in sees everything.
For several people who each have servers of their own, run one Elio for each, with a data folder, a port and a name
of its own (`ELIO_DATA_DIR`, `--port`, `--host`), or one container each. Each has its own password and API keys.

## What needs the programs setting

Without **Let browsers open shells and run proxy commands on this computer** (`--shells`), a browser cannot:

- open a shell, a container or a pod of the serving computer, or run a proxy command there
- add or change a local shell or a proxy command in the saved servers, choose another key file or shared folder for
  one, turn on agent forwarding, X11 forwarding, AI-tool access or a port forward that others can reach, or replace a
  server's host key that is already known
- forward the serving computer's SSH agent or X11 display to a server
- log in with a key file that no saved server uses
- save a reference to a password manager, or share a folder with a Windows desktop

It can still reach what the serving computer reaches over the network, and log in with the saved keys and the SSH
agent wherever they are accepted, that computer's own SSH server included if it has one. It can rewrite snippets,
which run where they are picked, a local shell of the desktop app included.

## Files

A browser gives a page no folders of the device to show beside a server, so the file manager shows the server
alone. **Upload files** picks files of the device, and dropping files on the list sends them. **Download** hands
them to the browser to save; a folder arrives as a zip file. A file sent or saved this way is held in the browser's
memory while it passes, up to 512 MB.

Working as another user (`sudo`), servers without SFTP, following the folder a terminal is in and dropping files
onto a terminal of a server work as in the desktop app. A file cannot be dropped onto a shell of the serving computer,
since the file is on the device the browser is on.

## Remote desktops

RDP, VNC and a Mac's screen are run by the serving Elio, which sends the browser what changes on the picture.
**Ctrl+Shift+V** types the text of the browser's clipboard into the desktop. Sound is not played. A Mac's screen needs
the serving Elio to be on Windows. A folder shared with a Windows desktop needs **Let browsers open shells and run proxy
commands on this computer**, since it is a folder of the serving computer.

A Mac's screen also shares the clipboard. **Command+V** (**Alt+V** on a PC's keyboard) first takes over the text on the
device's clipboard, and the browser may ask whether the page is allowed to read it. Text copied on the Mac arrives in the
browser's clipboard. Files copied on the device cannot be pasted, since a page cannot read them. Remote Desktop and VNC do
not share a clipboard with the browser.

Files can be dropped on any of the three, up to 512 MB each time; folders are skipped, as in the file manager. Where they
arrive is the same as in the desktop app, see [Dropping files on a remote desktop](../README.md#dropping-files-on-a-remote-desktop).
The drive of a Windows desktop is there when the serving Elio is on Windows.

## Shells

A browser has no shell of its own. It can open the shells of the serving computer once that is allowed there: tick
**Let browsers open shells and run proxy commands on this computer** in Settings, or start `elio --web --shells`.
Whoever logs in can then run anything on that computer. Such a shell ends when the page is closed. The same setting
gates **Docker containers** and **Kubernetes pods** of that computer.

## Port forwards

Forwards listen on the computer that serves Elio, not on the device the browser is on, and they end when the page
is closed.

## Not there yet

Signing in to Localtonet and opening its devices work in the desktop app and not yet in a browser.

## What stays with the desktop app

Sync, backups, updates, plugins, AI tools, sharing a terminal and the settings of the computer itself belong to the Elio that serves the page, and are not offered in the browser. What the desktop app
syncs reaches the browser with the rest of its data.

## Building it

The web version needs the `wasm-tools` workload and the terminal engine built for WebAssembly:

```sh
sh build/native.sh browser-wasm
dotnet workload install wasm-tools
dotnet publish src/Elio.Browser -c Release -o publish
```

With a newer SDK installed too, `dotnet` takes that one, and it calls the workload `wasm-tools-net10`.

To serve a build of your own, set `ELIO_WEB_DIR` to its `wwwroot` folder.
