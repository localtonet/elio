using System.Collections.Concurrent;
using Elio.Core;

namespace Elio.Tests;

/// <summary>A computer whose desktop can be opened, without the protocol: it lets in whom it is told to, and notes who came.</summary>
internal sealed class RdpStandIn(Func<RdpTarget, bool>? accepts = null) : IRdpConnector
{
    /// <summary>The logins that were tried, in order, as "user / password".</summary>
    public ConcurrentQueue<string> Tried { get; } = new();

    /// <summary>What was asked for the last time.</summary>
    public RdpTarget? Asked { get; private set; }

    /// <summary>Whether there is nothing on the computer that would answer.</summary>
    public bool Absent { get; init; }

    /// <summary>Whether its desktops draw letters and windows larger when they are told to.</summary>
    public bool Scales { get; init; }

    /// <summary>The folder its desktops have as a drive for dropped files, or null for desktops without one.</summary>
    public string? DropFolder { get; init; }

    /// <summary>The desktop that was opened last.</summary>
    public Desktop? Open { get; private set; }

    public Task<IRdpSession> ConnectAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation)
    {
        Tried.Enqueue($"{target.User} / {target.Password}");
        Asked = target;
        return Absent ? Task.FromException<IRdpSession>(new RdpNoAnswerException(new EndOfStreamException("Nothing here.")))
            : accepts?.Invoke(target) == false ? Task.FromException<IRdpSession>(new RdpLoginException("The computer did not accept that."))
            : Task.FromResult<IRdpSession>(Open = new Desktop { Scales = Scales, DropFolder = DropFolder });
    }

    /// <summary>A desktop that writes down what is typed into it and what the mouse does. It shows nothing until it is told to.</summary>
    internal sealed class Desktop : IRdpSession
    {
        private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private (int Width, int Height)? _picture;

        /// <summary>Texts as they came, and "key" with its place for each key that was pressed.</summary>
        public List<string> Typed { get; } = [];

        /// <summary>Each key as it went down and up, such as "+38" and "-38", and "up" where all were let go of.</summary>
        public List<string> Keys { get; } = [];

        /// <summary>The buttons of the mouse as they went down and up, such as "Left down", and "wheel" each time it turned.</summary>
        public List<string> Clicked { get; } = [];

        /// <summary>Where the pointer was moved to last.</summary>
        public (int X, int Y) Pointer { get; set; }

        /// <summary>The sizes that were asked for, in order, each with how large everything is to be on it.</summary>
        public List<(int Width, int Height, int Scale)> Sizes { get; } = [];

        public bool Scales { get; init; }

        public string? DropFolder { get; init; }

        public string? DropDrive => DropFolder is null ? null : "Elio";

        public event Action? FrameChanged;

        public event Action<RdpCursorKind, RdpCursor?>? CursorChanged;

        public Task Completion => _over.Task;

        /// <summary>The computer ends the session.</summary>
        public void End() => _over.TrySetResult();

        /// <summary>Sends a picture of this size, with nothing on it.</summary>
        public void Show(int width, int height)
        {
            _picture = (width, height);
            FrameChanged?.Invoke();
        }

        /// <summary>Gives the pointer another shape.</summary>
        public void Point(RdpCursor shape) => CursorChanged?.Invoke(RdpCursorKind.Custom, shape);

        public void Start()
        {
        }

        public void ReadFrame(RdpFrameReader reader)
        {
            if (_picture is not var (width, height)) return;
            reader(new byte[width * height * 4], width, height, new RdpRect(0, 0, width, height));
        }

        public void MouseMove(int x, int y) => Pointer = (x, y);

        public void MouseButton(RdpPointerButton button, bool pressed) => Clicked.Add($"{button} {(pressed ? "down" : "up")}");

        public void Wheel(bool vertical, int units) => Clicked.Add("wheel");

        public void Key(int scancode, bool pressed)
        {
            Keys.Add($"{(pressed ? '+' : '-')}{scancode:X2}");
            if (pressed) Typed.Add($"key {scancode:X2}");
        }

        public void Text(string text) => Typed.Add(text);

        public void ReleaseAll() => Keys.Add("up");

        public void Resize(int width, int height, int scale = 100) => Sizes.Add((width, height, scale));

        public ValueTask DisposeAsync()
        {
            End();
            return ValueTask.CompletedTask;
        }
    }
}
