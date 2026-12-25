using System.Buffers.Binary;
using Devolutions.IronRdp;

namespace Elio.Rdp;

/// <summary>
/// The channel over which a server hears what its desktop is shown on ([MS-RDPEDISP]): how many pixels there are, and how
/// large letters and windows are to be. The library has a way of its own to say the first, but none for the second.
/// </summary>
internal sealed class DisplayChannel : IDisposable
{
    private const string Name = "Microsoft::Windows::RDS::DisplayControl";
    private const uint Capabilities = 5, MonitorLayout = 2;

    // Far more than a server ever has under way on a channel that is written to when a window changes its size.
    private readonly DirectDvcEventQueue _news = DirectDvcEventQueue.New(256);
    private (uint Channel, ulong Endpoint)? _open;

    /// <summary>Whether the server has said that it listens. Until then nothing may be said to it.</summary>
    public bool IsReady { get; private set; }

    /// <summary>What the server was told last since it began to listen. Null when that is nothing.</summary>
    public (int Width, int Height, int Scale)? Told { get; private set; }

    /// <summary>Offers the channel to the server. Call before connecting.</summary>
    public void Attach(ClientConnector connector)
    {
        DirectDvcConfig config = DirectDvcConfig.New(_news.Sink);
        config.AddChannel(Name);
        connector.WithDynamicChannelDirect(config);
    }

    /// <summary>Takes in what the server did with the channel since the last call.</summary>
    public void Update()
    {
        while (_news.NextEvent() is { } news)
        {
            using (news)
            {
                switch (news.Kind)
                {
                    // A server can close it and open it anew, as when somebody logs in. It then remembers nothing.
                    case DirectDvcEventKind.Opened:
                        _open = (news.ChannelId, news.EndpointId);
                        IsReady = false;
                        Told = null;
                        break;
                    case DirectDvcEventKind.Data when _open?.Endpoint == news.EndpointId:
                        using (VecU8 data = news.TakeData())
                        {
                            var message = new byte[(int)data.Size];
                            data.Fill(message);
                            if (message.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(message) == Capabilities) IsReady = true;
                        }

                        break;
                    case DirectDvcEventKind.Closed when _open?.Endpoint == news.EndpointId:
                        _open = null;
                        IsReady = false;
                        break;
                }
            }
        }
    }

    /// <summary>What to send to the server to tell it this. Only while it <see cref="IsReady"/>.</summary>
    public VecU8 Tell(ActiveStage stage, int width, int height, int scale)
    {
        (uint channel, ulong endpoint) = _open ?? throw new InvalidOperationException("The channel is not open.");
        VecU8 frame = stage.SendDirectDvcData(channel, endpoint, Layout(width, height, scale));
        Told = (width, height, scale);
        return frame;
    }

    /// <summary>One monitor with nothing beside it.</summary>
    internal static byte[] Layout(int width, int height, int scale)
    {
        int[] values =
        [
            (int)MonitorLayout, 56, 40, 1,
            1, 0, 0, width, height, Millimetres(width, scale), Millimetres(height, scale), 0, scale, StoreScale(scale),
        ];

        var message = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(i * 4), values[i]);
        return message;
    }

    /// <summary>
    /// How long a side of a monitor is on which everything has the right size at this scale. At 100 percent there are 96
    /// pixels to an inch.
    /// </summary>
    public static int Millimetres(int pixels, int scale) => (int)Math.Round(pixels * 25.4 / (0.96 * scale));

    /// <summary>The scale for what comes from the Windows Store, which is told apart and has only these three.</summary>
    public static int StoreScale(int scale) => scale < 120 ? 100 : scale < 160 ? 140 : 180;

    public void Dispose() => _news.Dispose();
}
