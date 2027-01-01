<p align="center"><img src="docs/icon.svg" width="96" height="96" alt="The Elio icon"></p>

<h1 align="center">Elio</h1>

**A fast, free and open-source terminal, SSH and remote desktop client for Windows, macOS, Linux, iOS and Android.**

Elio is one native app on every platform. There is no Electron and no web view inside it: the terminal is drawn straight to the GPU, starts in a fraction of a second and stays responsive while a server floods it with output. Your servers, keys and snippets follow you between devices with end-to-end encrypted sync, and computers behind a router or firewall are one click away without opening a port. Beside the terminals it shows [the desktops](#remote-desktops) of Windows, Linux and Mac computers.

Website: [elio.sh](https://elio.sh) · Android: [Elio on Google Play](https://play.google.com/store/apps/details?id=sh.elio.app)

![The Elio window: the server list on the left with groups, local shells and snippets, and one tab split into three terminals](docs/screenshots/app-dark.webp)

## Contents

- [Why Elio](#why-elio)
- [Getting started](#getting-started)
- [Features](#features): [Terminal](#terminal) · [Connections](#connections) · [Remote desktops](#remote-desktops) · [Servers](#servers) · [Many servers at once](#many-servers-at-once) · [Files](#files) · [Sharing a terminal](#sharing-a-terminal) · [Sync](#sync) · [Localtonet](#localtonet-optional) · [AI tools](#for-ai-tools) · [Plugins](#plugins) · [Languages](#languages) · [On a phone](#on-a-phone) · [In a web browser](#in-a-web-browser)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [Security](#security)
- [Privacy](#privacy)
- [Code signing policy](#code-signing-policy)
- [Building from source](#building-from-source)
- [Running your own sync server](#running-your-own-sync-server)
- [The website](#the-website)
- [Repository layout](#repository-layout)
- [Contributing](#contributing) · [Roadmap](ROADMAP.md) · [License](#license) · [Acknowledgements](#acknowledgements)

## Why Elio

- **It feels instant.** The terminal engine is [libghostty-vt](https://ghostty.org), rendered with Skia and HarfBuzz. Output is pulled from the connection only as fast as the screen can take it, so `cat` on a huge file never freezes the window and Ctrl+C still answers at once.
- **Sync is free and private.** Everything is encrypted on your device before it leaves. The sync server only ever stores ciphertext, and it is open source too: run your own with one Docker command.
- **No ports to open.** Sign in with a [Localtonet](https://localtonet.com) account and your devices appear in the sidebar. Connections to them are end to end, even when both sides are behind NAT. This is optional: Elio works fully without it.
- **Nothing is held back.** No paid tier inside the app, no account needed to use it, no telemetry.

## Getting started

**Get Elio.** On Android, install it from [Google Play](https://play.google.com/store/apps/details?id=sh.elio.app); Google Play keeps it up to date. Builds for Windows, macOS, Linux and Android (an APK, for installing it yourself) are on the [releases page](https://github.com/localtonet/elio/releases/latest), each with its SHA-256 in `SHA256SUMS`. There is no build for iOS there yet: it has to be built and signed with your own Apple account. To build it yourself, see [Building from source](#building-from-source).

**Or from a package manager.** Elio updates itself, so these only install it:

```
scoop bucket add localtonet https://github.com/localtonet/scoop-bucket && scoop install elio
brew install --cask localtonet/tap/elio                     # macOS
```

<!--
Not on winget yet, because the package cannot be submitted for now. When it can, put this line back at the top of the block above:
winget install Localtonet.Elio                              # Windows
-->

On Linux, install the `.deb` from the releases page with `sudo apt install ./elio-linux-x64.deb`, which brings the packages Elio uses along (`dpkg -i` does not), or download the `.AppImage`, make it executable (`chmod +x`) and run it, or unpack the `.tar.gz`.

**First run.** The window opens with the server list on the left and four ways to begin in the middle: **Local shell**, **Add server**, **Import OpenSSH config** and **Command palette**.

![The welcome screen, offering Local shell, Add server, Import OpenSSH config and Command palette](docs/screenshots/welcome-dark.webp)

**Add a server.** Press **+** at the top of the sidebar (or run **Add server** from the palette). Choose the type (SSH, Telnet, a serial port, Raw TCP, a local command, a desktop over RDP or VNC, or the files of an FTP server), give it a name, an address and a user name, and optionally a private key file, a group, tags and notes of your own. **Advanced** holds the SSH agent, Kerberos, agent and X11 forwarding, Mosh, automatic reconnect, jump hosts, port forwards, a login script and a remote command. If you already have servers in `~/.ssh/config` or PuTTY, import them instead.

<img src="docs/screenshots/add-server-dark.webp" alt="The Add server window: type, name, address and port, an identity from the keychain, user name, private key file, group and tags" width="420">

**Connect.** Double-click a server in the sidebar, or press `Ctrl+Shift+T` (**Connect to a server**) and type a few letters of its name. The first time, Elio shows the server's host key and asks you to trust it. A password you type can be stored in the encrypted vault. `Ctrl+Shift+L` opens a local shell.

**From the command line and from links.** `elio ssh deploy@web-1` (with `-p`, `-l` and `-i` as in ssh) connects to that address, through the saved server that has it if there is one. `elio connect "Web server 1"` opens a saved server by name and `elio workspace "Morning checks"` a saved workspace. When Elio is already running, these open in the window that is there. `elio --help` lists them. **Open ssh:// and elio:// links with Elio** in Settings (Windows and Linux; a Mac and a phone do it on their own) makes `ssh://user@host:port`, `elio://connect/<server>` and `elio://workspace/<name>` links clicked anywhere open in Elio. A link always asks before it connects, since anyone can put one in front of you, and a password in a link is never used.

**The command palette.** `Ctrl+Shift+P` lists every command, your snippets, plugin commands, servers and local shells in one searchable list. Everything described below can be reached from it.

<img src="docs/screenshots/palette-dark.webp" alt="The command palette listing pane, server and workspace commands, with Import servers naming OpenSSH, PuTTY, Ansible, CSV and the cloud providers" width="560">

**Settings.** The eight buttons at the bottom of the sidebar open **Settings** (the gear), **Sync**, **Workspaces**, the **Keychain**, **Port forwards**, the **AI tools** (the star), **Keyboard shortcuts** and the **Command palette**. Settings also opens with `Ctrl` + `,`.

On macOS the shortcuts in this document use `Cmd` in place of `Ctrl`, with the few exceptions listed under [Keyboard shortcuts](#keyboard-shortcuts).

## Features

### Terminal

**Tabs, panes and windows**

- Tabs and nested split panes. **Split right** (`Ctrl+Shift+D`) and **Split down** (`Ctrl+Shift+E`) divide the active pane, and the panes of a row or column share the space evenly however many times you split.
- A close button appears in a pane's top corner while the pointer is over it; **Close pane** is `Ctrl+Shift+W`. **Zoom pane in / out** (`Ctrl+Shift+M`) lets one pane fill the tab for a while.
- **Next pane** and **Previous pane** (`Ctrl+Shift+]` and `Ctrl+Shift+[`) move through the panes of a tab without the mouse. `Ctrl+Shift+1` to `Ctrl+Shift+8` go to a tab by its place in the strip, and `Ctrl+Shift+9` to the last one.
- **New window** (`Ctrl+Shift+N`) opens another window, and **Full screen on / off** (`F11`) gives the window the whole screen.
- **More room for the terminals.** The button at the top of the server list, `Ctrl+Shift+J` or **Server list on / off** in the palette hides the list, and the tabs and terminals take its place. The same button, at the left of the tabs then, brings it back. Elio starts with the list hidden if it was when you closed it. Drag the edge of the list to make it wider or narrower; a double click on the edge brings the usual width back.
- Closing a window asks first while it has connections open or a program running in a local shell, since closing ends them. A local shell that only sits at its prompt is not asked about; on macOS, where Elio cannot see what a shell is running, it is. Closing the last window asks as well while port forwards run without a terminal. **Ask before closing a window that has connections open or programs running** in Settings turns the question off. Running transfers and unsaved changes in the editor are asked about either way.
- Drag a tab along the strip to reorder it, or out of it to give it a window of its own without dropping the connection (also **Move to new window** in the tab's menu). **Show beside the current tab** and **Show below the current tab** fold any tab into another as a split, and **Move pane to new tab** in the right-click menu of a terminal or of the tab takes a pane out again. What runs in it goes on.
- Right-click a tab to rename it, give it a color, pin it, or close the others. **Reopen closed tab** is `Ctrl+Shift+Z` and **Last used tab** is `Ctrl+Shift+O`.
- A terminal whose shell ends stays, with a button to open it again that Enter presses. With **Close a terminal when its shell ends, for example with exit or Ctrl+D** in Settings it goes away instead, and its tab with it if it was alone there. A connection that broke always stays.
- Session restore: tabs, panes and their sizes come back after a restart, with the same tab in front (**Restore tabs at startup** in Settings). The window opens where it was closed and as large as it was, filling the screen if it did. Where the screen it stood on is no longer there, it opens on one that is. A terminal and a list of files on an SSH server go back to the folder they were in. For the terminal Elio types the `cd` once the prompt is there, unless you began to type first. That needs a Linux server, or a shell that says which folder it is in, as PowerShell on a Windows server can. A Linux server is asked first whether a shell is waiting for commands, so that nothing is typed into another program that your login starts, such as tmux. With a login script or a remote command it is typed only on servers that can say so. Several terminals that share one connection cannot be told apart, unless their shells say where they are.
- A split opens in the folder the first pane is in, and a status line under every pane shows what is running there and the terminal's size.

![The window with the server list hidden: two terminals side by side have all of its width, and a button at the left of the tabs brings the list back](docs/screenshots/list-hidden-dark.webp)

**Look**

- More than 200 color themes built in. With **Switch theme when the system goes light or dark** the terminal changes between two themes of your choice along with the operating system.
- **Themes of your own.** **Import a color theme** in the palette takes a theme file made for Ghostty, Kitty, iTerm2 (`.itermcolors`), Windows Terminal or Alacritty, adds it to the list and switches to it. The file is copied to `themes` in Elio's data folder (`%LOCALAPPDATA%\Elio\themes` on Windows, `data\themes` in portable mode); a file put there by hand is read at the next start, and deleting it removes the theme.
- A dark and a light interface (**Light interface** in Settings), independent of the terminal's theme.
- Font size, ligatures, emoji and complex scripts; JetBrains Mono ships with the app so it looks the same everywhere. **Font** in Settings changes it to any fixed-width font installed on the computer; a bold or italic the font does not have is drawn from the regular one, and JetBrains Mono fills in the characters it lacks.
- **Cursor shape** in Settings makes the terminal's cursor a block, a bar or an underline, and **Blink the cursor** makes it blink. A program that asks for a cursor of its own, as editors do for their modes, still gets it, and when it lets go the cursor is yours again.
- **Opacity of the terminal's background** in Settings: below 100 percent, what is behind the window shows through the terminal's background, while text, pictures and the cursor stay solid and the rest of the window stays as it is. From 30 to 100 percent, on desktops that can show a window that way; not on a phone.
- Under **Text to highlight** in Settings, list a color and a regular expression per line, for example `#ff5555 error`. **Output highlighting** colors the **Background** by default. Choose **Text color** to color the matching text instead.
- **Highlight schemes.** Use **Import a highlight scheme** in the command palette to copy a [JSON file](docs/highlight-schemes/Web-API.json) to `highlight-schemes` in Elio's data folder, or put it there yourself. Open **Output highlighting** and choose the scheme to preview it. Choose **Reload** after editing. On desktop, **Open folder** shows the scheme files. Use a top-level color such as `"success": "#62E5CC"` and refer to it in a rule with `"color": "success"`. Save to apply it to open terminals. If a rule is invalid, Settings shows its number and the previous rules stay in effect. Each scheme uses its own `rules` in place of **Text to highlight**, leaving that list intact. An empty list matches nothing. A file without `rules` uses the list in Settings. The file name without its extension supplies a missing `name`.
  Each rule has a literal `keyword` or a `regex` and a `color`. Use `#RRGGBB` for a fixed color or a Windows Terminal color name such as `red`, `green` or `brightYellow` to follow the terminal theme. Matching ignores case unless you set `caseSensitive` to `true`. Where rules overlap the last one wins.

![Elio on a Linux desktop: the wallpaper shows through the terminal, and while another program is in front, a notification of the system shows a line with a watched word](docs/screenshots/terminal-look-dark.webp)

![The same window with the light interface and a light terminal theme](docs/screenshots/app-light.webp)

**Finding and reading output**

- **Find in output** (`Ctrl+Shift+F`) searches everything a terminal has printed, history included, as plain text or as a regular expression, with every match on screen marked. Enter goes to the older match, Shift+Enter to the newer one.
- A scrollbar for the history that stays out of the way until there is something to scroll. Dragging a selection past the edge keeps scrolling. A terminal keeps its last 10 000 lines; **Lines of output a terminal keeps to scroll back through** in Settings changes that for terminals opened from then on.
- **Shell marks.** In a shell that marks its commands (OSC 133), **Go to the previous command** and **Go to the next command** (`Ctrl+Shift+Up` / `Ctrl+Shift+Down`) jump from prompt to prompt, and **Copy the last command's output** (`Ctrl+Shift+Y`) copies a whole result. The palette entry **Mark commands in this shell (bash, zsh, PowerShell)** turns marking on for the shell in front, with nothing to install, and has it say which folder it is in as well.
- **The time and the number of each line.** **Show the time each line was written beside it** and **Show the number of each line beside it** in Settings (or **Time beside each line on / off** and **Line numbers on / off** in the palette) put them in a strip to the left of the terminal, for every line in the history. The times are noted all along, so once you turn them on, the lines from before have theirs too. The numbers count from when the terminal was opened or last cleared. The strip is never a part of what you select, copy or save, and it is empty while a program such as an editor has the whole screen.
- **Save output / stop** writes a pane's output to a file as it arrives. A server can do it for every session (**Save the output of every session with this server to a file**, or **Record every session with this server (asciinema)**, in its Advanced section). **Clear screen and history** (`Ctrl+Shift+Delete`, or the terminal's right-click menu) empties a terminal and leaves what is being typed at the prompt; a program that is running in it goes on undisturbed.
- Ctrl+click opens a web address. Links that programs mark as links (OSC 8, as `ls --hyperlink` and many tools write them) work too, whatever text they sit on; holding Ctrl over one shows where it goes before it is clicked, and only `http` and `https` links are opened.
- **Record this terminal (asciinema) / stop**, in the palette or the pane's menu, records what the terminal shows as an asciicast in Elio's logs folder, to play back with `asciinema play` or share. Only output is recorded, never what is typed.

![Find in output with a regular expression: the bar shows 1 of 4 and every matching file name is marked](docs/screenshots/search-dark.webp)

<img src="docs/screenshots/line-times-dark.webp" alt="A deployment's output with the time and the number of each line beside it, so that it shows which step took how long" width="676">

**Typing less**

- **Command suggestions.** While you type, a short list opens under the cursor and the best match is shown dimmed after it. The right arrow accepts, Alt+Up and Alt+Down choose another. Suggestions come from the commands you ran before on that server, from the shell's own history file (and the server's, read once over SSH), and from a set of common commands; what you typed may match in the middle of a command, not only at its start. It can be turned off in Settings.
- **Colors while you type.** The command line is colored as it is typed, the way zsh-syntax-highlighting does it: commands that exist on the path and shell builtins in green, options in cyan, strings in yellow, variables in blue, pipes and redirections in magenta, comments grey, an unclosed quote in red. The colors are the terminal theme's own and nothing is installed on the server: when a connection opens it is asked once, over the same connection, which commands it has on its path. Text the shell has colored itself is left alone, so a shell with its own highlighting is not painted over. Elio follows the line on screen, so the colors stay through Tab, the arrow keys and editing in a shell that marks its prompts (**Mark commands in this shell**); in other shells the line is followed from the first character typed at a prompt, which leaves a line recalled with Up uncolored until Enter. Commands that cannot be found can be shown in red in Settings. That is off by default, because an alias or a function the shell knows is not on the path and would show red as well. **Color the command while it is typed** in Settings turns all of it off.
- **Command history** (`Ctrl+Shift+H`) opens a searchable window of everything you have entered; picking a line sends it to the terminal.
- **Copy on select**, paste with the middle button, and a warning before a multi-line paste runs. **Right click** in Settings has three choices: show the menu (the default), paste, or copy the selection and paste when nothing is selected, as Windows Terminal does. In that last mode a right click on a selection copies it and clears it, and a right click with nothing selected pastes. A program that takes the mouse, such as tmux or vim, still gets the click. `Shift`+right click copies or pastes anyway.
- **Copying in a program.** What a program copies, such as vim or tmux on a server, goes to this device's clipboard (OSC 52), and the line under the terminal says how many characters it was. That is so while the terminal is on screen, and never in one that someone else shares with you. A program can only put text there: one that asks what is on the clipboard gets no answer. **Let programs in a terminal, such as vim or tmux on a server, copy to this device's clipboard** in Settings turns it off.
- **Pasting files and pictures.** Files that are dropped on a terminal of this computer, or pasted into it, have their paths typed, safely quoted for the shell in it. For an SSH terminal they are sent first, over the connection that is open, into a new folder among the server's temporary files that only you can open, and the path there is typed. A picture on the clipboard, such as one of a part of your screen, goes the same way, so a program that runs on the server, an AI tool among them, can be shown it. This works through Mosh and in tmux panes too. Elio asks first above 20 MB, shows how far it has come once it takes a moment, with a button to stop it, and never writes over a file. A folder has to go through the [file browser](#files).

<img src="docs/screenshots/suggestions-dark.webp" alt="After typing git l, the rest of an earlier command is dimmed after the cursor and four choices are listed below" width="560">

<img src="docs/screenshots/paste-files-dark.webp" alt="A terminal on web-1: a picture and a file from this computer were pasted into two commands, which got the paths of both on the server, and the line under the terminal says where the last one was sent" width="676">

**Pictures**

- Programs that speak the Kitty graphics protocol can show images, plots, thumbnails and animations right in the output.
- **Sixel** pictures, which many older and simpler tools write (`img2sixel`, `gnuplot`, `chafa -f sixel`), are shown too: Elio turns each one into the same kind of picture as it arrives. It says so in its answer to a program that asks what the terminal can do, and answers when a program asks for the window's size in pixels. A picture is at most 4096 pixels on a side and about 10 MB once decoded; a larger one is left out.
- The **Kitty keyboard protocol**: programs that ask for it (recent versions of Neovim, Helix, fish and others) are told about key releases and repeats, and can tell Ctrl+I from Tab and Escape from Alt combinations. Not in a Windows console, local or over OpenSSH for Windows, which drops such keys: there they are sent as usual.
- **Take a picture of this terminal** (`Ctrl+Shift+S`, or the pane's right-click menu) saves a sharp PNG of the pane to `Pictures\Elio`, puts it on the clipboard and shows a preview with buttons to copy it again or open its folder.

**Tabs that keep you informed**

- A tab shows what happened while you were elsewhere: a bell, a notification from the running program, a finished task, or its progress as a bar along the tab. On Windows the taskbar button flashes when that happens while you are in another program.
- **Notifications of the system.** While Elio's window is not in front, the same things reach you as a notification of Windows, macOS or Linux under the name of the tab: a bell, a notification from the running program, a line with a word you asked to be told about, a finished task. In a shell that marks its commands (OSC 133), a command that ran for fifteen seconds or longer counts as a finished task, marks its tab and says when it failed. A tab sends at most one notification every five seconds. On Windows a click on the notification brings Elio forward at that tab, and a notification that came while you were away from the computer is still there when you are back. On macOS it shows under the name of Script Editor, and a click does not lead to Elio. On Linux it takes `notify-send` (the package `libnotify-bin` on Debian and Ubuntu, `libnotify` on Fedora and Arch). **Show a system notification for a bell, a finished task or a watched word while Elio is not in front** in Settings turns them off.
- **Tell me when the output shows** in Settings takes words or regular expressions, one per line, such as `BUILD FAILED` or `error:`. A line of output that matches marks its tab and asks for attention the same way. A line written `pattern => text` answers instead: when the pattern shows, even on a question still waiting for an answer such as `Continue? [y/N]`, the text is typed and Enter pressed. It answers a line once, and the same rule at most every two seconds, so output that keeps asking cannot turn it into a loop.
- Tabs name the AI tool running in them: Claude Code, Codex, Antigravity, Gemini, Copilot, Aider or Cursor, found by looking at what the shell is running.
- A shell working inside a git repository carries the repository's name on its tab. **Group tabs by repository** puts tabs of the same repository side by side, and **Keep tabs of the same repository together** in Settings keeps them that way.

**The window**

- **Single instance.** Starting Elio a second time opens a new tab in the window that is already running.
- **Summon key (Windows).** Set a key in Settings and it shows or hides the window from anywhere; optionally the window drops down from the top of the screen. With a summon key set, Elio also sits in the system tray.
- **Shells that outlive the window.** With **Keep local shells running when Elio closes, and pick them up again**, local shells run in a small background process. Closing Elio, or replacing it with a newer version, leaves them running for the next window to pick up exactly where they were.
- **Where everything is.** Settings shows the folder with your servers, saved passwords and settings, and **Open folder** there, or **Open Elio's data folder** in the palette, opens it.
- **Portable mode.** Create a folder named `data` beside the program and Elio keeps everything in it: settings, servers, downloads and logs. Carry it on a USB drive and nothing is left behind on the computer you plug it into. To take along what you already have, copy the program to the drive and the folder that Settings shows beside it, under the name `data`. The saved passwords in it open only for the account that stored them, so another computer asks for them again, unless the vault has [a password that opens it there too](#servers). This is for Elio as it comes in the `.zip` for Windows and the `.tar.gz` for Linux. The AppImage and the Mac app have no place of their own for such a folder: there the variable `ELIO_DATA_DIR` can name one.
- **Updates.** Elio looks for a newer version each time it starts, and every six hours while it runs. When there is one, a line above the terminals says so. **Update and restart** downloads it, checks it and swaps it in, and Elio comes back with your tabs; nothing is installed until you press it. **Check for updates** in the palette asks at once. Where Elio cannot replace itself, as when a package manager installed it or it runs from an AppImage, the line opens the download page instead. Only a release signed with Elio's own release key is installed: see [Security](#security).

<img src="docs/screenshots/settings-dark.webp" alt="The Settings window: font, font size, light interface, ligatures, the cursor's shape, the opacity of the terminal's background and more" width="420">

<img src="docs/screenshots/data-folder-dark.webp" alt="In Settings, the folder with your servers, saved passwords and settings, how to take it along on a USB drive, and two buttons: Open folder, and Save and set a password for the vault" width="402">

### Connections

**SSH**

- Passwords, Ed25519, ECDSA and RSA keys, encrypted keys, OpenSSH certificates, the OpenSSH agent and Pageant (**Use the keys in the SSH agent**).
- **FIDO2 security keys**: log in with a key that never leaves the hardware. On Windows Elio talks to the key through Windows itself; elsewhere such keys work through the SSH agent.
- **Smart cards** work through the SSH agent: hand the card to it once, with OpenSSH as `ssh-add -s` and the path of the card's PKCS#11 module (`ssh-add -s /usr/lib/x86_64-linux-gnu/opensc-pkcs11.so`), and tick **Use the keys in the SSH agent** on the server. The agent asks for the PIN, and the key never leaves the card.
- **Kerberos**: tick **Log in with Kerberos** on the server or its group, under Advanced, and Elio logs in with the ticket this computer already has, from signing in to a Windows domain or from `kinit`, without a password. The address has to be the server's full name in the domain. When there is no ticket, or the server does not take it, Elio goes on with the key or the password, and says why if it has to ask for one. The ticket is not passed on to the server, so you cannot log in further from there with it. Windows, Linux and macOS only; Linux needs the system's Kerberos library (`libgssapi-krb5-2` on Debian and Ubuntu, `krb5-libs` on Fedora).
- Any number of **jump hosts**, each verified on its own. Name them in order under **Jump hosts** in the server's Advanced section.
- **Through a proxy**: SOCKS5 or HTTP CONNECT, with a user name and password if the proxy wants them, under **Connect through** in the server's Advanced section. The server's name goes to the proxy as you typed it, so names only the proxy can look up work. With jump hosts, the proxy leads to the first of them.
- **Through a command** (OpenSSH's ProxyCommand), such as `cloudflared access ssh --hostname %h` or `aws ssm start-session --target %h --document-name AWS-StartSSHSession`: the command runs on this computer and its input and output carry the connection. `%h`, `%p` and `%r` are the server's address, port and user. A server entry can arrive through sync or in a file, so Elio shows the command and asks before it runs it for the first time on each device, and an address or user name that would change what the command does is refused.
- **Environment variables** to send to the server, one `NAME=value` per line in the Advanced section, as OpenSSH's SetEnv does. The server's `AcceptEnv` decides which it takes.
- **One connection for many terminals** (like OpenSSH's ControlMaster): with **Open more terminals to this server over the connection already open** in the Advanced section, a second tab to the server opens at once, without a second login, host key check or one-time code, and the connection closes with the last terminal using it. Port forwards stay with the first terminal; X11 forwarding is not shared.
- **Keep-alive interval** per server, for networks that drop quiet connections sooner than Elio's usual 20 seconds would notice.
- **A server at a glance.** **Show how the server is doing / stop**, in the palette and in an SSH terminal's right-click menu, adds the server's processor use, memory, disk and load to the status line under the terminal you are working in, such as `CPU 12%  ·  Memory 3.1 / 8 GB  ·  Disk 61%  ·  Load 0.42`. Rest the pointer on the line for the three load averages, the disk's sizes and how long the server has been running. The numbers are read every 5 seconds over the connection the terminal already has, without another login, and only while that terminal is in front and Elio's window is the active one. It is off until you turn it on, because reading them runs a command on the server that you did not type, and a server that records commands records that one too. A Linux server gives all four, BusyBox systems included; a Mac or a BSD gives its load and its disk; a Windows server gives nothing, and after one try it is not asked again. Jump hosts on the way are never asked, and neither is anything reached over Mosh, Telnet or a serial line.
- **Terminal type** per server, in the Advanced section: what the server finds in `TERM`, for systems that do not know `xterm-256color`. For SSH, Mosh and Telnet. Over Mosh the server then leaves out its message of the day.
- **Character set of the server**, in the Advanced section, for old systems that do not speak UTF-8: ISO-8859-x, Windows-125x, KOI8-R and KOI8-U, the DOS code pages, GBK, GB18030, Big5, Shift_JIS, EUC-JP, EUC-KR and TIS-620. What the server sends is read in that set and what you type is sent in it; saved output and recordings are UTF-8, and Zmodem transfers pass through untouched. For SSH, Telnet, Raw TCP and serial ports. Someone watching a shared terminal of such a server sees its letters garbled, because sharing passes the server's bytes along as they are.
- **Passwords from a password manager.** Where Elio asks for a password, on a server or an identity, write where your password manager keeps it instead: `op://vault/item/password` for 1Password, `bw://item` (a name or an id) for Bitwarden. The vault keeps only the reference, and the password is fetched through the manager's own command line tool (`op` or `bw`) each time a connection is made, with its own unlocking; a locked Bitwarden asks for its master password once per run and keeps only the session it gives. AI tools connected with `elio --mcp` fetch the same way.
- **One-time codes.** When a server asks for a verification code while you log in, Elio puts the question to you in the server's own words and sends what you type. Or save the key the codes are made from, under **Key for one-time codes** on the server or on an identity: paste the key itself or the `otpauth://` address behind the QR code, and Elio answers by itself. Know what that means: the key then lies in the vault next to the password, so whoever can open the vault has both, and the second step no longer proves that you also have your phone. You choose that server by server; leave the field empty and you are asked each time. The key is never shown again, and it syncs and goes into a backup as saved passwords do. Only time-based codes (TOTP) are made. A code is used once, so a second login within the same half minute waits for the next one. AI tools and commands run on many servers have nobody to ask: for them the key has to be saved, and with it they log in without a question.
- **Local, remote and dynamic (SOCKS5) port forwarding**, one per line under **Port forwards**: `L 8080:localhost:80`, `R 9000:localhost:3000`, `D 1080`. An address to listen on goes in front, and an IPv6 address is written in brackets: `L [::1]:8080:localhost:80`.
- **Port forwards without a terminal.** **Port forwards** in the palette, or the button with two arrows at the bottom of the sidebar, lists every server that has some. Start one, or all of a server's, and they run over a connection of their own, logged in as a terminal to that server would be. With **Reconnect automatically if the connection drops** ticked on the server, a lost connection is got back by itself. A forward runs until you stop it or close Elio, and none starts on its own. The list shows the address each one listens on, and says when other computers on the network can connect to it. While one runs from here, terminals to that server leave it alone.
- **Agent forwarding**, so `git` and `ssh` on the server can use the keys on your computer without those keys ever being copied there.
- **X11 forwarding**: graphical programs on the server open their windows on your screen. The server is only ever given a throwaway cookie, never the real one.
- A **login script** typed line by line after connecting, or a **remote command** that runs instead of the shell.

![A terminal following a web server's log, with the server's processor use, memory, disk and load in the line under it](docs/screenshots/server-status-dark.webp)

<img src="docs/screenshots/login-code-dark.webp" alt="The question a server asks while logging in, in its own words: Verification code, with a field for the answer" width="420">

<img src="docs/screenshots/port-forwards-dark.webp" alt="The Port forwards window: the forwards of two servers, each with the address it listens on and a button to start or stop it" width="525">

**Mosh.** A shell that survives a sleeping laptop, a train tunnel and a change of network. Elio speaks the protocol itself, so nothing needs installing on your side; the server needs `mosh-server`. Tick **Use Mosh** on the server.

**tmux, natively.** Run `tmux -CC` (or `tmux -CC attach`) on a server and its windows become Elio tabs and its panes Elio panes, with Elio's own scrolling, selection and splits. Detach, and they are waiting when you attach again from anywhere. This works over SSH and Telnet and in local shells on macOS and Linux; a local shell on Windows goes through the Windows console, which tmux cannot talk through.

**Local shells.** Found automatically and opened from the terminal button above the server list; the arrow beside it lists them all. **Default local shell** in Settings says which one the button opens, a shell of your own among them. While there is no server or device yet, they are also listed under **This computer** in the sidebar. They are PowerShell, Command Prompt, WSL distributions, Git Bash, Cygwin, MSYS2 and Cmder on Windows; your login shell and the ones in `/etc/shells` elsewhere.

**Shells of your own.** For any other shell, such as TCC or MinGW's Bash, or one of the above with options of its own, choose **Add a shell of your own** under that arrow or in the palette. Give it a name, the command with its arguments, and if you like a starting folder and environment variables. It is in the arrow's menu from then on, and **Edit** and **Delete** in that menu change it or take it away. Tick **Show it in the server list too** to have it among your servers as well, where it can be put into a group and copied like the rest.

<img src="docs/screenshots/own-shells-dark.webp" alt="The menu under the arrow beside the terminal button: the shells found on the computer, below them MinGW Bash and TCC, which the user has added, and at the end Add a shell of your own, Edit and Delete" width="400">

**Docker containers.** **Docker containers** in the palette lists the containers running on this computer and opens a shell in the one you pick.

**Docker containers on a server.** Right-click a saved SSH server and pick **Docker containers…** (or **Docker containers on a server…** in the palette) to list what Docker runs there and open a shell in one of them, over the server's own connection and login. The user it logs in as needs to be allowed to use Docker without sudo; if not, the server's message is shown.

**Kubernetes pods.** **Kubernetes pods** in the palette lists the running pods of the cluster `kubectl` points at and opens a shell in the one you pick, through `kubectl exec` with your own context and login.

**Telnet**, with terminal type and window size negotiation.

**Serial ports**, with baud rate, data bits, parity, stop bits and flow control, line-ending conversion, a hex dump view and **Send hex** in the pane's menu.

**Raw TCP** connects to a serial line through its mapped TCP port. In **Add server**, choose this type, enter the server address and the port assigned to the line, then save and connect from the sidebar. Leaving the name empty uses the address and port. **Advanced** includes automatic reconnect and character encoding. The terminal menu offers **Send hex**.

Set the device to transparent TCP server mode and configure baud rate, framing and flow control there. This connection is unencrypted. It sends no Telnet negotiation, window size or RFC 2217 line settings. Use **Telnet** for a Telnet endpoint. A local library containing Raw TCP entries requires a build that supports them. Keep a separate data folder when using older builds.

**When a link drops.** With **Reconnect automatically if the connection drops** Elio retries on its own. When a connection will not come up, **Diagnose connection** checks it step by step (name lookup, the TCP connection, the SSH banner) and says where it stops.

### Remote desktops

A computer's desktop opens in a pane, next to your terminals: split it, keep it in a tab, save it in a workspace.

![A Linux desktop open in an Elio tab: the server list on the left, and a GNOME desktop with its file manager in the pane](docs/screenshots/desktop-linux-dark.webp)

**Through SSH, with no port to open.** Right-click a server you reach by SSH, or one of your [Localtonet](#localtonet-optional) devices, and choose what to open. The desktop's traffic goes inside the SSH connection, so its port never needs to be open to the network.

| On the other computer | Choose | It needs |
| --- | --- | --- |
| Windows | **Open remote desktop** | Remote Desktop turned on under Settings > System > Remote Desktop. Windows Home does not have it. |
| Linux | **Open remote desktop** | [xrdp](https://github.com/neutrinolabs/xrdp) and a desktop such as GNOME or Xfce. |
| Mac | **Open Mac screen** | macOS 13 or newer, and once, your permission there. For its [login window](#a-macs-login-window), a one-time setup. |
| Any, with a VNC server | **More**, **Open VNC desktop…** | A VNC server such as TigerVNC or x11vnc, and its port: 5900 plus the number of the display. |

- **Only what fits.** Once you have connected to a server, Elio knows which system it runs, and its right-click menu has the usual way to the screen of that system: **Open Mac screen** for a Mac, **Open remote desktop** for the others. Other ways are under **More**, VNC among them. Once you have saved a VNC password for a server, VNC is in the menu itself.
- **The login** is that of the computer itself, asked for the first time and kept in the vault. **Open remote desktop as…** shows it again, with the port, to sign in as someone else.
- **Clipboard and sound** go along: text copied on one computer is pasted on the other. Either can be turned off.
- **Windows' own client.** On Windows, **Open with Windows Remote Desktop** builds the same way through SSH and hands the picture to Windows' Remote Desktop, in a window of its own. Elio's own view does not take video yet, so use this where much moves on the screen. Closing the pane in Elio ends the connection.
- **On Linux**, install xrdp and start it (`sudo systemctl enable --now xrdp`; on Fedora, RHEL and their relatives also install `xrdp-selinux`). Since Elio comes through SSH, xrdp can listen on the computer alone: `port=tcp://127.0.0.1:3389` in `/etc/xrdp/xrdp.ini`. xrdp starts a desktop of its own; for the one that is open on the computer's screen, see [below](#a-linux-computers-own-screen). The screen sharing built into GNOME and KDE is not supported.

**Remote Desktop servers.** A server of type **RDP** is one Elio connects to directly: Network Level Authentication, the server's certificate remembered on first use, a desktop that follows the size of the pane, and on Windows a folder of yours the remote desktop can see.

**Picture, sound and keyboard.** Every Remote Desktop has settings of its own under this name: in the form of an RDP server, in **Open remote desktop as…**, and in the right-click menu of the desktop's tab while it is open. An imported `.rdp` file brings along where its sound plays and whether the clipboard is shared.

- **Quality of the picture**: automatic, everything as on the computer itself, without the wallpaper and animations, or as little as possible for a slow connection.
- **Size of the desktop**: the size of its pane, or a fixed one, which is made smaller here where the pane has less room. An open desktop takes its new size at once.
- **Size of letters and windows**: as on this device, or between 100% and 300%. On a display that enlarges everything, the desktop has as many pixels as its pane has there, so it is sharp, and Windows itself draws its letters and windows that much larger. Windows can do that since 8.1 and Server 2012 R2. xrdp cannot, and its picture is enlarged here.
- **Sound** plays here, on the other computer, or not at all.
- **Keyboard layout**: the one of this device, or another that Windows knows. Windows takes a new layout when you sign in. Programs you left open there keep the old one until you sign out.
- **Copy and paste between this computer and the desktop** can be turned off.

**Ctrl+Alt+Del** never reaches a program, because this computer keeps it for itself. **Send Ctrl+Alt+Del** in the right-click menu of the tab sends it, and so does `Ctrl+Alt+End`, as in Windows' own Remote Desktop.

**Type the clipboard's text**, in the same menu and in the palette, types what you copied on this computer into the desktop key by key. It is for places that take no paste, such as the screen where you sign in, and for VNC servers that do not pass the clipboard on. Elio asks first if the text has more than one line, because every line break is `Enter` there.

<img src="docs/screenshots/desktop-settings-dark.webp" alt="Picture, sound and keyboard for the server office-pc: quality of the picture, size of the desktop, size of letters and windows, sound, keyboard layout, and a box for copying and pasting" width="420">

#### Dropping files on a remote desktop

Drag files or folders onto the picture of a desktop. Where they arrive depends on how the desktop is reached, and a note says it once they are there:

| Desktop | Where the files are |
| --- | --- |
| A Mac's screen, or a desktop opened through SSH | On the Desktop of the SSH login, sent over SFTP |
| A server of type **RDP**, from Elio on Windows | In a drive named **Elio** in that desktop: under This PC on Windows, in `thinclient_drives` with xrdp. It is gone when the connection ends, so copy from it what you want to keep. |
| A server of type **VNC**, or an **RDP** one from another system | Sent over SSH after you agree, if the same address is also saved as an SSH server |

Through SSH, a Remote Desktop that signs in as someone other than the SSH login gets the drive too, where there is one, since that user would not see the login's folders.

**VNC servers.** A server of type **VNC** is one Elio connects to directly, with the server's VNC password. VNC itself is not encrypted: whoever is on the network in between can see the desktop and read what you type. The password is not sent as it is, but someone listening can try to guess it, most servers use only its first eight characters, and nothing proves that the right server is answering. So where the computer has SSH, open its VNC desktop through that. Elio asks before it opens a server that wants no password. Text is copied both ways, files only as described below, and there is no sound. Servers that allow only encrypted VNC logins (VeNCrypt, TLS) are not supported.

![An Xfce desktop over VNC in an Elio pane, above a terminal on the same computer](docs/screenshots/desktop-vnc-dark.webp)

**Copying files over VNC.** VNC itself carries only text. On a Linux desktop with X11 that you open through SSH, with the login of the user whose desktop it is, Elio uses the desktop's own clipboard instead, and files and folders can be copied both ways. Nothing has to be installed there.

- **To the desktop**: copy files on your computer and paste them there with `Ctrl+V` or from a menu. They are sent when you paste them.
- **To your computer**: copy files on the desktop, and Elio brings them here so that they can be pasted. It asks first when they are larger than 20 MB. On a phone they stay where they are.
- **Text** keeps every letter this way. x11vnc, for one, knows only those of Western Europe.

![Files being pasted into the file manager of a Linux desktop: a note in the corner of the desktop says how much of them is there](docs/screenshots/desktop-files-dark.webp)

**A Mac's screen.** Elio sends a small helper to the Mac over SSH and starts it in the session on the Mac's screen; there is nothing to install by hand. The picture comes as H.264 video, the helper listens on the Mac alone behind a one-time token, and it ends with the connection. The first time, turn on **Elio Desktop Host** on the Mac under System Settings > Privacy & Security, both for Screen & System Audio Recording and for Accessibility. Alt is Command and the Windows key is Option. Text is copied both ways; files copied on your computer are sent when you paste them with Command+V (Alt+V), and files dropped on the pane go to the Mac's desktop. A Mac's screen can be opened from Elio on Windows and Android, so far.

Elio connects over TCP. On a slow or distant line the picture lags, and the line's upload speed at the other end counts for the most.

#### A Mac's login window

When nobody is logged in on a Mac, after a restart for example, **Open Mac screen** can show its login window. The first time, Elio says so and has a button that sets this up. It needs the password of an administrator of the Mac, once. After that you log in there from Elio, and your desktop comes in place of the login window.

- **What is put on the Mac**: a copy of Elio's helper in `/Library/Application Support/Elio/login-window`, and `/Library/LaunchAgents/sh.elio.login-window.plist`, which has macOS start it. It runs only while you look at the login window, can only be reached through SSH, and only accounts that are administrators can ask for it.
- **Your permission** has to be there already: open the Mac's screen once while you are logged in on it, and allow the helper what macOS asks about.
- **FileVault**: after a restart, a Mac with FileVault cannot be reached over the network until its disk has been unlocked.
- **To take it away**, run this on the Mac: `sudo rm -rf /Library/LaunchAgents/sh.elio.login-window.plist "/Library/Application Support/Elio/login-window"`

#### A Linux computer's own screen

To go on with the programs you left open at a Linux computer, use x11vnc: it shows the desktop that is on the screen there. It works with X11 and not with Wayland; `echo $XDG_SESSION_TYPE` in a terminal on that desktop says which one it is. These are the steps for Debian, Ubuntu and Linux Mint.

1. Install x11vnc and give it a password. VNC uses the first eight characters.

   ```bash
   sudo apt install x11vnc
   sudo x11vnc -storepasswd /etc/x11vnc.pass
   sudo chmod 600 /etc/x11vnc.pass
   ```

2. Have it start with the computer. Save this as `/etc/systemd/system/x11vnc.service`:

   ```ini
   [Unit]
   Description=x11vnc for the desktop on the screen
   After=display-manager.service

   [Service]
   ExecStart=/usr/bin/x11vnc -display :0 -auth guess -localhost -rfbport 5900 -rfbauth /etc/x11vnc.pass -forever -shared
   Restart=always
   RestartSec=5

   [Install]
   WantedBy=graphical.target
   ```

   and run `sudo systemctl enable --now x11vnc`. With `-localhost` nothing on the network can reach it, only what comes in through SSH. `-shared` lets a second device open the desktop while the first still shows it.

3. In Elio, right-click the server, choose **More**, **Open VNC desktop…** and enter that password and port 5900.

If it does not connect, run `ps -C Xorg -o args` there. It shows the number of the display, such as `:0`, and after `-auth` the file to write in place of `guess`. The screen at the computer shows what you do and is not locked when you leave, so lock it yourself.

### Servers

- A server library with nested groups, tags and search. Right-click a group to add a group inside it, edit it, open all of its servers or run a command on them.
- **Drag into a group.** Drag a server onto a group, or onto any server in it, and a frame shows the group it is about to come into. On a server that is in no group, or below the last row, it is taken out of its own. Ctrl+click selects several servers and Shift+click all of them up to the one clicked, and they are dragged together. **Move to group** in the right-click menu does the same without dragging, with a group made on the spot if you like.
- **Notes.** A server can carry notes of your own: what it is for, whom to ask before restarting it. They show when the pointer rests on the server, the search finds what is written in them, and they go where the server goes: to your other devices with sync, and into a file of exported servers. They are never sent to the server itself, and AI tools and plugins are not shown them.
- **Duplicate** in a server's right-click menu adds a copy of it, saved password included, to change into the next server of its kind.
- **Group defaults.** A group can say what its servers connect with: an identity, a user name, a port, jump hosts, a proxy, the SSH agent, Kerberos, Mosh. A server uses them wherever it sets nothing of its own, groups inside the group inherit them, and the nearest one wins. The server form shows what applies and which group it comes from.
- **The keychain.** An **identity** is a user name with a password or a private key, saved once under **Keychain** (in the sidebar and the palette) and picked on any number of servers or groups. Change it there and every one of them follows. The key is kept in the vault as text, not as a path to a file, so it reaches your other devices through sync.
- **Generate key** in the keychain makes an Ed25519, ECDSA P-256 or RSA 4096 key, with a passphrase if you want one, and shows the public key to copy. **Install on a server…** logs in to the servers you tick the way they log in today, adds the public key to `~/.ssh/authorized_keys` unless it is there already, and then offers to switch those servers to the new identity. A server whose host key is not known yet is left alone.
- **Import servers…** in the palette brings servers in from wherever they already are, and importing twice adds nothing twice:
  - **OpenSSH config** reads `~/.ssh/config`, including `Include`, `ProxyJump`, `ProxyCommand`, `SetEnv`, forwards and `RemoteCommand`, and **PuTTY sessions** brings in what PuTTY has saved.
  - **What other programs have saved**: **WinSCP** sites (on Windows straight from where WinSCP keeps them, anywhere from a `WinSCP.ini`), **FileZilla**'s Site Manager (`sitemanager.xml`, or the file its export writes), **mRemoteNG** connections (`confCons.xml`), **MobaXterm** sessions (`MobaXterm.ini`, or a `.mxtsessions` file it exports) and **Remote Desktop files** (`.rdp`, several at once). Each entry arrives with its name, address, port and user name, with its key file where the program keeps one, and the folders it was kept in become groups. Only what Elio can open is taken: SSH, which is what SFTP and SCP sites run on, Telnet, Remote Desktop and VNC, and from WinSCP and FileZilla also FTP, with the kind of encryption and the folder it opens in. WebDAV, S3 and the rest are left out. Passwords are never read from these files, whether they stand there in the clear or encrypted. An mRemoteNG file saved with full file encryption cannot be read until that is turned off in mRemoteNG and the file saved again. MobaXterm does not document its file, so that import follows what several converters of it agree on. All of these were written against the layout of each program's file and have not yet been tried on files those programs wrote themselves.
  - **Xshell**, **SecureCRT**, **WindTerm**, **FinalShell**, **Electerm** and **Tabby**, each shown in a preview first. For Xshell pick the `.xts` file it exports, or its `Sessions` folder; for SecureCRT the XML that **Export Settings** writes, or its `Sessions` folder; for WindTerm its `user.sessions`; for FinalShell its own folder, the one with `conn` and `sync` in it (with `conn` alone, what was deleted there comes along); for Electerm the bookmarks it exports; for Tabby its `config.yaml`. Folders and groups become groups. SSH and Telnet servers are taken, Remote Desktop from SecureCRT, FinalShell and Electerm, and VNC and FTP from Electerm too. Jump hosts come along from SecureCRT, WindTerm, Electerm and Tabby; proxies, port forwards and login scripts do not. Passwords and keys kept inside these files are not read: a path to a key file is taken, and Xshell and FinalShell have none to give. None of these programs documents its file fully. The imports from Tabby, Electerm, WindTerm and FinalShell have been tried on what those programs wrote themselves; those from Xshell and SecureCRT have not.
  - **An Ansible inventory**, in the INI form or the usual YAML layout: `ansible_host`, `ansible_user`, `ansible_port` and `ansible_ssh_private_key_file` are read, ranges such as `web[01:03].example.com` are expanded, and groups become groups, nested as their `children` are. The YAML reader is deliberately small: a file that uses lists, anchors or anything else it does not read is refused with the line number rather than half understood.
  - **A CSV or TSV file** with a header row: name, host, port, user, group and tags, under the names a spreadsheet is likely to give them.
  - **Cloud accounts**: **DigitalOcean** droplets, with an API token; running **AWS EC2** instances of one region, with an access key; **Hetzner Cloud** servers, **Linode** instances and **Vultr** instances, with an API token or key; and the devices of a **Tailscale** tailnet, with an API access token. Each provider's servers go into a group named after it, addressed by their public IPv4 address where they have one (IPv6 or the private address otherwise; for Tailscale, the MagicDNS name or the 100.x address), with regions, locations and tags kept as tags. The credentials are asked for each time and go to the provider only; tick **Remember in the vault** to keep them there. All of these were written against the providers' documentation and have not yet been tried on real accounts.
  - **Azure** and **Google Cloud** through your own command-line tools, so nothing needs to be registered and Elio is given no credentials: `az` lists the running virtual machines of the subscription it is signed in to (group "Azure / <subscription>", the public address or else the private one, the administrator as the user, the location and tags as tags), and `gcloud` lists the Compute Engine instances of its current project (group "Google Cloud / <project>", the external address or else the internal one, with zone, labels and status as tags). Install the tool and sign in with `az login` or `gcloud auth login` first.
  - **Proxmox VE**, with the server's address and an API token (`user@realm!name` and its secret): the virtual machines and containers that are running and whose address Proxmox knows, from the QEMU guest agent or the container itself, grouped under the server's name; the import says how many it left out. Proxmox usually has a certificate it signed itself, so the first time Elio shows its SHA-256 fingerprint and goes on only if you accept it; the token is not sent before that. Only that certificate is accepted afterwards, and with **Remember in the vault** it is kept with the token.
- **Export servers to a file** and **Import servers from a file** move a library between computers or to a colleague. Passwords and private keys are never in the file: an identity arrives with its name, user name and public key, and an imported server is never attached to an identity that was already here.
- **Import servers** previews MyXterm `sessions.toml`, MobaXterm bookmarks and PuTTY sessions from Windows or an exported `.reg` file. The preview skips matching protocol, address, port and username combinations even after a local rename. Review authentication and routing before connecting.
- **Export SSH sessions** writes direct SSH profiles to a MyXterm TOML file, MobaXterm `.mxtsessions` file or PuTTY Windows registry file. Names, addresses, users and ports travel with them. MyXterm and MobaXterm also retain folders. Credentials, key paths, commands and other advanced settings stay behind. Sessions requiring a proxy or jump host are skipped. Back up existing sessions before replacing MyXterm’s `sessions.toml` or applying a registry file.
- **Export servers as an OpenSSH config file** writes the SSH servers as `Host` blocks, with what their groups give them filled in, so `ssh`, `scp`, `git` and editors reach them by the same names. Add `Include` with the file's path to `~/.ssh/config` to use it. Nothing from the vault goes into it: a server that logs in with an identity's key gets a comment saying so.
- **Host key pinning.** A server's key is shown on first connection, and a changed key stops the connection before any credential is sent.
- **Host certificates.** If the host keys of your servers are signed by a certificate authority, add it under **Certificate authorities** in the palette: paste the `@cert-authority` line as OpenSSH's `known_hosts` has it. A server that matches its host patterns and shows a valid certificate is then trusted without a question. Where a certificate does not count, because it has expired for example, Elio asks about the server's own key as usual and says why. A pattern without a port is for port 22 only, and `@revoked` lines are not supported. An authority is trusted on the device where you added it: sync, backups and exported files leave the list out.
- **The vault.** Passwords and passphrases live in an encrypted vault whose key is held by the operating system. On Windows it can also be put behind Windows Hello (**Ask for Windows Hello before saved passwords are used**). On Linux the key is kept by the desktop's keyring (GNOME Keyring, KWallet, KeePassXC), reached through `secret-tool`: the `libsecret-tools` package, which the `.deb` recommends, or `libsecret` on Fedora and Arch Linux. Without it passwords, the Localtonet sign-in and sync are remembered only until Elio closes, and Elio says what is missing when you type a password, sign in or turn on sync.
- **A password for the vault.** **Set a password for the vault** in the palette locks the vault with a password of your own, of at least eight characters, in place of the system keeping its key. Elio then asks for it each time it starts, and until it is typed nothing the vault holds is used: a server asks for its password as if none were saved. On a Linux system without a keyring it is also what lets the vault keep anything at all. On Windows the vault goes on opening only for your account on that computer, even with the right password. **Open the vault with this password on other computers too** changes that, for an Elio on a USB drive or a copy of its folder. Whoever gets hold of the files can then try passwords on them, so choose a long one. On Linux and macOS a password always opens the vault wherever it is taken. **Change the vault's password** and **Remove the vault's password** are in the palette too. Nobody can recover the password: without it, **Start an empty vault** begins again, and sync, where it carries your passwords, brings them back. It takes the place of Windows Hello rather than joining it, so one is turned off before the other is turned on. An AI tool that starts Elio itself (`elio --mcp`) has no window to ask in, and reaches no server while the vault has a password; tools that reach Elio while it is open work once you have unlocked it.
- **A backup of everything.** **Back up everything to a file** in the palette writes what sync would carry into one file: your servers, groups, snippets, identities, workspaces and the keys your servers are known by, together with the passwords and keys the vault keeps for them, locked with a password you choose (at least ten characters). **Restore from a backup file** adds what such a file holds to what is here: nothing is removed, where both have the same item the one changed last is kept, and a server's key that is already known here is never replaced. Nothing opens the file without its password, and Elio cannot recover it. What belongs to one device stays out of the file: settings, the Localtonet sign-in and the tokens of cloud accounts.
- **Going back to an earlier state.** Elio keeps the state of your servers, groups, snippets, identities, workspaces and saved passwords and keys as it changes: up to thirty from the last day, and the last one of each day for a month. After a mistake, **Go back to an earlier state…** in the palette lists them with what each would bring back, take away and change, and asks before it does anything. What is there at that moment is kept too, so going back can itself be undone, and with sync on your other devices follow. Trusted host keys and settings stay as they are. An earlier state has everything about a server in it, the boxes that let AI tools use it included, and the passwords you have removed since: **Forget the earlier states** in the palette removes them all, and a box in Settings turns the feature off.

<img src="docs/screenshots/move-to-group-dark.webp" alt="Two selected servers, staging-db and staging-web, being dragged onto the group Staging in the server list, with a frame around that group" width="250">

<img src="docs/screenshots/import-dark.webp" alt="The list that Import servers opens, scrolled to FileZilla, mRemoteNG, MobaXterm, Xshell, SecureCRT, WindTerm, FinalShell, Electerm, Tabby and Remote Desktop files" width="560">

<img src="docs/screenshots/saved-password-dark.webp" alt="The Edit server window of web-1 with its saved password shown after a click on the eye" width="420">

<img src="docs/screenshots/vault-password-dark.webp" alt="Setting a password for the vault: what it means, two fields for the new password, and a box to have it open the vault on other computers too" width="420">

<img src="docs/screenshots/earlier-states-dark.webp" alt="Going back to an earlier state: four dates, each with how many servers, snippets, passwords and keys would come back, go or change" width="490">

### Many servers at once

- **Open a group side by side.** Right-click a group and choose **Open all side by side**, or select several servers with Ctrl+click or Shift+click and choose **Open selected side by side**: one tab, one pane each.
- **Workspaces.** **Save this layout as a workspace…** keeps the window's tabs under a name: which servers and local shells, how each tab is split, and the tabs' names, colors and pins. **Open workspace…**, or the workspaces button at the bottom of the sidebar, adds those tabs to the window and connects them as a restored session does. A server deleted since is left out with a note. Workspaces travel to your other devices with sync, like the servers they open.
- **Drag onto a pane.** Drag a server or a local shell from the sidebar onto a terminal. The half of the pane under the pointer lights up, and the new connection opens on that side: left, right, above or below.
- **Broadcast input** (`Ctrl+Shift+B`): type once, reach every pane in the tab, with a red bar across the top for as long as it is on. A pane can be left out from its right-click menu.
- **Snippets** for the commands you run often live at the bottom of the sidebar and in the palette, in folders if you give them one; choosing one types it into the terminal in front. A snippet can have blanks: `git checkout {{branch:main}}` asks for the branch, with `main` already filled in, before it is typed. Only a plain name between the braces is a blank, so `docker ps --format '{{.Names}}'` and other templates are typed as they are. A snippet can be for some servers or groups only: the palette then offers it only in their terminals, and the sidebar says which they are.
- **Run a command on several servers**: tick the servers, enter the command, and read each server's exit code, duration and output in one table. Failed ones can be run again on their own.

![A server dragged from the sidebar over a terminal: the right half of the pane is lit to show where it will open](docs/screenshots/drop-server-dark.webp)

![Broadcast input: a red bar says what you type goes to 4 panes at once, and the same command has run in all four](docs/screenshots/broadcast-dark.webp)

### Files

- A two-pane **SFTP** browser: this computer on one side, the server on the other. Open it with **Open files** on a server, or **Open files beside** to put it next to the terminal you are in. With **Open the file panel beside a new SSH terminal** in Settings it is there as soon as a terminal has logged in.
- **FTP servers**, for web space and for older computers that offer nothing else. A server of type **FTP** opens in the same two panes. **Encryption** in its form says how it is reached: with TLS where the server offers it, always with TLS (FTPS), with TLS from the start (implicit FTPS, port 990), or without. Before a password goes to a server that encrypts nothing, or that shows a certificate nobody vouches for, Elio asks once and remembers the answer; if either changes later, it asks again. Without a user name it logs in as anonymous. The form also has the folder to open first and, for servers that do not write names in UTF-8, their character set. Transfers, the built-in editor, the preview, comparing folders and copying to another server work as over SFTP. What takes a command on the server does not: archives there, searching inside files and working as root. A copy within the server goes through this computer. Where a server has SSH as well, add it as an SSH server, since SFTP is always encrypted.
- **Files that go along with the terminal.** Files opened beside a terminal begin in the folder that terminal is in. The terminal button above the server's list (**Follow the terminal's folder: on / off**) has the list go along from there: after a `cd` in the terminal it shows the new folder. A shell that says which folder it is in (OSC 7), as one does after **Mark commands in this shell**, is taken at its word. For the others Elio asks the server, over the connection that is open, each time the output has come to rest and only while the list is on screen. That runs a command you did not type, so it is off until you turn it on.
- **Search a folder.** `Ctrl+F` (`Cmd+F` on macOS, or the magnifier button) opens a bar over either side's list, and typing keeps only the names that fit, in either case, with what matched in bold. `*` and `?` turn it into a pattern for the whole name (`*.log`, `report-????.pdf`), and the `.*` button reads it as a regular expression instead. The bar says how many of the names fit; `Up` and `Down` choose one, `Enter` opens the folder or goes to the file (nothing is copied by it), and `Esc` closes the bar. A folder of a hundred thousand files is searched away from the window, so typing never stalls it.
- **Search the folders below too.** The button next to `.*` makes the search reach every folder under the one shown, and says where each result was found. Elio asks the server for each folder once, however much is typed afterwards, so refining the search costs nothing more; the search can be stopped at any time by turning the button off or closing the bar, never follows a link, and ends at 200 000 items. `Enter`, or **Show in its folder** in the right-click menu, goes to a result's own folder.
- **Around the list.** Typing letters in the list moves to the name that starts with them. `Ctrl+A` selects all that is shown, so after a search it selects the matches, ready to download or upload. `Ctrl+L` edits the address (`Esc` gives it up) and `F5` or `Ctrl+R` refreshes. `F3` previews, `F4` edits, `F6` moves to the other side, `F7` makes a folder and `F8` or `Del` deletes, where Enter answers the question. With **F5 copies files to the other side, as in Norton Commander (Ctrl+R refreshes)** in Settings, `F5` does that. After a move the originals are deleted only once every file has arrived and none has changed meanwhile. `Ctrl+H` (`Cmd+Shift+.` on macOS) or the eye button leaves hidden files out on both sides. The column the list is in the order of has an arrow, and size and date start with the biggest and the newest.
- **Server to server.** **Open files with another server…** puts a second server on the left instead of this computer, so files and folders copy straight from one to the other. The data streams through Elio as it arrives and is never stored on your disk, with the same queue, resume and safe replace as any other transfer.
- **As another user, and without SFTP.** **Open as another user...** in the right-click menu of a server's list opens the same folder as root, or as any user `sudo` lets you become, to browse, edit, upload and download. Where `sudo` wants a password, the one you logged in with is tried once and then you are asked; what you type is kept until the pane is closed and never saved. A server without SFTP can be worked on the same way: Elio offers it when SFTP cannot be opened. Elio uses plain shell commands for this and not SCP, because they serve the same servers and need nothing but a POSIX shell. A strip above the lists says as whom you are working. Transfers there cannot be paused or resumed, and folders cannot be compared. `doas` is not supported.
- A **transfer queue** with pause, resume, retry, speed and time remaining.
- Transfers as fast as OpenSSH's own `sftp`: requests are streamed without waiting for each answer, over hardware-accelerated AES-GCM.
- Interrupted transfers continue where they stopped, and a half-written file never replaces a good one.
- Drag and drop of files and folders, new folders, rename, delete and permissions. What is dropped on a folder in a list goes into that folder: from the same list it is moved there, from anywhere else it is copied.
- **Edit in place**: open a remote file in your editor and every save is uploaded. If the file changed on the server in the meantime, Elio tells you instead of silently replacing it. With a program named under **Editor for remote files** in Settings, **Edit** and `F4` open a server's file in that program, and **Edit in Elio** in the right-click menu in the built-in one.
- **Double-click as you like.** A double click or `Enter` on a server's file downloads it. **Double-click on a server's file** in Settings can make it edit the file instead, or open it with the program your computer has for it: pictures, PDFs, documents, media and plain text files are opened so, and programs, scripts, web pages and unknown kinds are downloaded as before, so that a server cannot make your computer run something.
- **A built-in editor.** `F4`, or **Edit** in the right-click menu, opens a text file in Elio itself, on this computer or on a server, and on a phone too, where there is no other program to edit in. It has find and replace (plain or regular expression, with every match counted), go to line, undo, auto-indent, word wrap and a text size of your choice. On a phone the toolbar folds into a menu and a row of keys above the keyboard adds Tab and the symbols code needs. Files keep their line endings and byte order mark, `Ctrl+S` saves, a file that changed on the server in the meantime is not overwritten without asking, and leaving with unsaved changes asks first. Files over 2 MB, and files that are not text, are not opened.
- **Preview.** `Space` shows the chosen file without copying it anywhere: text and code, pictures, the names in a folder, or the first bytes of anything else. The arrows in its corner (or `Alt`+`Up` / `Alt`+`Down`) go to the previous or next file in the list, and **Edit** there opens the editor.
- **New file, copy, cut, paste and duplicate.** **New file** (`Ctrl+N`), **Copy** (`Ctrl+C`), **Cut** (`Ctrl+X`), **Paste** (`Ctrl+V`) and **Duplicate** (`Ctrl+D`) work in a folder and between folders of one side, and a copy pasted on the other side is a transfer. A copy that would take the name of something there is named "report copy.txt" instead, and nothing is ever replaced. On a server a copy is made by the server itself when it can be given commands. `Esc` stops a job that is running.
- **Permissions** on several files at once, and on a folder and everything in it, as FileZilla offers them: to everything inside, only to the files, or only to the folders. Links inside are left alone and not followed. On a server that can be given commands, "everything" is one `chmod -R`; otherwise each item is changed in turn, and the ones that could not be changed are listed at the end. On this computer this works on Linux and macOS; Windows has no permissions of this kind.
- **Speed limit.** The button above the transfer list sets a limit in KB a second for downloads and for uploads, shared by all transfers going that way in every file tab and kept for next time. A copy between two servers counts as both, and goes by the lower one.
- **Compare and synchronise.** The compare button over each list (or **Compare folders** in the palette) marks, for the two folders shown, what is only on one side, newer on one side, or differs, with or without the folders below. **Synchronise…** then shows what would be copied in the direction you choose, left to right, right to left or both ways with the newer file winning, with the number of files and their size, and copies nothing until you say so. Copies go through the transfer queue with its safe replace, and nothing is ever deleted.
- **Rename several.** With more than one file chosen, **Rename several...** (`F2`) offers find and replace (regular expressions included), numbering with a pattern, upper and lower case, and text added before or after the name, and shows what each file would be called before anything is renamed. Names that clash, with each other or with something already there, are pointed out and block the rename; swaps and chains are carried out safely.
- **Folders you go to often.** The pin button lists the folders you open most, kept apart for this computer and for each server, with recent ones counting for more. A server's files begin in the folder they were in the last time, unless its form names one to open first or they are opened beside a terminal. The side of this computer begins in the folder it was last in beside that server.
- **Search inside files.** The last button of the search bar looks for words inside the files below the folder, with `Enter`: on a server by running `grep` (or `rg` if it has it), on this computer by reading the files itself. The results show the line that matched, and `Enter` on one goes to the file. It needs a server that can be given commands.
- **Archives.** **Extract here**, **Extract to a new folder** and **Compress...** on a server use `tar`, `unzip` and `zip` there; on this computer Elio makes `.zip`, `.tar` and `.tar.gz` and opens those and `.gz` itself, and never follows a link or a path that leads out of the folder it unpacks into. A zip or a .gz is never unpacked over a file that is there.
- **Zmodem** (`sz` and `rz`) straight in the terminal.
- **Xmodem and Ymodem** for devices that know nothing newer, such as switches, routers and boot loaders. Start the other side first (`rx`, `sx`, `rb`, `sb` or the device's own command), then choose **Xmodem and Ymodem** in the terminal's right-click menu, or type `modem` in the palette. Not through Mosh or a local shell on Windows, because both change what passes through them.

![A terminal in /var/www/shop with the files of the same server beside it: the list shows the same folder, and the button that has it follow the terminal is lit](docs/screenshots/files-follow-dark.webp)

![A terminal on web-1 with the file panel that opened with it: a folder of this computer on top, the home folder of the server below](docs/screenshots/files-beside-dark.webp)

![Two servers side by side in the file browser, with finished server-to-server transfers in the queue below](docs/screenshots/files-two-servers-dark.webp)

![An FTP server named webspace open in the file browser: a project on this computer on the left, /public_html on the right, and below them two uploads under way and one that is finished](docs/screenshots/files-ftp-dark.webp)

![The file browser working as root on web-1 through sudo: a folder of this computer on the left, /etc/nginx/ssl on the right, and two finished uploads below](docs/screenshots/files-as-root-dark.webp)

### Sharing a terminal

Any terminal can be shared with a link and a password. Whoever opens the link in their Elio and knows the password sees the same screen live, and can type into it if you allowed that.

- **To share:** choose **Share this terminal / stop** (view only) or **Share and let others type / stop** from the palette or the pane's right-click menu. The link is copied to the clipboard and a password is shown; give the password another way, by phone or in a different chat. The pane's status line shows how many people are watching.
- **To watch:** choose **Watch a shared terminal** from the palette and enter the link and the password.
- The terminal is shared over the internet through the sync server, with no port opened on your computer and no account needed on either side. If the server cannot be reached, nothing is shared unless you then choose **Share on my network**: Elio asks first, and only on a yes listens on this computer's own network address, where anyone on the same network who has the link and the password can connect to it directly.
- Either way the stream is encrypted from end to end with a key made from the password, so the server in between carries bytes it cannot read, and sharing ends the moment you stop it.
- A different relay can be set under **Server that passes shared terminals along** in Settings.

### Sync

Sync keeps your servers, groups, snippets, workspaces, identities and known host keys the same on every device, and saved passwords and keys too if you leave **Also sync saved passwords** on.

- **End-to-end encrypted.** The key is derived from your password with Argon2id on your device. A recovery key, shown once when sync is started, protects you from a forgotten password. The server stores ciphertext and nothing else.
- **No account needed.** The first device makes a **sync code**; the others take the code and your password.
- **Adding a device takes a code, not the password.** Under **Add another device** the Sync window shows a one-time code and the same thing as a QR code. Type the code on the other device, or on a phone choose **Scan QR code** (the phone's own camera works too), and the device is added without the password being asked: the code carries the key, works once, and lasts ten minutes.
- **Or sign in with Localtonet**, and the account says whose data it is: there is no code to type at all.
- **Changes merge per item**, so editing on two devices at once loses nothing. A device that was switched off catches up the next time it opens.
- **How Elio looks can follow you too.** Tick **Also sync how Elio looks** in the Sync window, on each device that should take part: the terminal's theme and the one for a light system, the light interface, the language, the font and its ligatures, the cursor's shape and whether it blinks, copy on select, what a right click does, keeping the tabs of a repository together, the suggestions and colors of the command line, line wrapping in the editor, hidden files, and the words you have colored. The first device to turn it on gives its settings, a device that turns it on later takes them, and after that the newest change of each setting wins. Sizes, the opacity of the background, shortcuts, the words Elio watches the output for, everything about AI tools and whatever else decides what may run or connect stay on each device, and are never synced.

To turn it on, open **Sync** from the sidebar or the palette. The window asks one question first: **This is my first device**, **I already sync on another device**, or **Sign in with Localtonet first**. The first device chooses a password of at least ten characters and is shown the recovery key once. After that the same window shows the state of sync and offers **Add another device**, **Sync now**, **Change password** and **Turn off on this device**. After signing in with Localtonet, Elio offers to turn sync on for that account. The server address can be your own: see [Running your own sync server](#running-your-own-sync-server).

<img src="docs/screenshots/sync-dark.webp" alt="The Sync window before sync is on: what it does in three lines, and three ways to begin: This is my first device, I already sync on another device, and Sign in with Localtonet first" width="420">

### Localtonet (optional)

[Localtonet](https://localtonet.com) reaches computers behind a router or firewall without opening a port. Elio does everything else on this page without it; signing in only adds your Localtonet devices to the sidebar.

- Run `localtonet --terminal enable` on a computer, press **Sign in with Localtonet** in the sidebar, and approve in the browser after checking that both show the same code. The computer appears in the list with its online state, and connects like any other server, files and [its desktop](#remote-desktops) included.
- **Several accounts** can be signed in at once (**Add another Localtonet account**).
- **Access keys.** Opening a shell on a device takes your approval in the browser each time, or that device's access key. **Get access keys for all devices…** asks Localtonet for a key for every device in one approved step, for one, two, five or ten years, and keeps them in the vault, so connecting no longer asks. A device added later has no key yet: after you approve a connection to it, Elio offers to get the keys. A key can also be entered or deleted for a single device from its right-click menu.
- **Edit** in a device's right-click menu gives it a name of your own and decides whether AI tools may run commands on it (see below). Both are kept on this computer only: Localtonet is not told, and still knows the device by its own name, which is what connecting asks for. Clearing the name goes back to Localtonet's.
- **Not using it?** Turn off **Show Localtonet in the server list** in Settings, and the list has neither the devices nor the button to sign in. It signs nobody out: signing in and connecting to a device are still in the palette.

### For AI tools

Elio has no AI of its own and asks for no account or key with anyone who makes one. It gives the tool you already use a way to your servers: in a column beside the terminals, from a program of its own with `elio --mcp`, or [from elsewhere](#from-elsewhere-such-as-claude-on-the-web).

#### Beside the terminals

`Ctrl+Shift+A`, or the star at the bottom of the sidebar, opens a column with the AI tools that can run in it: Claude Code, Codex and GitHub Copilot, for those that are on this computer. **Start** runs one as its maker ships it, in a terminal of its own, with the account you are signed in with there. Elio tells it about your servers for that run alone and writes nothing into its settings. A phone has no such program to start, so this is there on a computer only.

![A deployment has failed in a terminal on web-1. In the column beside it GitHub Copilot was given what the terminal shows, and a card asks whether it may run tail -n 20 /var/log/shop/error.log on web-1: Do not allow, Allow once, or Allow every command on web-1 until GitHub Copilot ends](docs/screenshots/ai-beside-dark.webp)

- **You are asked before each step.** The tool sees the names and addresses of your servers, and which one the terminal in front is on. Before it runs a command, reads a file, lists a folder, sends or saves a file, or reads that terminal, a card shows exactly what it comes to, with **Do not allow**, **Allow once**, and one button that allows everything of the same kind on that server until the tool ends. The two switches in Settings and the boxes on each server, described further below, are for tools that nobody watches. They do not count here, where you answer yourself.
- **Its commands stay out of your terminals.** They run over the connection of a terminal that is open on that server, beside what you do there, or over a connection of their own that is kept for ten idle minutes. If logging in takes a password, a code or your approval, Elio asks you for it, and the tool does not get to see it. A command may run for ten minutes here.
- **Ask the AI tool about this**, in a terminal's right-click menu and in the palette, puts what is selected there where you write to the tool, or else what the last command printed, or else the last 60 lines. Nothing is sent by it: add your question and press Enter.
- **The folder it works in** is one of Elio's own until you choose another, such as a project of yours. **Go on with the last conversation** picks up what you last talked about there.
- **On this computer** the tool can do what it can in any terminal. Its own settings say what it asks you about there, and Elio's card is about servers and terminals only.

Every command it runs is written to the same log and the same list as those of the tools described next, and the list folds out at the bottom of the column.

#### From a program of its own

Elio is also a [Model Context Protocol](https://modelcontextprotocol.io) server. Point an AI tool that runs outside the window at the command `elio --mcp` and it gets these tools:

| Tool | What it does |
| --- | --- |
| `list_servers` | Lists the servers saved in Elio and your Localtonet devices: name, kind, address, user, group and tags. Never passwords or keys |
| `run_command` | Runs one command over SSH on a saved server or a Localtonet device and returns its exit code and output |
| `read_file` | Reads the first 64 KB of a file on such a server (`head -c`), and is marked read-only for the AI tool |
| `list_directory` | Lists a folder on such a server (`ls -la`), and is marked read-only for the AI tool |
| `upload_file` | Sends one file from this computer to such a server over SFTP, and says how many bytes arrived |
| `download_file` | Saves one file from such a server on this computer over SFTP |

A tool beside the terminals has `read_terminal` as well: the last lines of the terminal in front of you, 200 of them or as many as it asks for, up to 5000. What follows is about tools outside the window.

`read_file` and `list_directory` run as commands too, with the same permissions, limits and log as `run_command`, on servers with a POSIX shell. `run_command` is off until you tick **Let AI tools connected with "elio --mcp" run commands on your servers** in Settings, and then works only on the servers where you have also ticked **AI tools may run commands on this server** (edit the server, under **Advanced**; for a Localtonet device, **Edit** in its right-click menu). Even then it only works on servers you have already connected to from Elio yourself, so that their host key is trusted and their credentials are in the vault. A Localtonet device needs its access key saved in the vault instead, because an AI tool cannot approve a connection in the browser; without one the command is refused, and a key that has lapsed is reported the same way. A saved password that a server has turned down is not sent again for 15 minutes, however often the tool tries, because servers lock an account after a few wrong ones; the tool is told so, and one you save in the meantime is used at once. A command may run for two minutes, and output beyond 64 KB is cut. Every command that is run is written to `mcp-commands.log` in Elio's data folder, with the time, the server and how it ended.

`upload_file` and `download_file` move one file between this computer and a server, over SFTP. They are allowed the same two ways as commands, but apart from them: tick **Let AI tools connected with "elio --mcp" send files from this computer to your servers and save files from them here** in Settings, and then **AI tools may send and receive files on this server** on each server where it should work (edit the server, under **Advanced**, below the box for commands; for a Localtonet device, **Edit** in its right-click menu). Allowing commands does not allow files, and allowing files does not allow commands. As for commands, they only reach servers you have already connected to from Elio yourself, and a Localtonet device needs its access key saved. They reach this computer's own files and not only what is on the server: once they are on, an AI tool can send any file you can read to a server you have allowed, and save a file wherever you can write, so turn them on only for tools you trust with your files. They take only complete paths on this computer (a relative path would depend on where the tool was started, and a network path would make Windows sign in to another computer), never one in Elio's own data folder, where what a tool may do is written down next to your servers and the vault, and never replace a file that is already there unless the call says `overwrite` is true. A file is written under a temporary name and swapped in at the end, so a transfer that fails leaves what was there alone, and asking again picks one that was cut short up where it stopped. A path on the server can start with `~` for the home folder, and a folder (or a path ending in `/`) gets the file under its own name; a path on this computer that is a folder does the same, and folders that are missing are made. One file at a time, up to ten minutes. Each transfer is written to the same log and shown in the same list as a command, as `upload <path> -> <path>` or `download <path> -> <path>`.

With `elio --mcp` the tool runs in a process of its own, but the window you have open tells you about it. A line above the terminals says which command ran on which server, and **Show all** (or **Commands run by AI tools** in the palette) opens the column beside the terminals with a list where every command appears as it starts, with its exit code, how long it took and what it printed. For that list the commands and their output are kept in `mcp-activity.jsonl` in the data folder, at most 32 KB for each command and about 1 MB in all; **Clear** above it deletes the file. The server form says so when you allow a server while the switch in Settings is still off, and can turn that on with it.

![The AI tools column beside a terminal: four commands with the time and the server, three of them with their exit code, duration and what they printed, one failed and shown in red, and the last still running](docs/screenshots/ai-tools-dark.webp)

The quickest way to connect one is **Connect an AI tool** in the palette, or **Save and connect an AI tool…** in Settings. Pick the tool and where it runs, and Elio shows the command or the setting to copy, already filled in, and says which of your servers the tool could work on. It knows Claude Code, Claude (web, desktop and phone), Codex, ChatGPT, Grok Bot, Grok (web and CLI), Cursor, GitHub Copilot, Antigravity CLI and Gemini CLI, and has a general form for others.

For example, for a tool on this computer, with `elio` standing for the full path to the program:

```sh
claude mcp add --scope user elio "--" elio --mcp
codex mcp add elio "--" elio --mcp
grok mcp add elio "--" elio --mcp
agy mcp add elio "--" elio --mcp
gemini mcp add --scope user elio elio --mcp
```

Most other tools take a configuration like this:

```json
{
  "mcpServers": {
    "elio": { "command": "elio", "args": ["--mcp"] }
  }
}
```

#### From elsewhere, such as Claude on the web

An AI tool that runs somewhere else cannot start `elio --mcp` on your device. There are two ways for it to reach the app while that is open, on Android and iOS as well as on a computer. Both are off unless you turn them on in Settings, and both are only a way in. What a tool may do is still decided by the two switches above and the boxes on each server, and the same log and list show what it did.

One box more is needed on each server it should reach: **Also for AI tools that connect from elsewhere, such as Claude on the web**, below the boxes for commands and files. It is off everywhere at first, so a server you allowed for `elio --mcp` is not opened to the internet by turning this on. A tool that connects from elsewhere is told of no other servers.

**Through a server.** Tick **Let AI tools that run elsewhere, such as Claude on the web, reach Elio through a server while it is open**. Elio then connects out to `mcp.elio.sh` and stays connected, so there is no port to open, no tunnel to set up and no account to make. Settings shows the address to give the tool, `https://mcp.elio.sh/mcp/<device>/<secret>`, and whether Elio is connected. **Connect an AI tool** gives it in the form your tool takes. A tool that can send headers gets the address without the secret, and sends `Authorization: Bearer <secret>` instead: addresses end up in logs and histories more easily than headers. A tool that cannot, such as ChatGPT or grok.com, gets the one address with the secret in it.

- **This way is not end-to-end encrypted.** The AI tool speaks HTTPS to the server, and the server passes the messages on over another encrypted connection, so whoever runs the server could read them: the commands, what they print, and what `read_file` returns. Elio's server stores none of it and logs neither the messages nor the addresses, but you have to take our word for that. If you would rather not, run the [sync server](#running-your-own-sync-server) yourself: it does this too, and Elio uses it by itself once you sync with it. Or write another server's address below the switch.
- **The secret** is 64 random characters made on this device and kept in its vault, never synced. Whoever has the address can do whatever you have allowed, so keep it as you would a password. **New secret** replaces it, and the old address stops working at once. The server knows only a hash of it, and turns a request without it away before the device hears of it. Elio checks it again itself.
- **On Android**, a notification shows for as long as this is on, and keeps Elio running when you leave it or turn the screen off. **Turn off** in the notification ends it. After the phone restarts, open Elio once. **iOS** has nothing like it and stops Elio soon after you leave it, so there it works only while Elio is in front.

**Over HTTP, for a tunnel of your own.** Tick **Let AI tools reach Elio over HTTP at an address on this device, for a tunnel of your own**. Settings then shows the port (47900 unless you change it) and the address, `http://127.0.0.1:47900/mcp/<secret>`, with a secret of its own that works the same way. Elio listens only on this device unless you tick **Take connections from other devices on the network too**. It speaks plain HTTP: to reach it from outside, publish the port with a tunnel that gives it an HTTPS address, such as a Localtonet HTTP tunnel to `127.0.0.1:47900`, and give the tool `https://<tunnel address>/mcp/<secret>`.

Both are the protocol's streamable HTTP transport in its plainest form: each message is POSTed and answered as JSON in the same response. There is no event stream to GET and no session. Through a server, an answer that takes longer than ten seconds comes as an event stream instead, if the tool takes those, so that nothing on the way gives up on it.

### Plugins

A plugin is any program that speaks a few JSON messages on its standard input and output, in any language. It adds commands to the palette, and when one runs it can type into the terminal, ask a question, show a note, copy text or open a web page. Plugins never see passwords or keys.

Plugins can also list the saved servers (never their secrets), read what the last command printed, open a server, let the user choose from a list and show a longer text. [docs/plugin-ask-claude](docs/plugin-ask-claude) is one that asks Claude what the output in a terminal means, with your own Anthropic API key: it is a plugin rather than part of Elio so that nothing goes to Anthropic for anyone who has not installed it, and it says how much output would be sent and asks before it sends any.

Each plugin is a folder with a `plugin.json` in it, inside `plugins` in Elio's data folder (`%LOCALAPPDATA%\Elio\plugins` on Windows, `data\plugins` in portable mode). Elio asks before it runs a plugin for the first time, and again if its `plugin.json` changes. The protocol is described in [docs/PLUGINS.md](docs/PLUGINS.md), and a working example is in [docs/plugin-example](docs/plugin-example).

### Languages

The interface is available in 30 languages: Arabic, Bengali, Chinese (Simplified), Czech, Dutch, English, French, German, Greek, Hebrew, Hindi, Indonesian, Italian, Japanese, Korean, Marathi, Persian, Polish, Portuguese, Romanian, Russian, Spanish, Swahili, Swedish, Tamil, Telugu, Turkish, Ukrainian, Urdu and Vietnamese. Elio follows the language of the operating system, and it can be changed in Settings.

### On a phone

The same app runs on Android ([Google Play](https://play.google.com/store/apps/details?id=sh.elio.app)) and iOS with a layout made for a small screen: the terminal fills it, the server list slides in from the side, and a row of keys above the keyboard adds what a phone keyboard lacks: Esc, Tab, Ctrl, Alt, the arrows and the symbols a shell needs. A finger scrolls the history, and two fingers resize the text. A keyboard button in the corner brings the keyboard up or puts it away.

- **Files.** On a screen too narrow for two lists side by side, the file screen puts them one above the other, each with the whole width. Everything in the right-click menu is reached by pressing and holding, and the built-in editor, which is the only editor a phone has, brings up a row of the keys code needs above the keyboard.
- **Connections that stay open.** On Android, Elio keeps running while a terminal, a desktop or a file screen is connected, also with another app in front or the screen off, and shows a notification with the number of connections for as long as it does. **Turn off** in the notification, or **Keep connections open while another app is in front** in Settings, ends that; Android may then stop Elio a while after you leave it. iOS has nothing like it, so there a connection lasts only while Elio is in front, or for as long as Mosh or tmux keep it for you.
- **App lock.** **Lock Elio with this device's fingerprint, face or passcode** in Settings asks for it when the app is opened and when it comes back from the background. On Android a locked Elio is also kept out of screenshots and shown blank in the list of recent apps.
- **Remote desktops.** On Android a finger moves and clicks the pointer, a touchpad can be opened under the desktop, and a row of keys adds Ctrl, Alt and the rest, with Cmd and Option for a Mac's screen.
- **Scan to sync.** **Scan QR code** in the Sync window reads the code another device shows under **Add another device**, and the phone's own camera app opens the same link.

### In a web browser

A running Elio can serve itself to a browser, with the same window: tick **Use Elio in a web browser** in Settings, or run `elio --web` on a server. The web version is downloaded the first time it is turned on. Connections, keys and saved passwords stay with the Elio that serves it. It listens on this computer only until you publish it through a tunnel or a reverse proxy. [What works there, and how to set it up](docs/web.md).

![Elio in a web browser: the server list and a terminal on web-1, under the address the running Elio serves them at](docs/screenshots/web-dark.webp)

## Keyboard shortcuts

Every shortcut can be changed under **Keyboard shortcuts** (`Ctrl+Shift+K`, or the keyboard button at the bottom of the sidebar). A shortcut may be a sequence of presses, written with a space between them, such as `Ctrl+K Ctrl+S`. **Restore defaults** brings these back:

| Action | Default |
| --- | --- |
| Command palette | `Ctrl+Shift+P` |
| Connect to a server | `Ctrl+Shift+T` |
| Open local shell | `Ctrl+Shift+L` |
| Split right | `Ctrl+Shift+D` |
| Split down | `Ctrl+Shift+E` |
| Close pane | `Ctrl+Shift+W` |
| Next tab | `Ctrl+Tab` |
| Previous tab | `Ctrl+Shift+Tab` |
| Turn broadcast input on / off | `Ctrl+Shift+B` |
| Find in output | `Ctrl+Shift+F` |
| Reopen closed tab | `Ctrl+Shift+Z` |
| Last used tab | `Ctrl+Shift+O` |
| Zoom pane in / out | `Ctrl+Shift+M` |
| Clear screen and history | `Ctrl+Shift+Delete` |
| Go to the previous command | `Ctrl+Shift+Up` |
| Go to the next command | `Ctrl+Shift+Down` |
| Copy the last command's output | `Ctrl+Shift+Y` |
| Take a picture of this terminal | `Ctrl+Shift+S` |
| Command history | `Ctrl+Shift+H` |
| AI tools beside the terminals | `Ctrl+Shift+A` |
| Server list on / off | `Ctrl+Shift+J` |
| Next pane | `Ctrl+Shift+OemCloseBrackets` (the `]` key) |
| Previous pane | `Ctrl+Shift+OemOpenBrackets` (the `[` key) |
| Go to tab 1 … Go to tab 8 | `Ctrl+Shift+D1` … `Ctrl+Shift+D8` (the digits) |
| Go to the last tab | `Ctrl+Shift+D9` |
| New window | `Ctrl+Shift+N` |
| Full screen on / off | `F11` |
| Larger text | `Ctrl+OemPlus` (the `+` key) |
| Smaller text | `Ctrl+OemMinus` (the `-` key) |
| Reset text size | `Ctrl+D0` (the `0` key) |
| Settings | `Ctrl+OemComma` (the `,` key) |
| Keyboard shortcuts | `Ctrl+Shift+K` |

On macOS, `Cmd` takes the place of `Ctrl` in all of these except **Next tab** and **Previous tab**. Four more differ there: the panes are `Cmd+]` and `Cmd+[` and the tabs `Cmd+1` to `Cmd+9`, without Shift, which a Mac keeps with the digits for pictures of the screen, full screen is `Ctrl+Cmd+F`, and the server list is `Ctrl+Cmd+S`. Commands without a default key, such as **Group tabs by repository**, are in the palette.

A few keys belong to the terminal itself: the right arrow accepts a suggestion and Alt+Up / Alt+Down choose one, Enter and Shift+Enter move through search matches and Esc closes the search bar, Ctrl+click opens a link, and Ctrl+click and Shift+click in the sidebar select several servers (Cmd+click works there too on a Mac).

<img src="docs/screenshots/shortcuts-dark.webp" alt="The Keyboard shortcuts window, one editable key sequence per command" width="420">

## Security

- The vault is encrypted with AES-GCM and its key is kept by the operating system's own key store.
- On Windows the vault can also be put behind Windows Hello, so saved passwords are only used after a fingerprint, a face or a PIN.
- The vault can instead be locked with a password of your own, which is kept nowhere. Its key is then wrapped under a key made from the password with Argon2id and taken out of the system's key store, so neither the files nor another program running as you opens it before the password is typed. Where that store keeps the key and does not show that it let go of it, because it refuses or does not answer, no password is set at all. Setting a password does not change the vault's key itself: it protects against whoever gets at the files from then on, not against someone who had already taken the key. On Windows the wrapped key stays bound to your account too, unless you choose that the password opens the vault on other computers: then the password alone stands between a copy of the files and what is in them.
- A backup file is locked the way the synced copy is: AES-GCM under a key made from its password with Argon2id. Without the password it shows nothing but its size, and it has no recovery key. Restoring one never replaces the key a server is already known by.
- Earlier states stay on the device, locked with AES-GCM under a random key that the vault keeps and that is in nothing that is synced, backed up or exported. A password you remove stays in the states from before it was removed until they have had their time, or until you forget them. While the vault is locked none is kept or opened. AI tools cannot list them or go back to one.
- Sync is end to end encrypted. The server cannot read what it stores, and without the password or the recovery key nobody can.
- The settings sync can carry are a fixed list of looks and habits. Nothing that decides what may run, what a terminal types by itself or where Elio connects can be changed from another device.
- A shared terminal is encrypted with a key made from its password. The relay in between sees only ciphertext.
- A server's key is pinned on first use. If it ever changes, Elio stops and asks before sending anything.
- Elio asks a server how it is doing only after you turned **Show how the server is doing** on. What the server answers is not trusted: only numbers are taken from it, never text, and an answer that is too long or makes no sense is thrown away.
- A file of servers may come from someone else, so it is not trusted. Settings in a server file that do more than connect are asked about first, passwords are never read from another program's file, and a key file that any of them places on another computer (`\\computer\share\…`) is left out: opening that server would have Windows sign in to the computer named.
- A remote desktop opened through SSH travels inside that connection, after the server's key was checked. A directly reached Remote Desktop server's certificate is pinned on first use, like a host key. The helper for a Mac's screen listens on the Mac's loopback only and needs a token written over SSH.
- A VNC server reached directly is neither encrypted nor able to prove who it is. Through SSH its desktop travels inside that connection, and the VNC server can listen on the computer alone.
- What goes to an FTP server is encrypted with TLS where the server offers it, or always if you say so. Before a password goes to a server that offers none, or whose certificate nobody vouches for, Elio asks, and a server that was encrypted before and is not any more is asked about again.
- The password for `sudo` is given to `sudo` alone, on its input and only when it says that it needs one. The names of files reach the server's shell as quoted arguments, so nothing in a name is run.
- Connections to Localtonet devices go end to end, and the device's key is checked against the one recorded when it was paired.
- The key Elio receives from Localtonet can only list devices and prove your identity to the sync server. It cannot open a shell, and it can be revoked from your Localtonet account at any time.
- Opening a shell on a device takes that device's access key, or your approval in the browser. Elio can fetch an access key for every device in one go, for as long as you choose, and that request too has to be approved in the browser with your second factor. The keys stay in the vault on your computer and can be revoked from each device's page.
- Plugins and AI tools never receive passwords or keys. An AI tool that runs outside the window can run commands only where you allowed it twice, in Settings and on the server, and one that connects from elsewhere only where you allowed that too. One that you started beside the terminals asks you there before each step on a server, unless you allowed it every step of that kind until it ends. What any of them ran is shown in the window and written to a log.
- A program in a terminal, also one on a server, can put text on this device's clipboard while that terminal is on screen, and the line under the terminal says so. It can never read what is there. **Let programs in a terminal, such as vim or tmux on a server, copy to this device's clipboard** in Settings turns it off.
- What you paste into an SSH terminal as a file goes into a folder that is made for it with a random name, and that only the user you logged in as can open.
- On a phone, Elio can be locked behind the device's fingerprint, face or passcode.
- No telemetry. Passwords and keys are never written to logs.
- When Elio closes because of an error, a report is written to its logs folder on your computer and you are told at the next start. An error that did not close it is written there too. Neither is ever sent anywhere.
- The only request Elio makes on its own is a version check: on a computer, each time it starts and every six hours while it runs, it asks GitHub for the latest release and tells you if there is a newer one. Nothing about you or your servers is sent, and **Check for new versions when Elio starts** in Settings turns it off.
- Updates are installed only when you press **Update and restart**, and only if they come from us. Each release carries a manifest (`update.json`) that lists its version and the SHA-256 of every file, signed with ECDSA (P-256) by a key that exists only in the release workflow's secrets. Elio checks the signature against the public keys built into the program ([`update-keys.txt`](src/Elio.Core/update-keys.txt)), the manifest against the version it was told about, and the downloaded file against the manifest, before it replaces anything. A file someone swapped on the releases page, or an older signed release served again, is refused. A copy built without a key in that file never installs anything by itself.

Found a security problem? [SECURITY.md](SECURITY.md) says how to report it privately.

## Privacy

Elio has no telemetry, no analytics, no crash reports sent anywhere (a report of a failure is only written on your own computer) and no account of its own. Your servers, passwords, keys and settings stay on your device. Apart from the servers you connect to, it talks to the network only in these cases:

- **The version check** (computers only): each time Elio starts, and every six hours while it runs, it asks GitHub for the latest release. Nothing about you or your servers is sent, and **Check for new versions when Elio starts** in Settings turns it off.
- **Updating**, when you press **Update and restart**: Elio downloads that release's files from github.com. Nothing about you or your servers is sent.
- **The web version**, when you turn it on: Elio downloads the web version of its own release from github.com. A browser you open it in talks to your Elio only.
- **Sync**, if you turn it on: encrypted on your device first, so the sync server stores ciphertext it cannot read.
- **Shared terminals**, if you share one: encrypted from end to end, passed along by the sync server.
- **Localtonet**, if you sign in, and **cloud imports**, when you run one: the account or token goes to that provider only.
- **AI tools**, if you allow them: they see server names, never passwords or keys. One that you start beside the terminals is its maker's program and talks to its maker with your account there, as it does in any terminal: what you give it or let it read goes there. If you let tools that run elsewhere in through a server, what passes between them and Elio goes through `mcp.elio.sh` or a server of your own, which could read it. Ours does not store or log it.

The full policy, including what the phone apps ask the device for, is at [elio.sh/privacy.html](https://elio.sh/privacy.html) (source: [web/Elio.Web/wwwroot/privacy.html](web/Elio.Web/wwwroot/privacy.html)).

## Code signing policy

Elio's Windows program is signed with a code signing certificate, so that Windows can show who published it. Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

> **Not signed yet.** This is the policy that applies once SignPath Foundation has accepted the project. Until then Windows builds are unsigned, and Windows may warn before it runs one. Every release lists its SHA-256 in `SHA256SUMS`.

- **Committers and reviewers:** the [members of the localtonet organization](https://github.com/orgs/localtonet/people). Every change from someone who is not a committer is reviewed before it is merged.
- **Approvers:** the [owners of the organization](https://github.com/orgs/localtonet/people?query=role%3Aowner). Each release has to be approved by one of them before it is signed.
- **Privacy policy:** see [Privacy](#privacy) above.

Only files built by [the release workflow](.github/workflows/release.yml) from the source in this repository are signed. Elio does not transfer any information to other networked systems unless you turn a feature on, apart from the version check described above.

## Building from source

Elio targets .NET 10.

### 1. Build the terminal engine

libghostty-vt is built from source by `build/native.sh`. The script pins every version, checks every download against its SHA-256, and leaves the libraries in `native/out/<rid>`. Docker is all it needs:

```bash
docker run --rm -v "$PWD:/src" -w /src ruby:3.3 sh build/native.sh win-x64 win-arm64 linux-x64 linux-arm64
```

Android targets also need the Linux NDK in `ANDROID_NDK_HOME`.

The Apple half is built on a Mac, because linking for macOS and iOS needs Apple's SDK. `build/native-apple.sh` uses the same pinned, checksummed sources and needs only the Xcode command line tools:

```bash
sh build/native-apple.sh osx-arm64 osx-x64 ios
```

### 2. Build and run the app

```bash
dotnet run --project src/Elio.Desktop
```

The whole solution, which also needs the `android` and `ios` workloads:

```bash
dotnet build Elio.sln
```

The tests need no workloads and touch neither the network nor your own Elio data; run them with `dotnet test tests/Elio.Tests`.

**The helper for a Mac's screen** is built on a Mac and then carried inside Elio. Without it, a build simply has no **Open Mac screen**. On a Mac with Xcode's command line tools run `sh build/macos-desktop-host.sh out`, put `out/elio-desktop-host.zip` in `build/mac-host/`, and build Elio for Windows or Android. Set `MACOS_SIGN_IDENTITY` to a certificate of yours, or macOS asks for its permissions again after every change.

A single file that runs without .NET installed, with the terminal engine inside it (`win-x64`, `win-arm64`, `linux-x64` or `linux-arm64`):

```bash
dotnet publish src/Elio.Desktop -c Release -r win-x64 -o publish/elio
```

On Linux the file needs the libraries a desktop already has: ICU (`libicu`), fontconfig and X11, and for Remote Desktop also ALSA (`libasound2`).

`build/package-deb.sh` and `build/package-appimage.sh` turn that file into a .deb and an AppImage. The AppImage script downloads appimagetool and the AppImage runtime at pinned versions and checks each against its SHA-256:

```bash
dotnet publish src/Elio.Desktop -c Release -r linux-x64 -o publish/linux
sh build/package-appimage.sh 1.0.0 linux-x64 publish/linux dist
```

On a Mac the same command with `-r osx-arm64` or `-r osx-x64` leaves the program with its libraries beside it, and `build/package-macos.sh` turns that into a signed `Elio.app`:

```bash
dotnet publish src/Elio.Desktop -c Release -r osx-arm64 -o publish/osx
sh build/package-macos.sh 1.0.0 osx-arm64 publish/osx dist
```

The iPhone and iPad app is built on a Mac too, for the simulator or, with a development provisioning profile, for a device:

```bash
dotnet build src/Elio.iOS -c Debug -r iossimulator-arm64
dotnet build src/Elio.iOS -c Release -r ios-arm64 -p:CodesignProvision="<profile name>"
```

A native, ahead-of-time compiled desktop build:

```bash
dotnet publish src/Elio.Desktop -c Release -r win-x64 -p:PublishAot=true -o publish/elio
```

On Windows this needs the Visual Studio C++ build tools.

### Releases

Pushing a tag such as `v1.2.3` runs `.github/workflows/release.yml`, which rebuilds libghostty-vt from source, builds Elio for Windows (x64 and ARM64), Linux (x64 and arm64, each as a tar.gz, a .deb and an AppImage), macOS (Apple silicon and Intel, as `Elio.app`) and Android, and publishes them on the releases page with a `SHA256SUMS` file. The Windows builds carry the helper for a Mac's screen, built first on a Mac and signed with the `MACOS_*` certificate. A tag with a hyphen, such as `v1.2.3-beta.1`, becomes a pre-release. The Android package is signed with the key in the repository's `ANDROID_KEYSTORE_*` secrets, which the workflow file describes. With the same key the workflow makes the bundle for Google Play, which is uploaded there by hand. It is not on the releases page but in a draft release, which only people who can write to the repository see. When the `IOS_*` and `APP_STORE_CONNECT_*` secrets that the workflow file lists are set, the iPhone and iPad app is also signed and sent to TestFlight; without them that step is skipped.

**Updates from inside the app.** A release that copies of Elio can install themselves from also carries `update.json` and `update.json.sig`. The workflow writes them with `build/update-manifest.sh` and signs them with the private key in the repository secret `UPDATE_SIGNING_KEY`; the matching public key is in `src/Elio.Core/update-keys.txt`, built into every copy. Make the key pair once with `sh build/update-key.sh <where to write the private key>`, put the private key in the secret, keep a copy somewhere safe, and commit the public key. Without the secret a release is still published, and copies of Elio only announce it. Only the Windows zips, the macOS zips and the Linux tar.gz files are installed from, each copy from the one built for its own system and processor, so a copy on Windows on ARM takes the ARM64 zip and never the x64 one. A .deb, which belongs to the package manager, an AppImage and the Android package are not installed from: copies installed that way only announce a release. A pre-release is announced to nobody and installed by nobody.

### Environment variables

| Variable | Effect |
| --- | --- |
| `ELIO_DATA_DIR` | Settings, the vault, downloads and logs are kept in this folder |
| `ELIO_LOCALTONET_URL` | The Localtonet address. Defaults to `https://localtonet.com` |
| `ELIO_SYNC_URL` | The sync server offered when sync is first set up |
| `ELIO_MCP_URL` | The server that passes AI tools along when none is written in Settings and you run no sync server of your own |

## Running your own sync server

The server stores only encrypted data in SQLite; the key that decrypts it never reaches it. An app says whose data it is with a sync code: a long random key it made up on the first device, which you type into the others. No account is needed. Signed in with Localtonet, the account says it instead, with a short-lived proof issued for that server's address and nobody else's, and there is no code to carry.

From the repository root:

```bash
docker build -f server/Elio.SyncServer/Dockerfile -t elio-sync .
```

```bash
docker run -d -p 8080:8080 -v elio-sync:/data -e Sync__PublicUrl=https://sync.example.com elio-sync
```

The container listens on plain HTTP on port 8080, so put a reverse proxy with HTTPS in front of it. Then enter the server's address in Elio's Sync window.

**Behind a proxy**, set `Sync__BehindProxy=true` so that request limits count each visitor rather than the proxy; without it everyone shares one allowance, and the server says so in its log when it sees the proxy's header. Also set `Sync__TrustedProxies` to the proxy's address or network, for example `172.17.0.1` or `172.16.0.0/12`, several separated by commas. Then `X-Forwarded-For` is believed only from there. Left empty, it is believed from anyone, so a caller who can reach the container directly can claim any address and get around every limit: in that case make sure nothing reaches the container except through the proxy.

**Disk.** A sync code costs nothing to make up, so the server keeps at most `Sync__MaxVaults` stores of data and refuses to start new ones beyond that. Set `Sync__VaultIdleDays` to have stores that no device has read or written for that many days removed; a device that returns later starts sync again from its own copy.

**Shared terminals.** The same server also passes shared terminals along (turn it off with `Sync__ShareRelay=false`). It only ever sees bytes already encrypted between the two ends. This uses WebSockets on `/v1/share/host` and `/v1/share/join/{id}`, so the reverse proxy must forward the upgrade: for nginx, `proxy_http_version 1.1;`, `proxy_set_header Upgrade $http_upgrade;`, `proxy_set_header Connection "upgrade";`, and turn buffering off for those paths. Caddy and Traefik do this on their own. Set the proxy's read timeout above 30 seconds (for example `proxy_read_timeout 120s;`): the server and the apps send a keep-alive every 30 seconds, so a quiet terminal stays connected as long as the timeout is longer than that. The address of a viewer's request ends in the room id; the server keeps it out of its own log, and you may want to keep it out of the proxy's access log too.

**AI tools from elsewhere.** The server also passes the messages of AI tools on to the Elio they are meant for (turn it off with `Sync__McpRelay=false`), [as described above](#from-elsewhere-such-as-claude-on-the-web). Unlike everything else here, it could read these, so this is the part worth running yourself. It stores nothing about them, and no account is needed. Elio connects to `/v1/mcp/host` with a WebSocket, which needs the same proxy settings as shared terminals, and the tools POST to `/mcp/...`, which has to be reachable from the internet for a tool such as Claude on the web. Turn buffering off there too, and let the proxy take bodies of 1 MB. **The addresses under `/mcp/` end in a secret**: the server keeps them out of its own log, so keep them out of the proxy's access log as well, for example with `access_log off;` in nginx.

| Setting | Meaning |
| --- | --- |
| `Sync__PublicUrl` | Required. The address clients use. Identity proofs are accepted for this address only |
| `Sync__Localtonet` | Where proofs are verified. Defaults to `https://localtonet.com`; leave empty to turn Localtonet sign-in off |
| `Sync__StaticTokens` | For running without Localtonet: `token=account` pairs separated by semicolons |
| `Sync__Database` | The SQLite file. `/data/sync.db` in the container |
| `Sync__MaxBytes` | How much one account may store. The encrypted library and keyring arrive as base64 text, so together they may be up to twice this many characters. Defaults to 4 MB |
| `Sync__MaxVaults` | How many stores of data the server keeps, for everyone together. Defaults to 100000 |
| `Sync__VaultIdleDays` | Stores not read or written for this many days are removed. Defaults to 0, which keeps them for ever |
| `Sync__BehindProxy` | `true` when a reverse proxy is in front and passes `X-Forwarded-For` |
| `Sync__TrustedProxies` | The proxy's addresses or networks, separated by commas. Only these are believed about who a request came from. Empty believes anyone |
| `Sync__AccountsWithoutSignIn` | `false` takes only signed-in accounts and static tokens, no sync codes |
| `Sync__NewAccountsPerDay` | How many new stores one address may start in a day with sync codes. Defaults to 10 |
| `Sync__ShareRelay` | `false` turns off passing shared terminals along |
| `Sync__ShareWithoutAccount` | `false` lets only signed-in accounts share terminals through the server |
| `Sync__ShareRoomsPerAccount` | How many terminals one account may share at a time. Defaults to 4 |
| `Sync__ShareViewersPerRoom` | How many people may watch one shared terminal at a time. Defaults to 16 |
| `Sync__McpRelay` | `false` turns off passing AI tools along |
| `Sync__McpDevicesPerAddress` | How many devices may be connected for AI tools from one address at a time. Defaults to 16 |
| `Sync__McpRequestsPerMinute` | How many requests of AI tools one device may be sent in a minute. Defaults to 120 |
| `Sync__McpBytesPerMinute` | How much may pass between AI tools and one device in a minute, in bytes. Defaults to 16 MB |

## The website

The site at [elio.sh](https://elio.sh) lives in `web/Elio.Web`. It is plain static files with no build step, no dependencies and no tracking. To preview it:

```bash
dotnet run --project web/Elio.Web --urls http://127.0.0.1:5199
```

Publishing it is described in [web/README.md](web/README.md).

## Repository layout

| Folder | Contents |
| --- | --- |
| `src/Elio.Terminal` | The engine binding, terminal sessions, Zmodem, Xmodem and Ymodem |
| `src/Elio.Connections` | SSH, SFTP, FTP, the transfer queue, local shells, Telnet, Raw TCP, serial ports and VNC |
| `src/Elio.Core` | The server library, vault, settings and translations |
| `src/Elio.Rdp` | Remote Desktop sessions, over IronRDP |
| `src/Elio.MacHost` | The helper that shows a Mac's screen, in Swift |
| `src/Elio.Localtonet` | Localtonet sign-in, the device list and connections to devices |
| `src/Elio.Sync` | The end-to-end encrypted sync client |
| `src/Elio.UI` | The interface, shared by every platform |
| `src/Elio.Desktop`, `src/Elio.Android`, `src/Elio.iOS` | The platform heads |
| `server/Elio.SyncServer` | The sync server |
| `web/Elio.Web` | The website |
| `vendor/SSH.NET` | Elio's copy of SSH.NET, with the changes listed in its README |
| `docs` | The plugin protocol, an example plugin and the pictures on this page |
| `tests/Elio.Tests` | The tests, which touch neither the network nor your own Elio data |
| `build` | Scripts that build libghostty-vt and package the Linux and macOS apps |

## Contributing

Issues and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) says how to build and test Elio, add a translation and send a pull request, and everyone taking part follows the [code of conduct](CODE_OF_CONDUCT.md). What changed in each release is in [CHANGELOG.md](CHANGELOG.md), and what is meant to come next in [ROADMAP.md](ROADMAP.md). Translations are plain JSON files in `src/Elio.Core/Languages`, one per language, mapping the English text to the translated one; corrections from native speakers are especially appreciated.

## License

Elio is licensed under the [Apache License 2.0](LICENSE). The bundled JetBrains Mono fonts are under the [SIL Open Font License 1.1](src/Elio.UI/Fonts/OFL.txt).

## Acknowledgements

Elio stands on [libghostty-vt](https://ghostty.org), [Avalonia](https://avaloniaui.net), [SkiaSharp](https://github.com/mono/SkiaSharp), [SSH.NET](https://github.com/sshnet/SSH.NET) and [JetBrains Mono](https://www.jetbrains.com/lp/mono/).
