using Android.Media;
using Elio.Connections;
using Elio.Core;
using Java.Nio;
using Image = Android.Media.Image;

namespace Elio.Android;

/// <summary>H.264 to RGBA with the decoder the device has, which is nearly always a part of its processor made for that.</summary>
internal sealed unsafe class H264Decoder(int width, int height) : IVideoDecoder
{
    private const string Kind = MediaFormat.MimetypeVideoAvc!;

    // In microseconds. A picture is out within a few milliseconds of going in. One that takes longer than this is not
    // waited for: it is shown with the next one, and the Mac sends the last one again when nothing else has changed.
    private const long Patience = 40_000;
    private const long RoomPatience = 10_000;
    private const int RoomTries = 100;

    private readonly MediaCodec.BufferInfo _info = new();
    private MediaCodec? _codec;
    private byte[] _sets = [];
    private long _time;

    /// <summary>
    /// What this device can take. The display of a Mac can be nearly as high as two thirds of its width, and an old phone
    /// may have a decoder that ends at 1088 rows.
    /// </summary>
    public static MacScreenWish Wish()
    {
        const int Frames = 30;
        MediaCodecInfo.VideoCapabilities? able = new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos()?
            .Where(codec => !codec.IsEncoder && codec.GetSupportedTypes()?.Contains(Kind, StringComparer.OrdinalIgnoreCase) == true)
            .Select(codec => codec.GetCapabilitiesForType(Kind)?.VideoCapabilities).FirstOrDefault(video => video is not null);
        int? narrower = able is null ? null : new[] { 1920, 1760, 1600, 1440 }.Cast<int?>().FirstOrDefault(wide => able.IsSizeSupported(wide!.Value, wide.Value * 2 / 3 & ~1), 1280);
        return new MacScreenWish(narrower, Frames);
    }

    public bool Decode(ReadOnlySpan<byte> accessUnit, byte[] rgba)
    {
        try
        {
            (int second, int picture) = AnnexB.Split(accessUnit);
            if (picture > 0 && (_codec is null || !accessUnit[..picture].SequenceEqual(_sets))) Begin(accessUnit[..second], accessUnit[second..picture]);
            if (_codec is not { } codec) return false;

            bool drew = false;
            int room = codec.DequeueInputBuffer(RoomPatience);
            for (int tries = 0; room < 0; tries++)
            {
                // It takes nothing more in while what it has done has not been taken from it.
                if (tries == RoomTries) throw Failed(0);
                drew |= Draw(codec, rgba, patience: 0);
                room = codec.DequeueInputBuffer(RoomPatience);
            }

            ReadOnlySpan<byte> rest = accessUnit[picture..];
            using (ByteBuffer input = codec.GetInputBuffer(room) ?? throw Failed(0))
            {
                if (input.Capacity() < rest.Length) throw Failed(rest.Length);
                rest.CopyTo(new Span<byte>((void*)input.GetDirectBufferAddress(), input.Capacity()));
            }

            codec.QueueInputBuffer(room, 0, rest.Length, _time, picture > 0 ? MediaCodecBufferFlags.KeyFrame : MediaCodecBufferFlags.None);
            _time += 33_333;
            return Draw(codec, rgba, Patience) || drew;
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            throw Failed((int)((ex as MediaCodec.CodecException)?.ErrorCode ?? 0), ex);
        }
    }

    private void Begin(ReadOnlySpan<byte> sequence, ReadOnlySpan<byte> picture)
    {
        End();
        _sets = [.. sequence, .. picture];
        MediaCodec codec = MediaCodec.CreateDecoderByType(Kind);
        _codec = codec;

        using MediaFormat format = MediaFormat.CreateVideoFormat(Kind, width, height);
        format.SetByteBuffer("csd-0", ByteBuffer.Wrap(sequence.ToArray()));
        format.SetByteBuffer("csd-1", ByteBuffer.Wrap(picture.ToArray()));
        format.SetInteger(MediaFormat.KeyColorFormat, (int)MediaCodecCapabilities.Formatyuv420flexible);
        format.SetInteger(MediaFormat.KeyMaxInputSize, width * height);
        format.SetInteger(MediaFormat.KeyPriority, 0);

        // Every picture as soon as it is done, with none held back to be put in order.
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && codec.CodecInfo.GetCapabilitiesForType(Kind)?.IsFeatureSupported("low-latency") == true)
            format.SetInteger(MediaFormat.KeyLowLatency, 1);

        codec.Configure(format, null, null, MediaCodecConfigFlags.None);
        codec.Start();
    }

    // Takes every picture that is ready and draws the last one, which is the one to show.
    private bool Draw(MediaCodec codec, byte[] rgba, long patience)
    {
        int last = -1;
        while (true)
        {
            int index = codec.DequeueOutputBuffer(_info, patience);
            if (index == (int)MediaCodecInfoState.TryAgainLater) break;
            if (index < 0) continue;
            if (last >= 0) codec.ReleaseOutputBuffer(last, false);
            last = index;
            patience = 0;
        }

        if (last < 0) return false;
        try
        {
            using Image image = codec.GetOutputImage(last) ?? throw Failed(0);
            Copy(image, rgba);
        }
        finally
        {
            codec.ReleaseOutputBuffer(last, false);
        }

        return true;
    }

    private void Copy(Image image, byte[] rgba)
    {
        // A decoder works in blocks of sixteen, so there can be rows below the picture that are not of it.
        int wide = Math.Min(width, image.CropRect?.Width() ?? image.Width), high = Math.Min(height, image.CropRect?.Height() ?? image.Height);
        Image.Plane[] planes = image.GetPlanes() ?? throw Failed(0);
        if (planes.Length < 3) throw Failed(planes.Length);

        using ByteBuffer? light = planes[0].Buffer, blue = planes[1].Buffer, red = planes[2].Buffer;
        int lightStride = planes[0].RowStride, stride = planes[1].RowStride, step = planes[1].PixelStride;
        long chroma = ((long)stride * (high / 2 - 1)) + ((long)step * (wide / 2 - 1)) + 1;
        if (light is null || blue is null || red is null || planes[0].PixelStride != 1 || planes[2].RowStride != stride || planes[2].PixelStride != step ||
            light.Capacity() < ((long)lightStride * (high - 1)) + wide || blue.Capacity() < chroma || red.Capacity() < chroma) throw Failed(light?.Capacity() ?? 0);

        VideoColors.ToRgba(light.GetDirectBufferAddress(), lightStride, blue.GetDirectBufferAddress(), red.GetDirectBufferAddress(), stride, step, wide, high, rgba, width);
        foreach (Image.Plane plane in planes) plane.Dispose();
    }

    private static InvalidOperationException Failed(int code, Exception? inner = null) => new(L.T("The video from the Mac could not be decoded (0x{0}).", code.ToString("X8")), inner);

    private void End()
    {
        if (_codec is not { } codec) return;
        _codec = null;
        codec.Release();
        codec.Dispose();
    }

    public void Dispose()
    {
        End();
        _info.Dispose();
    }
}
