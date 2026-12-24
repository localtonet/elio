#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Authentication;

namespace Renci.SshNet
{
    /// <summary>
    /// One exchange with the system's Kerberos on behalf of one login. The library carries the tokens to and from the server
    /// and knows nothing of what is in them.
    /// </summary>
    public interface IGssApiContext : IDisposable
    {
        /// <summary>Whether both sides are done, so that <see cref="Sign"/> can be asked for.</summary>
        bool IsComplete { get; }

        /// <summary>Takes the server's token, which is empty at the start, and gives the next one to send.</summary>
        /// <returns>The token, empty when there is none left to send. Null when it came to nothing, and the login goes on without it.</returns>
        byte[]? Next(byte[] serverToken);

        /// <summary>Signs bytes in a way that the server can check with what it now knows. Null when that fails.</summary>
        byte[]? Sign(byte[] data);
    }

    /// <summary>
    /// Logs in with a Kerberos ticket: "gssapi-with-mic" as RFC 4462 has it, with Kerberos 5 as the only mechanism.
    /// </summary>
    public sealed class GssApiAuthenticationMethod : AuthenticationMethod
    {
        // Kerberos takes one token each way. A server that has not come to an end after this many never will.
        private const int MostRounds = 10;

        // Kerberos 5, 1.2.840.113554.1.2.2, in its DER encoding.
        private static readonly byte[] Kerberos = { 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02 };

        // Only one kind of message can have a number at a time, and these numbers mean other things for other ways to log in.
        private static readonly string[] MessageNames =
        {
            "SSH_MSG_USERAUTH_GSSAPI_RESPONSE",
            "SSH_MSG_USERAUTH_GSSAPI_TOKEN",
            "SSH_MSG_USERAUTH_GSSAPI_ERROR",
            "SSH_MSG_USERAUTH_GSSAPI_ERRTOK",
        };

        private readonly Func<IGssApiContext> _createContext;
        private readonly Queue<Message> _received = new Queue<Message>();
        private readonly AutoResetEvent _arrived = new AutoResetEvent(initialState: false);

        /// <param name="username">The user to log in as.</param>
        /// <param name="createContext">Starts an exchange. Called once for each attempt.</param>
        public GssApiAuthenticationMethod(string username, Func<IGssApiContext> createContext)
            : base(username)
        {
            ArgumentNullException.ThrowIfNull(createContext);

            _createContext = createContext;
        }

        /// <inheritdoc/>
        public override string Name
        {
            get { return RequestMessageGssApi.Name; }
        }

        /// <summary>
        /// What came of the last attempt. Null when there was none, which is how it stays when the server does not name
        /// this way to log in among those it takes.
        /// </summary>
        public AuthenticationResult? Outcome { get; private set; }

        /// <inheritdoc/>
        public override AuthenticationResult Authenticate(Session session)
        {
            ArgumentNullException.ThrowIfNull(session);

            // Until it is known better, and for an attempt that ends with an exception.
            Outcome = AuthenticationResult.Failure;

            using IGssApiContext context = _createContext();

            // Before the server hears anything of it: without a ticket there is nothing to offer, and what is offered and
            // then not gone through with may count as a failed login.
            if (context.Next(Array.Empty<byte>()) is not { Length: > 0 } token)
            {
                return AuthenticationResult.Failure;
            }

            lock (_received)
            {
                _received.Clear();
            }

            session.UserAuthenticationSuccessReceived += Session_UserAuthenticationSuccessReceived;
            session.UserAuthenticationFailureReceived += Session_UserAuthenticationFailureReceived;
            session.UserAuthenticationGssApiReceived += Session_UserAuthenticationGssApiReceived;

            try
            {
                foreach (string name in MessageNames)
                {
                    session.RegisterMessage(name);
                }

                session.SendMessage(new RequestMessageGssApi(ServiceName.Connection, Username, Kerberos));
                AuthenticationResult outcome = Exchange(session, context, token);
                Outcome = outcome;
                return outcome;
            }
            finally
            {
                foreach (string name in MessageNames)
                {
                    session.UnRegisterMessage(name);
                }

                session.UserAuthenticationSuccessReceived -= Session_UserAuthenticationSuccessReceived;
                session.UserAuthenticationFailureReceived -= Session_UserAuthenticationFailureReceived;
                session.UserAuthenticationGssApiReceived -= Session_UserAuthenticationGssApiReceived;
            }
        }

        private AuthenticationResult Exchange(Session session, IGssApiContext context, byte[] token)
        {
            Message answer = Next(session);
            if (answer is not GssApiResponseMessage chosen)
            {
                return ResultOf(answer);
            }

            // Nothing else was offered. The exchange is left here, which RFC 4462 allows at any point: asking for the next
            // way to log in ends it on the server's side.
            if (!chosen.Data.AsSpan().SequenceEqual(Kerberos))
            {
                return AuthenticationResult.Failure;
            }

            // Wherever this is left, it is this side's turn to speak. Left after sending something, the server's answer to
            // that would come when nobody is there to take it, which ends the connection.
            for (var round = 0; round < MostRounds; round++)
            {
                if (token.Length > 0)
                {
                    session.SendMessage(new GssApiTokenMessage(token));
                }

                if (context.IsComplete)
                {
                    return Finish(session, context);
                }

                // Not done and nothing to say: each side would wait for the other.
                if (token.Length == 0)
                {
                    return AuthenticationResult.Failure;
                }

                answer = Next(session);
                if (answer is not GssApiTokenMessage reply)
                {
                    return ResultOf(answer);
                }

                if (context.Next(reply.Data) is not { } next)
                {
                    return AuthenticationResult.Failure;
                }

                token = next;
            }

            return AuthenticationResult.Failure;
        }

        private AuthenticationResult Finish(Session session, IGssApiContext context)
        {
            if (context.Sign(new SignedData(session.SessionId, Username).GetBytes()) is not { } signature)
            {
                return AuthenticationResult.Failure;
            }

            session.SendMessage(new GssApiMicMessage(signature));
            return ResultOf(Next(session));
        }

        /// <summary>The next thing the server says, past what it only says to explain a refusal.</summary>
        private Message Next(Session session)
        {
            // A server cannot have more of these to say than this, and is not listened to for ever.
            for (var passed = 0; passed <= MostRounds; passed++)
            {
                while (true)
                {
                    lock (_received)
                    {
                        if (_received.TryDequeue(out Message? message))
                        {
                            if (message is GssApiErrorMessage or GssApiErrorTokenMessage)
                            {
                                break;
                            }

                            return message;
                        }
                    }

                    // Ends with an exception when the connection does, or when nothing comes in time.
                    session.WaitOnHandle(_arrived);
                }
            }

            throw new SshAuthenticationException("The server reports errors without coming to an end.");
        }

        private AuthenticationResult ResultOf(Message answer)
        {
            switch (answer)
            {
                case SuccessMessage:
                    return AuthenticationResult.Success;
                case FailureMessage failure:
                    AllowedAuthentications = failure.AllowedAuthentications;
                    return failure.PartialSuccess ? AuthenticationResult.PartialSuccess : AuthenticationResult.Failure;
                default:
                    return AuthenticationResult.Failure;
            }
        }

        private void Session_UserAuthenticationSuccessReceived(object? sender, MessageEventArgs<SuccessMessage> e)
        {
            Received(e.Message);
        }

        private void Session_UserAuthenticationFailureReceived(object? sender, MessageEventArgs<FailureMessage> e)
        {
            Received(e.Message);
        }

        private void Session_UserAuthenticationGssApiReceived(object? sender, MessageEventArgs<Message> e)
        {
            Received(e.Message);
        }

        private void Received(Message message)
        {
            lock (_received)
            {
                _received.Enqueue(message);
            }

            _ = _arrived.Set();
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _arrived.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>What the signature is over (RFC 4462, section 3.5): this connection, and who asks to log in to what.</summary>
        private sealed class SignedData : SshData
        {
            private readonly byte[] _sessionId;
            private readonly string _username;

            public SignedData(byte[] sessionId, string username)
            {
                _sessionId = sessionId;
                _username = username;
            }

            protected override int BufferCapacity
            {
                get { return -1; }
            }

            protected override void LoadData()
            {
                throw new NotSupportedException();
            }

            protected override void SaveData()
            {
                WriteBinaryString(_sessionId);
                Write((byte)RequestMessage.AuthenticationMessageCode);
                WriteBinaryString(Utf8.GetBytes(_username));
                WriteBinaryString(ServiceName.Connection.ToArray());
                WriteBinaryString(Ascii.GetBytes(RequestMessageGssApi.Name));
            }
        }
    }
}
