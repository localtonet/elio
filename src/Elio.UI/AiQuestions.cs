using Avalonia.Threading;

namespace Elio.UI;

/// <summary>What the user can allow an AI tool on a server for as long as it runs.</summary>
internal enum AiPermission
{
    /// <summary>Reading files and listing folders.</summary>
    Look,

    /// <summary>Running commands, and so looking as well: a command can read any file.</summary>
    Run,

    /// <summary>Sending files and saving them here.</summary>
    MoveFiles,

    /// <summary>Reading what a terminal shows.</summary>
    ReadTerminal,
}

internal enum AiAnswer
{
    No,
    Once,

    /// <summary>This, and everything of the kind on that server until the tool ends.</summary>
    UntilItEnds,
}

/// <summary>
/// What an AI tool wants to do and the user has not answered yet, one after the other in the order it came, and what they have
/// allowed it for as long as it runs. There is one of these for each run of a tool, used on the UI thread only.
/// </summary>
internal sealed class AiQuestions
{
    private sealed record Question(McpRequest Request, TaskCompletionSource<bool> Answer);

    private readonly List<Question> _waiting = [];
    private readonly HashSet<(AiPermission What, Guid Server)> _allowed = [];
    private bool _over;

    /// <summary>There is another question to ask first, or none any more, or another one waits behind it.</summary>
    public event Action? Changed;

    /// <summary>The question that is to be asked now.</summary>
    public McpRequest? Current => _waiting is [Question first, ..] ? first.Request : null;

    /// <summary>How many there are, that one included.</summary>
    public int Count => _waiting.Count;

    public static AiPermission PermissionFor(McpStep step) => step switch
    {
        McpStep.RunCommand => AiPermission.Run,
        McpStep.ReadFile or McpStep.ListFolder => AiPermission.Look,
        McpStep.SendFile or McpStep.SaveFile => AiPermission.MoveFiles,
        McpStep.ReadTerminal => AiPermission.ReadTerminal,
        _ => throw new ArgumentOutOfRangeException(nameof(step)),
    };

    private bool IsAllowed(McpRequest request)
    {
        AiPermission needed = PermissionFor(request.Step);
        return _allowed.Contains((needed, request.Server.Id)) || (needed == AiPermission.Look && _allowed.Contains((AiPermission.Run, request.Server.Id)));
    }

    /// <summary>Waits for the user to say whether the tool may do this, unless they have already allowed everything of the kind.</summary>
    /// <exception cref="OperationCanceledException">It was taken back before there was an answer.</exception>
    public async Task<bool> AskAsync(McpRequest request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_over) return false;
        if (IsAllowed(request)) return true;

        var question = new Question(request, new TaskCompletionSource<bool>());
        _waiting.Add(question);
        using CancellationTokenRegistration takenBack = cancellation.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!_waiting.Remove(question)) return;
            question.Answer.TrySetCanceled(cancellation);
            Changed?.Invoke();
        }));
        Changed?.Invoke();
        return await question.Answer.Task;
    }

    /// <summary>Answers a question.</summary>
    /// <param name="request">The one the answer was given to. If it is not the current one any more, nothing is answered.</param>
    public void Answer(McpRequest request, AiAnswer answer)
    {
        if (!ReferenceEquals(request, Current)) return;

        Question answered = _waiting[0];
        _waiting.RemoveAt(0);
        answered.Answer.TrySetResult(answer != AiAnswer.No);
        if (answer == AiAnswer.UntilItEnds)
        {
            _allowed.Add((PermissionFor(request.Step), request.Server.Id));

            // Those behind it that this allows as well are not worth another press of the button.
            foreach (Question also in _waiting.Where(q => IsAllowed(q.Request)).ToList())
            {
                _waiting.Remove(also);
                also.Answer.TrySetResult(true);
            }
        }

        Changed?.Invoke();
    }

    /// <summary>The tool has ended. What it still waits for is not allowed, nor is anything after this.</summary>
    public void Close()
    {
        _over = true;
        _allowed.Clear();
        foreach (Question question in _waiting) question.Answer.TrySetResult(false);
        _waiting.Clear();
        Changed?.Invoke();
    }
}
