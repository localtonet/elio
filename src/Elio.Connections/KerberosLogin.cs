using System.Buffers;
using System.Net.Security;
using System.Security.Authentication.ExtendedProtection;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Connections;

/// <summary>
/// Logs in to one server with the Kerberos ticket this computer already has, from the domain the user signed in to or
/// from kinit. The system does the work: nothing is typed, and neither the password nor the ticket itself is given to
/// the server, only a proof made for this one server and this one connection.
/// </summary>
/// <remarks>
/// It belongs to one login attempt. Nearly everything that can go wrong goes wrong on this computer, before the server
/// has heard of it, and the server would only ever say that the login was refused. So the reason is kept here, in words
/// for the user.
/// </remarks>
internal sealed class KerberosLogin
{
    private readonly SshEndpoint _endpoint;
    private volatile string? _failure;

    /// <param name="open">Opens an exchange with the system's Kerberos. Only a test has one of its own, to have it fail.</param>
    public KerberosLogin(SshEndpoint endpoint, Func<NegotiateAuthenticationClientOptions, NegotiateAuthentication>? open = null)
    {
        _endpoint = endpoint;
        Method = new GssApiAuthenticationMethod(endpoint.User, () => new Exchange(this, open ?? (options => new NegotiateAuthentication(options))));
    }

    /// <summary>The way to log in, as the SSH library takes it.</summary>
    public GssApiAuthenticationMethod Method { get; }

    /// <summary>
    /// Why the server was not logged in to with the ticket, for the user. Null where the server took it, which can still
    /// be only the first half of a login that wants something else as well.
    /// </summary>
    public string? Problem => Method.Outcome switch
    {
        // The server names what it takes, and nothing else is tried.
        null => L.T("The server takes no login with Kerberos."),
        AuthenticationResult.Failure => _failure ?? L.T("The server did not accept the Kerberos login as {0}.", _endpoint.User),
        _ => null,
    };

    /// <summary>What the system answered, in words for the user.</summary>
    internal static string Explain(NegotiateAuthenticationStatusCode status, string host) => status switch
    {
        NegotiateAuthenticationStatusCode.UnknownCredentials or NegotiateAuthenticationStatusCode.InvalidCredentials or NegotiateAuthenticationStatusCode.CredentialsExpired =>
            L.T("There is no valid Kerberos ticket on this computer. Sign in to the domain, or get a ticket with kinit."),
        NegotiateAuthenticationStatusCode.Unsupported => L.T("Kerberos is not available on this computer."),

        // Most of what goes wrong comes back as one and the same error: a ticket that has run out, a domain that cannot be
        // reached, and a name the domain does not know. So what is said has to help with each of them.
        _ => L.T("Kerberos gave no ticket for {0}. The address has to be the server's full name in the domain, the domain has to be reachable, and your own ticket must not have run out.", host),
    };

    /// <summary>
    /// One exchange with the system's Kerberos. Whatever goes wrong in it comes to no more than a ticket that is not to
    /// be had: a login may still have a key and a password to go on with, and an error that got out of here would end it.
    /// </summary>
    private sealed class Exchange : IGssApiContext
    {
        private readonly KerberosLogin _login;
        private readonly NegotiateAuthentication? _negotiate;

        public Exchange(KerberosLogin login, Func<NegotiateAuthenticationClientOptions, NegotiateAuthentication> open)
        {
            _login = login;
            try
            {
                _negotiate = open(new NegotiateAuthenticationClientOptions
                {
                    // Kerberos itself and not "Negotiate", which would fall back to NTLM without a word.
                    Package = "Kerberos",

                    // The name the user connects to, and never one the server gives: the domain makes the ticket out to
                    // it, so a server that is not the one with that name can do nothing with what it is sent.
                    TargetName = "host/" + login._endpoint.Host,

                    // The login is tied to this connection by a signature, so without signing there is no login. And the
                    // server has to prove that it holds the key the domain gave it, on top of showing its host key.
                    RequiredProtectionLevel = ProtectionLevel.Sign,
                    RequireMutualAuthentication = true,
                });
            }
            catch (Exception ex) when (IsOfKerberos(ex))
            {
                // It is left to the login to say so.
                _login._failure = Explain(StatusOf(ex), _login._endpoint.Host);
            }
        }

        public bool IsComplete { get; private set; }

        public byte[]? Next(byte[] serverToken)
        {
            if (_negotiate is null) return null;

            NegotiateAuthenticationStatusCode status;
            try
            {
                byte[]? token = _negotiate.GetOutgoingBlob(serverToken, out status);
                if (status is NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded)
                {
                    IsComplete = status is NegotiateAuthenticationStatusCode.Completed;
                    return token ?? [];
                }
            }
            catch (Exception ex) when (IsOfKerberos(ex))
            {
                status = StatusOf(ex);
            }

            // Later on it is the server's answer that is wrong, and what this computer lacks has nothing to do with it.
            _login._failure = serverToken.Length == 0 ? Explain(status, _login._endpoint.Host) : L.T("The server did not prove to Kerberos that it is {0}.", _login._endpoint.Host);
            return null;
        }

        public byte[]? Sign(byte[] data)
        {
            if (_negotiate is null || !IsComplete) return null;

            try
            {
                var signature = new ArrayBufferWriter<byte>();
                _negotiate.ComputeIntegrityCheck(data, signature);
                return signature.WrittenSpan.ToArray();
            }
            catch (Exception ex) when (IsOfKerberos(ex))
            {
                _login._failure = Explain(StatusOf(ex), _login._endpoint.Host);
                return null;
            }
        }

        public void Dispose() => _negotiate?.Dispose();

        // The system has an error of its own for nearly everything that can go wrong with a ticket, and .NET a status for
        // only some of them. A login that was given up and a computer without memory have nothing to do with a ticket.
        private static bool IsOfKerberos(Exception ex) => ex is not (OutOfMemoryException or OperationCanceledException);

        // How .NET says that the system's library is not there. The first is what it says on Linux.
        private static NegotiateAuthenticationStatusCode StatusOf(Exception ex) =>
            ex is TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException
                ? NegotiateAuthenticationStatusCode.Unsupported
                : NegotiateAuthenticationStatusCode.GenericFailure;
    }
}
