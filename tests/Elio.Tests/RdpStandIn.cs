using System.Collections.Concurrent;
using Elio.Core;

namespace Elio.Tests;

/// <summary>A computer whose desktop can be opened, without the protocol: it lets in whom it is told to, and notes who came.</summary>
internal sealed class RdpStandIn(Func<RdpTarget, bool>? accepts = null) : IRdpConnector
{
    /// <summary>The logins that were tried, in order, as "user / password".</summary>
    public ConcurrentQueue<string> Tried { get; } = new();

    /// <summary>The desktop that was opened last.</summary>
    public Desktop? Open { get; private set; }

    public Task<IRdpSession> ConnectAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation)
    {
        Tried.Enqueue($"{target.User} / {target.Password}");
        return accepts?.Invoke(target) == false
            ? Task.FromException<IRdpSession>(new RdpLoginException("The computer did not accept that."))
            : Task.FromResult<IRdpSession>(Open = new Desktop());
    }

    /// <summary>A desktop that shows nothing, and writes down what is typed into it.</summary>
    internal sealed class Desktop : IRdpSession
    {
        private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Texts as they came, and "key" with its place for each key that was pressed.</summary>
        public List<string> Typed { get; } = [];

        public event Action? FrameChanged { add { } remove { } }

        public event Action<RdpCursorKind, RdpCursor?>? CursorChanged { add { } remove { } }

        public Task Completion => _over.Task;

        /// <summary>The computer ends the session.</summary>
        public void End() => _over.TrySetResult();

        public void Start()
        {
        }

        public void ReadFrame(RdpFrameReader reader)
        {
        }

        public void MouseMove(int x, int y)
        {
        }

        public void MouseButton(RdpPointerButton button, bool pressed)
        {
        }

        public void Wheel(bool vertical, int units)
        {
        }

        public void Key(int scancode, bool pressed)
        {
            if (pressed) Typed.Add($"key {scancode:X2}");
        }

        public void Text(string text) => Typed.Add(text);

        public void ReleaseAll()
        {
        }

        public void Resize(int width, int height)
        {
        }

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }
}
