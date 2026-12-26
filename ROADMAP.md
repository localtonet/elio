# Roadmap

What we mean to build next, roughly in this order. It is a plan and not a promise: an item can move up or down, and a good pull request for any of them is welcome before its turn. What is already done is in the [changelog](CHANGELOG.md).

To ask for something that is not here, or to say which of these matters to you, [open an issue](https://github.com/localtonet/elio/issues).

## Next

- **A port published through Localtonet** from the list of port forwards, next to the forwards that go through your own servers.
- **Windows packages.** An installer, signed builds (see the [code signing policy](README.md#code-signing-policy)) and winget.

## Later

- **Remote desktops.** Video and a Remote Desktop Gateway in Elio's own view. Encrypted VNC logins (VeNCrypt). A Mac's screen from Elio on macOS, Linux and iOS, which only Elio on Windows and Android opens today.
- **More ways to log in.** Smart cards without an SSH agent in between, and passing a Kerberos ticket on to the server.
- **Sync.** A list of the devices that sync, with a way to remove one. A group of servers shared with a team.
- **Phones.** The iPhone and iPad app on the App Store. iOS stops an app soon after it leaves the screen, so connections cannot be kept open there the way Android keeps them; the plan is to make coming back quick, and to lean on Mosh and tmux for what has to survive.
- **Plugins.** A directory to find plugins in and install them from.
- **A documentation site**, for what has outgrown the README.

## Being considered

- **An assistant of Elio's own.** The AI tool you already use can run in a column beside the terminals and work on your servers from there ([For AI tools](README.md#for-ai-tools)). Whether Elio should have one of its own as well is not decided: it would need an account or a key with some provider, and Elio asks for neither today.

## For the project itself

- The iOS app built for every change, as the desktop and Android apps already are, and not only when a release is made.
- More tests that start the window and click through it. There are some now, for the parts that everything else rests on.
