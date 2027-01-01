# Changelog

What changed in each release of Elio. The newest release is at the top, and what is done but not released yet is under "Unreleased".

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Each release is a tag such as `v0.1.8`, and its files are on the [releases page](https://github.com/localtonet/elio/releases).

## [Unreleased]

### Added

- **MSYS2 environments.** Pick UCRT64, MSYS, CLANG64 or another available environment from the local shell menu on Windows. Each can be saved as the default shell.

### Fixed

- **MSYS2 on Windows.** Elio now finds Bash when you choose a different folder in the MSYS2 installer.

## [0.6.0] - 2026-12-31

### Added

- **Elio in a web browser.** **Use Elio in a web browser** in Settings, or `elio --web` on a server, serves the same window to a browser behind a password. The connections, keys and saved passwords stay with the Elio that serves it. The web version is downloaded the first time it is turned on. [How to set it up](docs/web.md).
- **An API for your own programs.** With a key made by `elio --web --add-api-key`, a program can list, add, change and delete the saved servers, and with `--allow-run` run commands on them. Passwords can be saved through it and are never given back.
- **Import servers** reads the saved sessions of Xshell, SecureCRT, WindTerm, FinalShell, Electerm and Tabby, with their folders and groups, and shows them before adding any. Jump hosts come along from SecureCRT, WindTerm, Electerm and Tabby. Passwords and keys kept inside the files are not read.
- **Files can be dropped on remote desktops**: on RDP and VNC as well as on a Mac's screen, in the desktop app and in the browser. Through SSH they go to the desktop's own Desktop folder. A server of type RDP opened from Windows shows them in a drive named **Elio**. [Where they arrive](README.md#dropping-files-on-a-remote-desktop).
- **The file panel can open with the terminal.** With **Open the file panel beside a new SSH terminal** in Settings, a server's files are there as soon as its terminal has logged in.
- A **Double-click on a server's file** choice in Settings: download as before, edit, or open with the program the computer has for that kind of file. Programs, scripts and unknown kinds are never opened that way.
- **Saved passwords can be read back.** The server editor has a **Password (saved for this server)** field, which holds the passphrase instead where the server has a key file, and every password box has an eye that shows what is in it. In the server editor and in a keychain identity the eye also shows the saved secret, to whoever has Elio open with the vault unlocked. In a browser saved secrets are not shown: they stay on the computer that runs Elio.

### Fixed

- On Windows, `Escape` and other keys now reach terminal programs that turn on the Kitty keyboard protocol, such as AI coding tools and editors, also over OpenSSH for Windows and in a shared terminal. Windows drops the codes of that protocol, so keys are sent there as they always were.
- **Edit** and `F4` in the file panel now open a server's file in the program named under **Editor for remote files**. They opened the built-in editor, which is now **Edit in Elio** in the right-click menu while a program is named.
- A finger works in programs that take the whole screen or the mouse, such as Claude Code, Codex, vim or less: a swipe scrolls them and a tap clicks where they ask for the mouse.
- Scrolling through the history did nothing on 32 bit Android phones.
- On Linux and macOS a server's file could not be opened in another program: Elio answered that its folder “can be opened by other users of this computer”.

## [0.5.5] - 2026-12-29

### Added

- Preview sessions from MyXterm, PuTTY and MobaXterm before importing and export direct SSH sessions to these clients without keys or passwords.
- **Output highlighting** in Settings can color the text that matches a rule. The background stays the default.
- **Import a highlight scheme** in the command palette adds a JSON file with its own colors, keywords and regular expressions to **Output highlighting**.
- A **Right click** choice in Settings, with **Copy the selection, or paste when nothing is selected**. It works as in Windows Terminal: a right click on a selection copies it and clears it, and a right click with nothing selected pastes. It works with or without **Copy on select**. Programs that take the mouse, such as tmux or vim, still get the click. **Paste with right click** is now part of this choice, and nothing changes for the settings you have.

### Fixed

- Spanish translations now stay consistent in tone and wording, fixing mistakes in certificate authority help, exit codes, tmux messages, Mac screen setup, and file extraction notices.

## [0.5.4] - 2026-12-28

### Added

- The edge of the server list can be dragged to make the list wider or narrower. A double click on it brings the usual width back.
- **Show Localtonet in the server list** in Settings. Turned off, the list has neither the Localtonet devices nor the button to sign in. It is on unless you turn it off.
- The bottom of the server list says who makes Elio, with a link to [localtonet.com](https://localtonet.com).

### Changed

- The files of a server open in the folder they were in the last time, also in a new tab. Only a tab that was brought back did that before. The folder an FTP server is set to open first still goes before it.

### Fixed

- On Linux, keys such as ü, ö and ä on a German keyboard arrived as `[`, `;` and `'` in programs that use the Kitty keyboard protocol, such as Claude Code.

## [0.5.3] - 2026-12-28

### Added

- More keys in the list of files: `F3` previews, `F6` moves to the other side, `F8` deletes and `Ctrl+R` refreshes. With **F5 copies files to the other side, as in Norton Commander (Ctrl+R refreshes)** in Settings, `F5` copies what is selected.
- Files can be dragged onto a folder in a list of files. From the same list they are moved into it. From the other side, or from another program, they are copied into it, where they used to go into the folder shown.
- Terminals and lists of files on SSH servers come back in the folder they were in, after a restart, with **Reopen closed tab** and in saved workspaces. For a terminal Elio types the `cd`, unless you began to type first.
- **Move pane to new tab**, in the right-click menu of a terminal or a tab and in the palette, takes a pane out of a split and gives it a tab of its own. Its connection, the program in it and its scrollback stay.

### Changed

- When files are to be deleted, Enter answers the question. The mouse was needed before.

### Fixed

- After a restart the tab that was in front is in front again. It was always the last one.
- On Windows, saving no longer fails when another program, such as a virus scanner or a backup, has Elio's file open for a moment. What was being saved was lost then.
- **Tell me when the output shows** could miss a line while the computer was busy with something else.
- An upload to an FTP server that broke off and was taken up again could leave a wrong file there and count as done, if the server was still writing down what it had of the first attempt. Elio waits for that now.
- Sending a file with Xmodem or Ymodem over a slow line could end with "The other side cancelled the transfer." when a block was lost after another had been sent twice.
- When a VNC server stopped taking what was typed, the desktop could close as if the server had ended it. It says that the server stopped answering now.
- What a server prints the moment you connect could be missing from a saved output or a recording, and **Tell me when the output shows** could miss it.
- Closing a terminal on Windows could end a script in PowerShell or `cmd` without asking. It happened while the script waited for a slow file or network folder, or for the terminal to take its output.

## [0.5.2] - 2026-12-27

### Added

- **Open Mac screen** works on a Mac where nobody is logged in: it shows the login window, and the desktop once you have logged in. Elio offers to set this up the first time, which needs the password of an administrator of the Mac. It used to say that somebody has to be logged in on the Mac's screen.
- **Default local shell** in Settings: which shell the terminal button, **Local shell** on the first page and Ctrl+Shift+L open. It can be one that Elio found or one that you added.
- **Close a terminal when its shell ends, for example with exit or Ctrl+D** in Settings. It is off unless you turn it on. A connection that broke stays, and so does a shell that ended as soon as it began.
- The release workflow also makes the bundle for Google Play. It keeps it in a draft release, which only the maintainers see.

### Changed

- The right-click menu of a server has only the usual way to the screen of its system: **Open Mac screen** for a Mac, **Open remote desktop** for the others. The rest is under **More**, VNC among them, and a Mac no longer has Remote Desktop at all. Elio learns the system the first time you connect. VNC stays in the menu itself where you have saved its password.
- When a shell or connection in the terminal you type in ends, Enter presses **Reopen** or **Reconnect**. It took the mouse before.

### Fixed

- Ctrl+C, Ctrl+Z and Ctrl+\ did nothing to a program in a local shell on a Mac, and what ran there went on after its tab was closed.

## [0.5.1] - 2026-12-26

### Added

- Files and folders can be copied and pasted on a Linux desktop that you open over VNC, both ways. It has to be a desktop with X11, opened through SSH with the login of its user. Nothing has to be installed there.
- **Open Mac screen** on Android, where only Elio on Windows had it. A finger moves and clicks the pointer, two fingers enlarge the picture, the touchpad works as on any other desktop, and the row of keys has Cmd and Option.
- The file browser remembers which folder of this computer was last open beside each server, and begins there the next time. It always began in your home folder.
- On a Mac, the menu under Elio's name has **About Elio**, **Check for updates** and **Settings**. It was called "Avalonia Application" and told about Avalonia, which Elio is built with.
- **Type the clipboard's text**, in the right-click menu of a desktop's tab and in the palette, types what you copied into the desktop key by key. It is for places that take no paste, such as the screen where you sign in, and for VNC servers that do not pass the clipboard on.

### Changed

- The README says how to open the desktop that is on a Linux computer's own screen, with x11vnc through SSH.
- **Open remote desktop** on a Mac says that Macs do not use Remote Desktop and has a button that opens the Mac's screen instead. It showed an error that did not say what was wrong.
- A shell of your own is no longer added to the servers as well. It is in the menu beside the button for local shells, which has **Edit** and **Delete** for it now, and in the palette. Tick **Show it in the server list too** in its form to have it there, or take the tick away for one you added before.
- The settings of a Remote Desktop say when Windows takes another keyboard layout: when you sign in, and not in a session that was left open.
- Elio looks for a newer version each time it starts, and every six hours while it runs. A start used to count for nothing if Elio had asked in the six hours before, so somebody who started it again right after a release did not hear of it.

### Fixed

- Cancelling a command in the very moment it ended by itself, or resizing a terminal just as its shell ended, could make the server close the whole connection, with every terminal and file panel that shared it.
- With X11 forwarding, all of Elio could close when a terminal was closed or lost its connection, or when a program on the server ended or hung, while this computer's display still had something to send to that program.
- On Android, letters typed in a terminal or on a remote desktop came more than once with some keyboards: "az" arrived as "aazaz". Keyboards there write the whole word again with every letter, and Elio sends only what is new in it now.
- Enter on a phone's keyboard put the keyboard away after each command.
- On Android, the keyboard offered the passwords typed in Elio's own forms as words to choose from.
- On Android, a keyboard that was put away on a remote desktop came back with the next tap.
- The form that asks for the vault's password stays up until the vault is open. A slow phone needs ten seconds for that, and a server that was opened meanwhile asked for the password that was saved for it.
- Android 8 and older were offered the phone's own shell, which Elio can only start on Android 9 and newer.
- On a Mac, a shell of the computer itself was not told the language when Elio was opened from the Dock. Letters such as ğ, ü and ş disappeared as they were typed in bash.
- In a Remote Desktop, a shortcut that Elio or this computer takes for itself, such as `Alt+Tab`, or `Cmd+Q` on a Mac, opened the Start menu or a program's menu there as well.
- Text copied here was often missing on a desktop shown by x11vnc: it loses what it is sent in its first seconds, and **Paste** stayed grey in the menus of some programs. Letters such as ğ, € and 你 did not arrive at all.
- On a Mac and on a phone, files could not be listed or copied over FTPS with servers that want each connection for a file to go on with the session of the login. vsftpd, ProFTPD and FileZilla Server want that unless they are told otherwise.
- Such a server forgets a session after a while, or when a copy is stopped halfway. Elio took it for one that it cannot work with, and logs in again now.
- Names on an FTP server were wrong, or not accepted, when its greeting or its messages were written in another character set than the names.
- Files of 1 MB and more could not be sent to FTP servers that take no other command between the old and the new name of a file.
- Some FTP servers have a size for folders too, and Elio took those folders for files.
- A copy to another server that was cut short could not be taken up again where it came from an FTP server that only sends whole files.
- The menu of a file on an FTP server had two lines on top of each other.
- When a folder could not be opened while the files of the one before were still being put in order, the reason disappeared again at once.
- On a Linux without the ALSA sound library, a Remote Desktop did not open and showed a long message about files that cannot be loaded. It says which package is missing now, and the `.deb` recommends that package.
- On a Linux whose sound settings cannot be read, opening a Remote Desktop closed Elio. The desktop opens without sound now.
- On a Linux without a keyring, or without `secret-tool`, the Localtonet sign-in and sync were gone after a restart, and nothing had said so. Elio says it before you sign in and in the sync window now, with what to install.
- A Remote Desktop that the other side closed said "stream ended before the PDU was complete". It says that the other side closed the connection.

## [0.5.0] - 2026-12-26

### Added

- **AI tools beside the terminals** (`Ctrl+Shift+A`, or the star at the bottom of the sidebar) runs Claude Code, Codex or GitHub Copilot, whichever you have on the computer, in a column of Elio's window, with the account you are signed in with there. The tool can work on your servers from the start. Elio asks you before each step and shows exactly what it comes to, and you allow it once, or everything of that kind on that server until the tool ends.
- **Ask the AI tool about this** in the palette and in a terminal's right-click menu puts what is selected there, or what the last command printed, where you write to that tool. It is sent when you press Enter and not before.
- Pictures and files that are pasted or dropped into an SSH terminal are sent to the server first, into a new folder there that only you can open, and their path on the server is typed. So a program that runs there, an AI tool among them, can be shown a picture from this device's clipboard. Dropping a file used to type its path on this computer, which a server can do nothing with. In a terminal of the computer itself a pasted picture is saved as a file and its path typed.
- What a program in a terminal copies, such as vim or tmux on a server, goes to this device's clipboard (OSC 52), as long as that terminal is on screen. No program is ever told what is on the clipboard. **Let programs in a terminal, such as vim or tmux on a server, copy to this device's clipboard** in Settings turns it off.
- Files opened beside a terminal begin in the folder that terminal is in, and a button above the server's list has them go along when the terminal goes to another one.
- **FTP servers**, for web space and for older computers that offer nothing else. A server of type **FTP** opens in the file browser, with this computer on one side and the server on the other, over FTP or FTPS. **Encryption** in its form says whether TLS is used where the server offers it, always, from the start (port 990) or not at all. Elio asks before a password goes to a server that encrypts nothing, or that shows a certificate nobody vouches for. The imports from WinSCP and FileZilla bring FTP sites along now.
- **Picture, sound and keyboard** for each Remote Desktop: the quality of its picture, down to as little as a slow connection can take, the size of the desktop and of the letters and windows on it, where its sound plays, its keyboard layout, and whether it shares the clipboard. These are in the form of an RDP server, in **Open remote desktop as…** and in the right-click menu of the desktop's tab. An imported `.rdp` file brings its sound and clipboard along.
- **Send Ctrl+Alt+Del** in the right-click menu of a remote desktop's tab. `Ctrl+Alt+End` does the same.
- **Time beside each line on / off** and **Line numbers on / off** in the palette, and two boxes in Settings, show beside each line of a terminal when it was written and which one it is. Lines that came before it was turned on have their time too.
- **Connect an AI tool** has the commands for Antigravity CLI, to which Google has moved most people who used Gemini CLI, and a tab it runs in is named after it. Gemini CLI stays in the list for the organizations and the paid API keys that can still use it.
- The server list can be hidden, which gives its room to the terminals: with the button at its top, `Ctrl+Shift+J` (`Ctrl+Cmd+S` on a Mac) or **Server list on / off** in the palette. The same button at the left of the tabs brings it back. Elio starts with the list hidden if it was when you closed it.
- Settings shows the folder with your servers, saved passwords and settings, and says how to take it along on a USB drive. **Open folder** there and **Open Elio's data folder** in the palette open it.
- **Open the vault with this password on other computers too**, where a password for the vault is set on Windows. The vault opens wherever Elio's data folder is taken then, and not only for your account on this computer, as it always did on Linux and macOS. Elio 0.4.0 and older cannot open such a vault on Windows, so turn this off before you go back to one of them.
- Servers can be dragged into a group in the server list, or out of theirs, and a frame shows which group they would come into. Several that are selected go together, and Shift+click selects all of them up to the one that is clicked. **Move to group** in the right-click menu does the same without dragging.
- An arrow beside the button for a local shell lists all the shells of the computer, and with them those you have added yourself. **Add a shell of your own** in that menu and in the palette adds one, with a command, a starting folder and environment variables of its own. The others could only be found with a right click on the button, and your own only among the servers.

### Changed

- Elio's window opens where it was closed and as large as it was, filling the screen if it did. Where the screen it stood on is gone, it opens on one that is there.
- **Commands run by AI tools** is a list in the column the tools run in now. Beside a tool it is folded away under it.
- **Mark commands in this shell** also has the shell say which folder it is in (OSC 7).
- **Clear screen and history** is in a terminal's right-click menu too.

### Fixed

- **Clear screen and history** left `^L` behind in the Command Prompt of Windows, which has no key for drawing its prompt again. While a program was running, the shell came upon that key when the program had ended and cleared the screen a second time, with the last lines of the program on it. A device on a serial port was sent the key as well, and is sent nothing now.
- On a display that enlarges everything, a Remote Desktop was a small picture made larger, and blurred. It has as many pixels as its pane has now, and Windows draws its letters and windows as large as this computer does.
- A remote desktop a little smaller than its pane, as those of `xrdp` nearly always are, was stretched to fill it and lost its sharpness. It is shown as it is now, with a narrow margin.
- On Windows, a Remote Desktop was told the keyboard layout of the region this computer is set to, and not the one its keyboard has. On a computer set to English with a German keyboard, some keys typed another letter.
- What a Remote Desktop sent for the clipboard or the sound while its size was changing was lost.
- When Elio was closed while it asked for the vault's password at its start, the tabs of last time were forgotten.
- A data folder that was used on another Windows computer had lost its saved passwords when it came back. They open again on the computer they were saved on.
- After a transfer, a window with files in it took five seconds to close.
- A terminal could keep some hundreds of lines fewer than **Lines of output a terminal keeps to scroll back through** says. It keeps at least that many now.
- A local shell that went on while Elio was closed is picked up again without the bells, notifications, automatic answers and file transfers of what it had printed until then. All of them came a second time. The keyboard mode a program in it had asked for is no longer lost either.
- In Arabic, Hebrew, Persian and Urdu the window's own buttons, such as the one that closes it, lay over Elio's name.
- In the same languages, the full stop at the end of a sentence stood on the wrong side of a name or a number before it, and a path in a form had its first slash at its end.
- On a Mac, a shell of the computer itself did not know the size of its terminal until the window changed its size. Programs in it took it to be 80 by 24, and their lines could wrap in the wrong place. It knows the size from the start now.
- On the touchpad a phone shows under a remote desktop, a button stays down for as long as a finger is on it, whatever another finger does on the pad. A short touch on the pad used to let go of the button, and of the window that was being moved with it. A finger that slides on the button it holds now moves the pointer too, so one finger is enough to drag.
- A finger that rested on that touchpad for a moment, which is a right click, had to be lifted before it could move the pointer again. It can go on now.
- When Android ended a touch half way, for a gesture of its own, because the screen turned or because another app came up, the pointer of a remote desktop could stop for good, and the button that was held could stay down. The button is let go of now and the pointer goes on, and Android's swipe back no longer starts on the touchpad.
- In Arabic, Hebrew and Persian the touchpad moved the pointer left when the finger went right, and had its two buttons the wrong way round.
- Elio no longer says at its start that it closed unexpectedly when it had not. Closing a Remote Desktop pane, or giving up while one was connecting, could leave an error behind that was taken for a crash. An error that does not close Elio is now written to a file of its own in the logs folder, `error-….log`, and only a real crash is told about.

## [0.4.0] - 2026-12-24

### Added

- **Back up everything to a file** and **Restore from a backup file** in the palette: servers, groups, snippets, identities, workspaces, trusted host keys and the vault's passwords and keys in one file, locked with a password of your own. Restoring adds to what is there and removes nothing.
- Color themes of your own: **Import a color theme** in the palette reads theme files made for Ghostty, Kitty, iTerm2, Windows Terminal and Alacritty.
- **Font** in Settings shows the terminal in any fixed-width font installed on the computer.
- **Lines of output a terminal keeps to scroll back through** in Settings. It was fixed at 10 000.
- **Import servers…** takes what other programs have saved: WinSCP sites, FileZilla's Site Manager, mRemoteNG connections, MobaXterm sessions and Remote Desktop (`.rdp`) files, desktops over VNC among them. Folders become groups, and passwords are never read from these files.
- Notes on a server, shown when the pointer rests on it and found by the search.
- **Duplicate** in a server's right-click menu makes a copy of it, saved password included.
- Shortcuts for **Next pane** and **Previous pane** (`Ctrl+Shift+]` and `Ctrl+Shift+[`), for going to a tab by its place (`Ctrl+Shift+1` to `Ctrl+Shift+9`), for **New window** (`Ctrl+Shift+N`) and for **Full screen on / off** (`F11`).
- On Android, connections stay open while another app is in front or the screen is off, and a notification shows for as long as they do. **Keep connections open while another app is in front** in Settings turns this off.
- A [roadmap](ROADMAP.md) of what is meant to come next.
- **Set a password for the vault** in the palette locks the saved passwords and keys with a password of your own. Elio asks for it at each start, and on a Linux system without a keyring it is what lets passwords be saved at all. Elio 0.3.0 and older cannot open such a vault, so remove the password before you go back to one of them.
- **Also sync how Elio looks** in the Sync window: the theme, the font, the language and a few habits of the terminal follow you to your other devices. Sizes, shortcuts and everything about security and AI tools stay on each device.
- Notifications of Windows, macOS and Linux: while Elio is not in front, a bell, a notification from the running program, a line with a watched word or a finished task shows as a notification of the system under the tab's name. On Windows a click brings Elio forward at that tab. On Linux this takes `notify-send`. **Show a system notification for a bell, a finished task or a watched word while Elio is not in front** in Settings turns them off.
- A command that ran for fifteen seconds or longer marks its tab when it ends, and says when it failed, in a shell that marks its commands.
- **Show how the server is doing / stop** in the palette and in an SSH terminal's menu: the status line under the terminal in front shows the server's processor use, memory, disk and load, read every 5 seconds over the connection already open, with the load averages, the disk's sizes and the uptime in its tooltip. It is off until you turn it on, since reading the numbers runs a command on the server that you did not type.
- **Cursor shape** (block, bar or underline) and **Blink the cursor** in Settings. A program that asks for a cursor of its own still gets it.
- **Opacity of the terminal's background** in Settings, on a computer: below 100 percent, what is behind the window shows through the terminal's background. Text, pictures and the cursor stay solid.
- A **terminal type** for each server (SSH, Mosh and Telnet), for systems that do not know `xterm-256color`.
- A **character set** for each server (SSH, Telnet and serial ports), for old systems that do not speak UTF-8, such as ISO-8859-2, Windows-1251, KOI8-R, GBK, Big5 or Shift_JIS.
- **Port forwards** in the palette and at the bottom of the sidebar: a list to start and stop the port forwards of your servers from, without a terminal open. A dropped connection is got back as a terminal's is, and closing Elio asks first while forwards run.
- One-time codes at login. Elio puts a server's question for a verification code to you, or answers it by itself with a key you save with the server or an identity (**Key for one-time codes**). The key is kept in the vault next to the password, which is your choice for each server.
- **Log in with Kerberos** on a server or a group, under Advanced: the ticket of your Windows domain, or the one from `kinit`, logs you in without a password.
- **Certificate authorities** in the palette: paste an OpenSSH `@cert-authority` line, and servers with a host certificate signed by that authority are trusted without a question.
- **Diagnose connection** shows the server's host key, and what its certificate comes to.
- **Go back to an earlier state…** in the palette brings back servers, groups, snippets, identities, workspaces and saved passwords and keys as they were before a mistake, and with sync on, on all your devices. Elio keeps these states on the device, locked with the vault: up to thirty from the last day, and one for each day of the last month. **Forget the earlier states** removes them, and a box in Settings turns this off.
- Desktops over VNC in a pane: a server of type **VNC**, or **Open VNC desktop…** on a server reached by SSH and on a Localtonet device. Elio asks before opening a server that wants no password.
- **Open as another user...** in the menu of a server's file list works on files as root or another user through `sudo`, with uploads, downloads and the built-in editor.
- The files of a server without SFTP can be worked on through its own shell commands. Elio offers it when SFTP cannot be opened.
- **Xmodem and Ymodem** send and receive files with devices that know nothing newer, such as switches, routers and boot loaders: over SSH, Telnet and serial lines, in tmux windows, and in local shells on Linux and macOS. Start the other side first, then choose **Xmodem and Ymodem** in the terminal's right-click menu or in the palette.

### Changed

- Closing a window that has connections open, or a program running in a local shell, asks first, and so does quitting from the menu on a Mac. **Ask before closing a window that has connections open or programs running** in Settings turns the question off. A window with transfers running or unsaved changes in the editor now asks as well, as closing its tab always did.
- A key file that an imported file of servers places on another computer (`\\computer\share\…`) is no longer taken over with the server. Opening such a server would have had Windows sign in to that computer.
- The note shown under a terminal for a notification from the running program is one clean line now: line breaks and control characters in it become spaces, and a long one is cut at 120 characters.
- A server that asks for a one-time code is no longer given the password in its place. A command run on many servers or by an AI tool says that the key for the codes is missing.

### Fixed

- A file of servers that is not UTF-8, as a spreadsheet's CSV often is, was imported with its accented letters lost. Such a file is now read in the code page of the Windows it is imported on, and as Latin-1 elsewhere.
- On Linux without a keyring, Elio said only that a password would be forgotten. It now says what is missing and which package brings it, and the `.deb` recommends `libsecret-tools`.
- The keyboard shortcuts did nothing while no tab was open, or while the search over the servers had the keyboard, the one for the command palette among them.
- In a window that reaches the bottom of the screen, the name shown for a button at the bottom of the sidebar could lie over the button and take the click that was meant for it. It is above the button now.
- A port forward on every address of the computer (`0.0.0.0`) kept the terminal from connecting. It now listens there.
- Closing a terminal while it was still logging in could leave a connection to the server open.
- An AI tool that was allowed to move files, and nothing else, could replace Elio's own settings and with them what it is allowed. Elio's data folder is refused now, for sending as well as for saving.
- On Windows, a file whose name on the server has backslashes in it, saved by an AI tool into a folder, could end up outside that folder. The backslashes become underscores now, as they do in the file browser.
- A terminal that reconnects by itself stops when the server turns down an identity's password, instead of sending it again and again.
- **Give up** on a terminal that was reconnecting and waiting for approval in the browser no longer starts over.
- A server whose host certificate had expired, was not valid yet, or was signed with a FIDO security key could not be connected to at all. Elio now asks about its host key.
- About one in 512 servers with a certified Ed25519 host key could not be connected to.
- While a private file was being uploaded, other users of the server could read what had arrived of it. An unfinished upload can now only be read by those who can read the finished file.
- Files of the same name in one transfer, such as search results from several folders, or `Makefile` and `makefile` going to Windows, replaced each other, and the transfer counted as completed. All of them arrive now, the later ones as `index (1).html`.
- A transfer that was paused or lost its connection while it was still looking for the files ended as completed without them. It now looks again.
- A result of the search inside files, dragged from a server's list, was taken for the file of that path on this computer. Such results can no longer be dragged; **Show in its folder** leads to the file.
- A file from a server could hide what it is behind characters in its name that turn the reading direction around, so that a program looked like a PDF. They are replaced in the name the file is saved under.
- A file dragged from a server's list to this computer's side of another file pane was looked for on that other pane's server. It now comes from the server it was dragged from.
- Opening the settings of an SSH server that listens on port 23 or 3389 changed its port.
- In Arabic, Hebrew, Persian and Urdu, which read from right to left, a remote desktop and the QR code for another device were drawn as their mirror image.
- In the same languages the file browser showed `/root` as `root/`, `.ssh` as `ssh.` and permissions with their last signs in front.
- In the same languages the button that closes a terminal lay over the beginning of its first line.
- The button that closes a terminal covered the one that closes its search bar, so that a click meant for the search closed the terminal.
- A command that ended while it was still being sent input could make the server close the whole connection.
- Saying no to Windows Hello when Elio started emptied the list of your Localtonet devices, and the names you had given them were lost. The list stays now, and is asked for again once the vault is open.
- On Linux and macOS, saved passwords were put aside when the system's keyring had lost the key to them, and stayed gone when the key was there again. Elio takes them back now.
- A server that was deleted on another device left its password behind in the vault of a device that does not sync passwords. The password goes with the server now.
- An exported list of servers was complete only after the message that it had been saved was closed, and a full disk could cost the older file it was to replace.
- A server that turned down a login cost the saved password: Elio deleted it. It stays saved now, and a new one takes its place once a login with it has worked.
- An AI tool that tried again after a failed login had the same saved password sent each time, until the server locked the account. Elio now keeps a password that was turned down back for 15 minutes and tells the tool why.
- Every other program on this computer could use the port that Elio opens for a Remote Desktop reached by SSH. Only Elio gets through it now, except with **Open with Windows Remote Desktop**, whose client connects by itself.
- With two windows open and the first one closed, starting Elio again, opening a link or clicking the tray icon ended Elio, and with it every connection.
- With several windows open, a link or a start from the command line was opened in each of them. It opens once now, in the window used last.
- The question whether a ProxyCommand may run, and the one for Bitwarden's password, could be asked in a window that was closed already, and the connection then waited for good. The window used last asks now.
- On Android, an emoji in a text of several lines pasted into a remote desktop arrived as two unreadable characters.
- On Android, attaching a keyboard lost the open terminals.

## [0.3.0] - 2026-12-23

### Added

- Remote desktops in a pane: connect to a Remote Desktop (RDP) server, with clipboard, sound, a shared folder on Windows, and touch controls on Android.
- The desktop of a computer reached by SSH, including a Localtonet device, with no port to open: Windows through Remote Desktop, Linux through xrdp.
- On Windows, **Open with Windows Remote Desktop** opens the same desktop in Windows' own client, which also takes video.
- A Mac's screen over SSH, from Elio on Windows: H.264 video, mouse and keyboard, copied text and files. Elio sends its helper to the Mac itself.

### Changed

- The notice that a newer version is available comes back once a day until the version is installed. It used to be shown only once for each version, so closing or missing it meant not hearing of that version again.

## [0.2.5] - 2026-12-17

### Fixed

- The Mac has its packages again. 0.2.4 came out without them, because GitHub had no Mac free to build them on. Everything new in 0.2.4 is in this release for the Mac too.

## [0.2.4] - 2026-12-17

### Added

- AI tools that run elsewhere, such as Claude on the web, can reach Elio while the app is open, on a phone as well as on a computer. Off unless turned on in Settings. Either through a server that Elio connects out to, with no tunnel, open port or account, or over HTTP at an address on the device, for a tunnel of your own. Every request needs a secret made on the device and kept in its vault, and what a tool may do is still decided by the same switches and boxes as for `elio --mcp`, with one box more on each server for tools that connect from elsewhere. The way through a server is not end-to-end encrypted: whoever runs the server could read what passes, and Settings says so.
- On Android, Elio keeps running out of sight while AI tools may reach it, and shows a notification for as long as it does.
- **Connect an AI tool** in the palette and in Settings: pick Claude, Claude Code, Codex, ChatGPT, Grok, Cursor, GitHub Copilot, Gemini CLI or another tool, and copy the command or setting that connects it, on this computer or from elsewhere. It also says which servers the tool could work on, or what is still missing.
- The tools Elio offers to AI tools have titles, which those can show instead of names such as `run_command`.
- The sync server passes AI tools along (`Sync__McpRelay`), so you can run that part yourself.

### Fixed

- On Windows, Chinese, Japanese and Korean could not be typed in a terminal once a text box in the same window had been used, because the input method was turned off with it. Before that the text being composed was not shown, and Backspace and Enter went to the shell as well. The text is now shown at the cursor while it is composed, with the candidates beside it, and the shell gets only the finished text.
- On Linux, Chinese, Japanese and Korean could not be typed in a terminal at all with IBus: the letters went to the shell as they were. They can be now, in the same way. IBus also gets its own shortcuts there now, such as Ctrl+Shift+U to type a character by its code.
- On a Mac, Chinese, Japanese and Korean could not be typed in a terminal either, and an accent typed before its letter came out apart from it: `^a` for `â`. Both work now, and the text being composed is shown at the cursor. A letter that is held down goes on repeating in a terminal, and now repeats in Elio's text boxes as well, where the Mac offered accents for it before.
- On a Mac, Cmd with a letter that is no shortcut typed the letter into the terminal. It now types nothing.
- Double-clicking the empty part of the title bar did nothing. It now maximizes the window, and puts it back when it is maximized.
- On a phone, the menu that opens when a server or a tab is held down went away again as soon as the finger moved a little or was lifted. It now stays open until something in it is tapped or the screen is tapped elsewhere.
- On a phone, the button that closes a tab was too small to hit with a finger. It is now as tall as the tab, which is taller too, and only the tab in front has one, so a tab behind cannot be closed by a tap meant to choose it.
- A sync server that cut off somebody watching a shared terminal, for sending too much at once, sometimes gave an ordinary goodbye as the reason instead of the real one.
- The sync server's Docker image did not work with the command in the README: it stopped at once because it could not write its database to a new volume, and it listened where nothing outside the container could reach it.
- The texts about sending and receiving files for AI tools, new in 0.2.2, were shown in English in most languages. They are now translated into all of them.

## [0.2.3] - 2026-12-14

### Fixed

- On Linux desktops without blur, such as GNOME, the wallpaper showed through behind the sidebar.
- What a plugin asked for just before its command ended was sometimes refused.

## [0.2.2] - 2026-12-09

### Added

- `upload_file` and `download_file` for AI tools connected with `elio --mcp`: send one file to a server and save one from it, over SFTP. They are allowed apart from commands, by a switch in Settings and a box on each server (**AI tools may send and receive files on this server**). They take only complete paths, never replace a file unless asked to, and are logged and shown like commands.

## [0.2.1] - 2026-12-08

### Changed

- Errors from the system and from the SSH library are shown in the language you chose.

### Fixed

- On a phone, the lists of devices and files scroll by finger, Back no longer ends the app, and text in the terminal can be selected.
- Extracting an archive on a server no longer overwrites files that are there.
- Dialogs keep the keyboard, and their buttons stay in reach.

## [0.2.0] - 2026-11-27

### Fixed

- A change to a server could be lost when a sync came in at the same moment.
- On Windows, saving could fail while `elio --mcp` was running.
- The cursor could be off while the arrow keys moved it, and could not be seen in text shown in reverse, such as a paste in bash or zsh. It now stays in sight while a line is edited.

## [0.1.9] - 2026-11-25

### Added

- A build for Windows on ARM (`elio-win-arm64.zip`) beside the x64 one. It updates itself from its own zip, never from the x64 one, and Scoop offers it on ARM computers.
- An AppImage for Linux, for x64 and ARM64, beside the tar.gz and the .deb. Elio started from an AppImage says when a new release is out and opens the download page, as a .deb install does, instead of replacing itself.
- The release workflow can build the iPhone and iPad app and send it to TestFlight, once the App Store Connect secrets are set up.
- Every change is built and tested on Windows and macOS as well as Linux.
- CONTRIBUTING.md, a code of conduct, issue and pull request templates, and this changelog.
- A command line: `elio ssh [-p port] [-l user] [-i key] [user@]host[:port]`, `elio connect <server>`, `elio workspace <name>`, `elio --help` and `elio --version`. A running Elio takes them in its own window.
- `ssh://`, `elio://connect/<server>` and `elio://workspace/<name>` links open in Elio, after asking. Windows and Linux register them from Settings, the Mac app and the phone apps on their own.
- Snippets can have blanks to fill in, written `{{name}}` or `{{name:default}}`, and can be put in folders.
- Workspaces are synced.
- Connecting through a command (ProxyCommand), shown and agreed to before it first runs on each device, and environment variables sent to SSH servers (SetEnv). Both are read from `~/.ssh/config` on import.
- **Export servers as an OpenSSH config file**.
- Links that programs mark with OSC 8 open on Ctrl+click, and Ctrl over a link shows where it goes.
- **Record this terminal (asciinema) / stop** records a terminal as an asciicast.
- **Tell me when the output shows** in Settings: words or regular expressions that mark a tab and ask for attention when a line of output matches.
- Imports from Hetzner Cloud, Linode, Vultr and Tailscale.
- **Kubernetes pods** in the palette opens a shell in a running pod through kubectl.
- `read_file` and `list_directory` for AI tools connected with `elio --mcp`, read-only and under the same permissions as `run_command`.
- Screen readers get a name for every icon button and form field.
- When Elio fails, a report is written to its logs folder and mentioned at the next start. Nothing is sent.
- One SSH connection can be shared by every terminal to a server (like ControlMaster), per server.
- A keep-alive interval per server, and saving or recording every session with a server.
- Snippets can be for some servers or groups only.
- Passwords can come from 1Password (`op://…`) or Bitwarden (`bw://…`) through their command line tools.
- A rule in **Tell me when the output shows** written `pattern => text` types the text and Enter when the pattern shows.
- Plugins can list the servers, read the last command's output, open a server, offer a choice, show a longer text and say they are still at work (`servers/list`, `terminal/lastOutput`, `terminal/connect`, `choose`, `show`, `ping`).
- An example plugin, `docs/plugin-ask-claude`, that asks Claude what the output in a terminal means, with your own API key.
- Sixel pictures are shown, translated into the pictures the terminal already draws; the terminal says it can show them, and answers questions about its size in pixels.
- Key releases and repeats reach programs that use the Kitty keyboard protocol.
- Imports from Azure and Google Cloud through `az` and `gcloud`, and from Proxmox VE with an API token and a pinned certificate.
- **Docker containers…** on a saved server opens a shell in a container running there.
- Permissions on several files and on a folder's contents; a speed limit for transfers; comparing and synchronising the two sides of the file browser.

### Changed

- The README and the website point to the Android app on Google Play, with the APK as a second choice.

### Fixed

- One message whose tool name was not text could end `elio --mcp`.
- One unreadable `plugin.json` (a NUL in its command, or text that is not UTF-8) kept every plugin from loading. It is now listed as broken on its own.
- A vault key file behind Windows Hello written by a newer Elio, or damaged, kept the app from starting. The vault now starts locked and says why.
- A shared terminal stopped without saying so when the relay sent a message larger than allowed.
- tmux control mode kept a line without an end in memory however long it grew. Lines and replies now have a limit.
- Two devices that changed the same saved password at the same moment kept different ones and synced again and again.
- Pictures placed by cells (Kitty graphics) were not drawn until the window was resized.
- Zmodem: "OO" was printed after every `sz` download; a new file before the last one ended left the last one open; five CAN bytes inside a data block were not taken as a cancel; a start after a stray `*` was missed.
- The text added with the editor, preview, archives, content search, the updater and the access key prompts was shown in English in every other language. It is now translated into all of them.
- The website on phones: the download cards no longer run off the screen, the header links fit without scrolling sideways, commands in code blocks wrap, and buttons are large enough to tap.

## [0.1.8] - 2026-11-20

### Added

- A built-in editor for text files in the file panels (`F4`, or **Edit**), on this computer, on a server and on a phone, with find and replace, go to line and word wrap.
- **Preview** (`Space`) shows text, pictures, the names in a folder, or the first bytes of any other file, without copying it anywhere.
- **New file**, **Copy**, **Cut**, **Paste** and **Duplicate** in the file panels, and **Rename several** (`F2`) with find and replace, numbering and changes of case.
- Archives: **Extract here**, **Extract to a new folder** and **Compress...**, on a server and on this computer.
- **Search inside files** below a folder, with `grep` or `rg` on a server.
- Folders you go to often, under the pin button.
- The command line is colored as it is typed: commands, options, strings, variables and pipes.

### Changed

- On a phone, the file screen puts the two lists one above the other.
- The README no longer offers `winget install`, because the package cannot be submitted to winget for now.

## [0.1.7] - 2026-11-18

### Fixed

- The Android app no longer fails to start when the terminal engine is missing; each terminal says so instead. A release build for Android now stops if the engine was not built.
- Google Play no longer leaves out tablets and other devices that cannot be held upright.

## [0.1.6] - 2026-11-17

### Added

- After you approve a connection to a Localtonet device that has no access key yet, Elio offers to get the keys.
- Elio shows its version in the sidebar and at the top of Settings.

### Changed

- Local shells open from the terminal button above the server list, and **This computer** is only listed in the sidebar while there is no server or device yet.
- The version check runs every six hours instead of once a day.

## [0.1.5] - 2026-11-16

### Added

- AI tools connected with `elio --mcp` see your Localtonet devices too, and can run commands on the ones you allow.
- **Edit** in a Localtonet device's right-click menu gives it a name of your own and decides whether AI tools may run commands on it.
- Manifests for Homebrew, Scoop and winget are written for each release.

## [0.1.4] - 2026-11-13

### Added

- Search in the file panels (`Ctrl+F`): by name, with `*` and `?` patterns or a regular expression, and optionally in every folder below.
- Typing in a file list moves to the name that starts with the letters, `Ctrl+H` hides hidden files on both sides, the sorted column shows an arrow, and `Ctrl+L` edits the address.

## [0.1.3] - 2026-11-13

### Added

- In-app updates: **Update and restart** downloads a release, checks its signed manifest (`update.json`) and the file against it, and swaps the new version in.
- Ten languages: Czech, Greek, Hebrew, Marathi, Romanian, Swahili, Swedish, Tamil, Telugu and Urdu, for 30 in all. Hebrew and Urdu are laid out right to left.
- A privacy policy on the website and in the README, and a code signing policy.

### Changed

- All translations were reviewed: developer terms stay recognisable, wrong meanings were fixed, and each language uses one register and one quote style.
- SECURITY.md says more clearly how to report a problem and what is covered.

## [0.1.2] - 2026-11-12

### Fixed

- The sync server and the website no longer both listen on port 5000, so they can run side by side: the website keeps 5000 and the sync server takes 5001.

## [0.1.1] - 2026-11-12

### Changed

- Release files are named without the version (such as `elio-win-x64.zip`), so that a link to the latest release keeps working.
- The website links to the repository and to each platform's download.

### Fixed

- Building the macOS terminal engine on GitHub's Mac runners.

## [0.1.0] - 2026-11-12

The first release: a terminal and SSH client for Windows, macOS, Linux, iOS and Android, with the sync server and the website.

### Added

- A terminal drawn with libghostty-vt, Skia and HarfBuzz, with tabs, split panes, more than 200 color themes, find in output, shell marks, command suggestions, command history, and pictures through the Kitty graphics protocol.
- SSH with keys, certificates, the SSH agent, FIDO2 security keys, jump hosts, proxies, port forwarding, agent and X11 forwarding; Mosh; native `tmux -CC`; Telnet; serial ports; local shells and Docker containers.
- A server library with groups, group defaults, tags, a keychain of identities, key generation, and imports from OpenSSH, PuTTY, Ansible, CSV, DigitalOcean and AWS.
- Many servers at once: open a group side by side, workspaces, broadcast input, snippets, and running one command on several servers.
- A two-pane SFTP file browser, server to server copies, a transfer queue with resume, edit in place, and Zmodem.
- Sharing a terminal with a link and a password, encrypted from end to end.
- End-to-end encrypted sync between devices, with an open-source sync server you can run yourself.
- Localtonet devices in the sidebar, reached without opening a port.
- An MCP server (`elio --mcp`) for AI tools, plugins, 20 languages, keyboard shortcuts that can be changed, and a layout for phones with an app lock.

[Unreleased]: https://github.com/localtonet/elio/compare/v0.6.0...HEAD
[0.6.0]: https://github.com/localtonet/elio/compare/v0.5.5...v0.6.0
[0.5.5]: https://github.com/localtonet/elio/compare/v0.5.4...v0.5.5
[0.5.4]: https://github.com/localtonet/elio/compare/v0.5.3...v0.5.4
[0.5.3]: https://github.com/localtonet/elio/compare/v0.5.2...v0.5.3
[0.5.2]: https://github.com/localtonet/elio/compare/v0.5.1...v0.5.2
[0.5.1]: https://github.com/localtonet/elio/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/localtonet/elio/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/localtonet/elio/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/localtonet/elio/compare/v0.2.5...v0.3.0
[0.2.5]: https://github.com/localtonet/elio/compare/v0.2.4...v0.2.5
[0.2.4]: https://github.com/localtonet/elio/compare/v0.2.3...v0.2.4
[0.2.3]: https://github.com/localtonet/elio/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/localtonet/elio/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/localtonet/elio/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/localtonet/elio/compare/v0.1.9...v0.2.0
[0.1.9]: https://github.com/localtonet/elio/compare/v0.1.8...v0.1.9
[0.1.8]: https://github.com/localtonet/elio/compare/v0.1.7...v0.1.8
[0.1.7]: https://github.com/localtonet/elio/compare/v0.1.6...v0.1.7
[0.1.6]: https://github.com/localtonet/elio/compare/v0.1.5...v0.1.6
[0.1.5]: https://github.com/localtonet/elio/compare/v0.1.4...v0.1.5
[0.1.4]: https://github.com/localtonet/elio/compare/v0.1.3...v0.1.4
[0.1.3]: https://github.com/localtonet/elio/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/localtonet/elio/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/localtonet/elio/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/localtonet/elio/releases/tag/v0.1.0
