using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;

using Renci.SshNet.Abstractions;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Authentication;

namespace Renci.SshNet
{
    /// <summary>
    /// Provides functionality to perform keyboard interactive authentication.
    /// </summary>
    public class KeyboardInteractiveAuthenticationMethod : AuthenticationMethod
    {
        private readonly RequestMessageKeyboardInteractive _requestMessage;
        private AuthenticationResult _authenticationResult = AuthenticationResult.Failure;
        private Session _session;
        private EventWaitHandle _authenticationCompleted = new AutoResetEvent(initialState: false);
        private Exception _exception;
        private bool _isDisposed;

        // Elio: how many requests of the server the application is answering at this moment, and how many it has
        // answered. See Authenticate.
        private int _answering;
        private int _answered;

        /// <summary>
        /// Gets the name of the authentication method.
        /// </summary>
        /// <value>
        /// The name of the authentication method.
        /// </value>
        public override string Name
        {
            get { return _requestMessage.MethodName; }
        }

        /// <summary>
        /// Occurs when server prompts for more authentication information.
        /// </summary>
        public event EventHandler<AuthenticationPromptEventArgs> AuthenticationPrompt;

        /// <summary>
        /// Initializes a new instance of the <see cref="KeyboardInteractiveAuthenticationMethod"/> class.
        /// </summary>
        /// <param name="username">The username.</param>
        /// <exception cref="ArgumentException"><paramref name="username"/> is whitespace or <see langword="null"/>.</exception>
        public KeyboardInteractiveAuthenticationMethod(string username)
            : base(username)
        {
            _requestMessage = new RequestMessageKeyboardInteractive(ServiceName.Connection, username);
        }

        /// <summary>
        /// Authenticates the specified session.
        /// </summary>
        /// <param name="session">The session to authenticate.</param>
        /// <returns>Result of authentication  process.</returns>
        public override AuthenticationResult Authenticate(Session session)
        {
            _session = session;

            session.UserAuthenticationSuccessReceived += Session_UserAuthenticationSuccessReceived;
            session.UserAuthenticationFailureReceived += Session_UserAuthenticationFailureReceived;
            session.UserAuthenticationInformationRequestReceived += Session_UserAuthenticationInformationRequestReceived;

            session.RegisterMessage("SSH_MSG_USERAUTH_INFO_REQUEST");

            try
            {
                session.SendMessage(_requestMessage);

                // Elio: the time the application takes over an answer is not held against the server. Upstream waits
                // once, for the connection's timeout, for the whole exchange: a person who reads a question and types
                // a code, or an application that waits for the next one-time code, takes longer than that, and the
                // login then failed although the server had done nothing wrong. So a wait that runs out is taken up
                // again when an answer is being worked on, or when one was sent while it ran. A server that says
                // nothing is still given up on: it gets the timeout after each answer, and what was left of the wait
                // the answer was sent in, which is less than two timeouts in all. What this no longer limits is how
                // long a server may go on asking: the application has to stop answering at some point, and Elio does,
                // by counting the questions.
                while (true)
                {
                    var answered = Volatile.Read(ref _answered);
                    var waited = ((ISession)session).TryWait(_authenticationCompleted, session.ConnectionInfo.Timeout);
                    if (waited == WaitResult.Success)
                    {
                        break;
                    }

                    if (waited == WaitResult.TimedOut && (Volatile.Read(ref _answering) > 0 || Volatile.Read(ref _answered) != answered))
                    {
                        continue;
                    }

                    // The wait ran out with nobody answering, or the connection ended or failed. Either is reported
                    // by the wait upstream makes, given no time at all: a connection that ended or failed is still
                    // seen to have, and a wait that ran out runs out again at once. It comes back without an error
                    // only where upstream's would have.
                    session.WaitOnHandle(_authenticationCompleted, TimeSpan.Zero);
                    break;
                }
            }
            finally
            {
                session.UnRegisterMessage("SSH_MSG_USERAUTH_INFO_REQUEST");
                session.UserAuthenticationSuccessReceived -= Session_UserAuthenticationSuccessReceived;
                session.UserAuthenticationFailureReceived -= Session_UserAuthenticationFailureReceived;
                session.UserAuthenticationInformationRequestReceived -= Session_UserAuthenticationInformationRequestReceived;
            }

            if (_exception != null)
            {
                ExceptionDispatchInfo.Capture(_exception).Throw();
            }

            return _authenticationResult;
        }

        private void Session_UserAuthenticationSuccessReceived(object sender, MessageEventArgs<SuccessMessage> e)
        {
            _authenticationResult = AuthenticationResult.Success;
            _ = _authenticationCompleted.Set();
        }

        private void Session_UserAuthenticationFailureReceived(object sender, MessageEventArgs<FailureMessage> e)
        {
            if (e.Message.PartialSuccess)
            {
                _authenticationResult = AuthenticationResult.PartialSuccess;
            }
            else
            {
                _authenticationResult = AuthenticationResult.Failure;
            }

            // Copy allowed authentication methods
            AllowedAuthentications = e.Message.AllowedAuthentications;

            _ = _authenticationCompleted.Set();
        }

        private void Session_UserAuthenticationInformationRequestReceived(object sender, MessageEventArgs<InformationRequestMessage> e)
        {
            var informationRequestMessage = e.Message;

            var eventArgs = new AuthenticationPromptEventArgs(Username,
                                                              informationRequestMessage.Instruction,
                                                              informationRequestMessage.Language,
                                                              informationRequestMessage.Prompts);

            // Elio: counted here, on the thread the request came in on, so that there is no moment between the
            // request and its answer at which nobody seems to be answering.
            _ = Interlocked.Increment(ref _answering);

            ThreadAbstraction.ExecuteThread(() =>
                {
                    try
                    {
                        AuthenticationPrompt?.Invoke(this, eventArgs);

                        var informationResponse = new InformationResponseMessage();

                        foreach (var prompt in eventArgs.Prompts.OrderBy(r => r.Id))
                        {
                            if (prompt.Response is null)
                            {
                                throw new SshAuthenticationException(
                                    $"{nameof(AuthenticationPrompt)}.{nameof(prompt.Response)} is null for " +
                                    $"prompt \"{prompt.Request}\". You can set this by subscribing to " +
                                    $"{nameof(KeyboardInteractiveAuthenticationMethod)}.{nameof(AuthenticationPrompt)} " +
                                    $"and inspecting the {nameof(AuthenticationPromptEventArgs.Prompts)} property " +
                                    $"of the event args.");
                            }

                            informationResponse.Responses.Add(prompt.Response);
                        }

                        // Send information response message
                        _session.SendMessage(informationResponse);

                        // Elio: counted before the request stops counting as being answered, so that the wait in
                        // Authenticate sees the one or the other.
                        _ = Interlocked.Increment(ref _answered);
                    }
                    catch (Exception exp)
                    {
                        _exception = exp;
                        _ = _authenticationCompleted.Set();
                    }
                    finally
                    {
                        _ = Interlocked.Decrement(ref _answering);
                    }
                });
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (_isDisposed)
            {
                return;
            }

            if (disposing)
            {
                var authenticationCompleted = _authenticationCompleted;
                if (authenticationCompleted != null)
                {
                    _authenticationCompleted = null;
                    authenticationCompleted.Dispose();
                }

                _isDisposed = true;
            }

            base.Dispose(disposing);
        }
    }
}
