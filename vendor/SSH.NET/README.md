# SSH.NET, Elio's copy

This folder holds the source of [SSH.NET](https://github.com/sshnet/SSH.NET) at release `2026.0.0`
(commit `7b2fd3dbf2c86a80a7b06cea020aa5f821c9902e`), with a small number of changes Elio needs. SSH.NET is
licensed under the MIT license; see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.TXT](THIRD-PARTY-NOTICES.TXT).

Only the library itself is here. Its tests, documentation and build tooling stay upstream.

## What was changed

Everything new lives in the `Elio` folder. Changes to upstream files are marked with a comment that starts with `Elio:`.

| Change | Where | Why |
| --- | --- | --- |
| Builds for `net10.0` only, without the upstream analyzers, signing and version tooling | `Renci.SshNet.csproj`, `Directory.Build.props`, `Properties/ThisAssembly.cs`, `Properties/AssemblyInfo.cs` | One target is all Elio ships |
| AES-GCM is offered before AES-CTR | `ConnectionInfo.cs` | It uses the processor's AES instructions and needs no separate MAC pass, which makes file transfers faster |
| `SftpFileStream.WriteAtAsync` and `MaxWriteLength` | `Sftp/SftpFileStream.cs` | Sends a write without waiting for the one before it, so a file can be uploaded as a stream of requests on one handle, the way OpenSSH's `sftp` does |
| `SftpClient.OpenAsync` with permissions | `SftpClient.cs`, `Sftp/SftpFileStream.cs`, `Sftp/SftpSession.cs`, `Sftp/ISftpSession.cs`, `Sftp/Requests/SftpOpenRequest.cs` | Creates a file with its permissions in one request, as OpenSSH's `sftp` does. Changed by a second request, a private file would lie open to everyone on the server for a moment, and whoever opened it then could go on reading |
| Channels opened by the server are handed to the application as streams: `SshClient.AcceptChannels` | `Elio/SshClient.Forwarding.cs`, `Elio/ChannelRemoteStream.cs`, `Session.cs`, `Messages/Connection/ChannelOpen/ChannelOpenMessage.cs` | Agent forwarding and X11 forwarding. An unknown channel type is now refused instead of ending the session |
| `ShellRequests` and a `CreateShellStream` overload that takes it | `Elio/SshClient.Forwarding.cs`, `ShellStream.cs`, `Channels/ChannelSession.cs`, `Channels/IChannelSession.cs`, `Elio/ForwardingMessages.cs` | Asks for agent forwarding, X11 forwarding and environment variables before the shell starts |
| OpenSSH key files for FIDO2 security keys are recognised: `SecurityKeyFile`, `SecurityKeyFileException` | `Elio/SecurityKeyFile.cs`, `PrivateKeyFile.OpenSSH.cs` | Such a file holds no private key, so its fields are passed to the application, which signs with the device |
| The key derivation of OpenSSH key files is public: `OpenSshKdf.Derive` | `Elio/OpenSshKdf.cs` | Elio generates keys and writes them with a passphrase in the format SSH.NET reads, which needs the same bcrypt_pbkdf. Nothing upstream is touched |
| A local or dynamic forward binds an address as it is written, and looks up only a name | `ForwardedPortLocal.cs`, `ForwardedPortDynamic.cs` | `Dns.GetHostAddresses` refuses `0.0.0.0` and `::`, so a forward that listens on every address could not be started |
| A keyboard-interactive login no longer times out while the application is answering | `KeyboardInteractiveAuthenticationMethod.cs` | Upstream gives the whole exchange one connection timeout, so a login failed when the user took longer than that to type a one-time code, or when Elio waited for the next code. A server that says nothing after an answer is still given up on, after one to two timeouts; one that keeps asking is stopped by Elio, which counts the questions |
| A host certificate outside its validity period no longer ends the key exchange | `Security/CertificateHostAlgorithm.cs` | OpenSSH goes on with the server's plain key then, and asks as for any server without a certificate. Elio decides in `HostKeyReceived` whether a certificate makes a server trusted, validity period included (`HostCertificateCheck` in `Elio.Connections`). The certificate's signature is still verified here as before |
| A host certificate whose authority signed it in a way SSH.NET does not know no longer ends the key exchange | `Security/CertificateHostAlgorithm.cs` | An authority can keep its key on a FIDO security key, and SSH.NET cannot verify what that signs, so a server certified by one could not be connected to at all. OpenSSH goes on with the server's plain key. The certificate in `HostKeyEventArgs` may therefore be one nobody has verified: `HostCertificateCheck` in `Elio.Connections` verifies every one itself and never counts one of this kind. A signature SSH.NET can verify and finds wrong still ends the connection |
| The key inside a certificate is read as a number without a sign | `Security/Certificate.cs` | Read with a sign, an Ed25519 key that starts with `0xFF` and a byte of `0x80` or more lost its first byte, so about one certified Ed25519 host key in 512 could not be verified. A key without a certificate was always read this way |
| What a certificate's authority signed is public: `CertificateSignedData.Of` | `Elio/CertificateSignedData.cs` | Elio verifies the signature on a host certificate itself, with the key of an authority the user trusts. Nothing upstream is touched |
| Logging in with a Kerberos ticket, `gssapi-with-mic` (RFC 4462): `GssApiAuthenticationMethod`, `IGssApiContext` | `Elio/GssApiAuthenticationMethod.cs`, `Elio/GssApiMessages.cs`, `SshMessageFactory.cs`, `Session.cs` | Upstream has no such login. The library only carries the tokens; Elio gets them from the system (`KerberosLogin` in `Elio.Connections`) |
| No data, end of input or request is sent on a channel after its close message | `Channels/Channel.cs` | OpenSSH ends the whole connection otherwise, which happened when a command ended while its input was still being sent, or just as it was cancelled. What the receiving thread sends can still come after it, as that thread must never wait for whoever is closing the channel. OpenSSH takes no notice of those messages |

## Updating to a newer SSH.NET

Copy the new `src/Renci.SshNet` over this folder, keep the files listed in the first row and the `Elio` folder,
and reapply the marked changes: searching for `Elio:` finds each of them.
