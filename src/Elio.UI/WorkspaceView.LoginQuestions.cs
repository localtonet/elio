using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

// What a server asks while logging in, where it is not the password: put to the user, who is at the window. Only
// the connections that go through WithLoginChecksAsync get this. A command run on many servers and the server for
// AI tools that run elsewhere have nobody to ask, and log in with what is saved or not at all.
public partial class WorkspaceView
{
    /// <summary>
    /// Gives every server along a path the user to ask for a one-time code that no key is saved for. The question
    /// comes from a thread of the connection and is handed to the window's thread from there, the way a desktop's
    /// certificate is asked about: the connection waits, the window does not.
    /// </summary>
    /// <param name="hosts">The servers of the path, in the order of <paramref name="path"/>.</param>
    /// <param name="onGiveUp">Told when a server asks the user, and when a login with a one-time code has failed: nothing is to log in again by itself after either.</param>
    /// <param name="report">Shows where the login stands while it waits for the next code.</param>
    private List<SshEndpoint> WithQuestions(IReadOnlyList<HostEntry> hosts, IReadOnlyList<SshEndpoint> path, Action onGiveUp, Action<string, Uri?> report)
    {
        var asking = new List<SshEndpoint>(path.Count);
        for (int i = 0; i < path.Count; i++)
        {
            HostEntry step = hosts[i];
            asking.Add(path[i] with
            {
                Asker = new LoginAsker
                {
                    Ask = (question, cancellation) => Dispatcher.UIThread.InvokeAsync(() => AskLoginQuestionAsync(step, question, onGiveUp, cancellation)),
                    Waiting = wait => Dispatcher.UIThread.Post(() => report(L.T("Waiting {0} s for the next one-time code, since each one can be used only once.", (int)Math.Ceiling(wait.TotalSeconds)), null)),

                    // Ahead of everything else the window has to do, so that it is known before the failure is.
                    CodeFailed = () => Dispatcher.UIThread.Post(onGiveUp, DispatcherPriority.Send),
                },
            });
        }

        return asking;
    }

    private Task<string?> AskLoginQuestionAsync(HostEntry step, LoginQuestion question, Action onGiveUp, CancellationToken cancellation)
    {
        // A question ends the tries that come by themselves, whatever becomes of it. A pane that reconnects when
        // its connection drops would otherwise put it up again and again with nobody there, and start a login on
        // the server each time.
        onGiveUp();
        return _dialogs.AskLoginQuestionAsync(step.Name, $"{Resolve(step).User}@{step.Address}", question, cancellation);
    }
}
