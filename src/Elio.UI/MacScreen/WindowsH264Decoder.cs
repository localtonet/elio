using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Elio.Core;

namespace Elio.UI.MacScreen;

/// <summary>
/// H.264 to RGBA with the decoder Windows brings in Media Foundation. It is spoken to through its method tables,
/// which needs nothing that trimming could take away. It belongs to the thread that made it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsH264Decoder : IVideoDecoder
{
    private const int NotAccepting = unchecked((int)0xC00D36B5);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);

    private static Guid DecoderClass = new("62CE7E72-4C71-4d20-B15D-452831A87D9D");
    private static Guid TransformInterface = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static Guid Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static Guid H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static Guid Nv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    private readonly int _width;
    private readonly int _height;
    private readonly bool _uninitialize;
    private void* _transform;
    private void* _picture;
    private void* _held;
    private int _stride;
    private int _rows;
    private long _time;

    public WindowsH264Decoder(int width, int height)
    {
        (_width, _height) = (width, height);
        _uninitialize = CoInitializeEx(null, 0) >= 0;
        Check(MFStartup(0x20070, 0));
        try
        {
            void* transform;
            fixed (Guid* kind = &DecoderClass)
            fixed (Guid* face = &TransformInterface)
                Check(CoCreateInstance(kind, null, 1, face, &transform));
            _transform = transform;

            // A picture for every one that goes in, with none held back to be put in order.
            void* attributes;
            Check(((delegate* unmanaged<void*, void**, int>)Method(_transform, 8))(_transform, &attributes));
            fixed (Guid* name = &LowLatency) ((delegate* unmanaged<void*, Guid*, uint, int>)Method(attributes, 21))(attributes, name, 1);
            Release(attributes);

            void* input;
            Check(MFCreateMediaType(&input));
            SetGuid(input, ref MajorType, ref Video);
            SetGuid(input, ref SubType, ref H264);
            fixed (Guid* name = &FrameSize) Check(((delegate* unmanaged<void*, Guid*, ulong, int>)Method(input, 22))(input, name, ((ulong)width << 32) | (uint)height));
            int set = ((delegate* unmanaged<void*, uint, void*, uint, int>)Method(_transform, 15))(_transform, 0, input, 0);
            Release(input);
            Check(set);

            SelectOutput();
            Message(0x10000000);
            Message(0x10000003);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Decode(ReadOnlySpan<byte> accessUnit, byte[] rgba)
    {
        if (_transform is null || accessUnit.IsEmpty) return false;

        void* sample = SampleHolding(accessUnit.Length, out void* buffer);
        try
        {
            byte* target;
            Check(((delegate* unmanaged<void*, byte**, uint*, uint*, int>)Method(buffer, 3))(buffer, &target, null, null));
            accessUnit.CopyTo(new Span<byte>(target, accessUnit.Length));
            Check(((delegate* unmanaged<void*, int>)Method(buffer, 4))(buffer));
            Check(((delegate* unmanaged<void*, uint, int>)Method(buffer, 6))(buffer, (uint)accessUnit.Length));

            Check(((delegate* unmanaged<void*, long, int>)Method(sample, 36))(sample, _time));
            _time += 166_667;

            var process = (delegate* unmanaged<void*, uint, void*, uint, int>)Method(_transform, 24);
            int result = process(_transform, 0, sample, 0);
            bool drew = false;
            if (result == NotAccepting)
            {
                drew = Drain(rgba);
                result = process(_transform, 0, sample, 0);
            }

            Check(result);
            return Drain(rgba) || drew;
        }
        finally
        {
            Release(buffer);
            Release(sample);
        }
    }

    // Takes every picture that is ready. Only the last one is left in the buffer, which is the one to show.
    private bool Drain(byte[] rgba)
    {
        bool drew = false;
        while (true)
        {
            // The decoder will not write after what is there from the last picture.
            Check(((delegate* unmanaged<void*, uint, int>)Method(_held, 6))(_held, 0));
            var output = new OutputBuffer { Sample = _picture };
            uint status;
            int result = ((delegate* unmanaged<void*, uint, uint, OutputBuffer*, uint*, int>)Method(_transform, 25))(_transform, 0, 1, &output, &status);
            if (output.Events is not null) Release(output.Events);
            if (result == NeedMoreInput) return drew;
            if (result == StreamChange)
            {
                SelectOutput();
                continue;
            }

            Check(result);
            Convert(rgba);
            drew = true;
        }
    }

    // NV12 is what it is asked for, and the sample it writes into is made to that size.
    private void SelectOutput()
    {
        for (uint index = 0; ; index++)
        {
            void* type;
            Check(((delegate* unmanaged<void*, uint, uint, void**, int>)Method(_transform, 14))(_transform, 0, index, &type));
            try
            {
                Guid subtype;
                fixed (Guid* name = &SubType) Check(((delegate* unmanaged<void*, Guid*, Guid*, int>)Method(type, 10))(type, name, &subtype));
                if (subtype != Nv12) continue;

                Check(((delegate* unmanaged<void*, uint, void*, uint, int>)Method(_transform, 16))(_transform, 0, type, 0));

                ulong size;
                fixed (Guid* name = &FrameSize) Check(((delegate* unmanaged<void*, Guid*, ulong*, int>)Method(type, 8))(type, name, &size));
                uint stride;
                fixed (Guid* name = &DefaultStride)
                {
                    if (((delegate* unmanaged<void*, Guid*, uint*, int>)Method(type, 7))(type, name, &stride) < 0) stride = (uint)(size >> 32);
                }

                // Coded in blocks of sixteen, so there can be rows below the picture that are not of it.
                (_stride, _rows) = ((int)stride, (int)(uint)size);
                break;
            }
            finally
            {
                Release(type);
            }
        }

        StreamInfo info;
        Check(((delegate* unmanaged<void*, uint, StreamInfo*, int>)Method(_transform, 7))(_transform, 0, &info));
        ReleasePicture();
        _picture = SampleHolding((int)Math.Max(info.Size, (uint)(_stride * _rows * 3 / 2)), out _held);
    }

    private void ReleasePicture()
    {
        if (_picture is null) return;
        Release(_held);
        Release(_picture);
        _held = _picture = null;
    }

    private static void* SampleHolding(int bytes, out void* buffer)
    {
        void* made;
        Check(MFCreateMemoryBuffer((uint)bytes, &made));
        void* sample;
        Check(MFCreateSample(&sample));
        Check(((delegate* unmanaged<void*, void*, int>)Method(sample, 42))(sample, made));
        buffer = made;
        return sample;
    }

    // BT.709 in video range, which is what the Mac encodes.
    private void Convert(byte[] rgba)
    {
        void* buffer;
        Check(((delegate* unmanaged<void*, void**, int>)Method(_picture, 41))(_picture, &buffer));
        try
        {
            byte* source;
            uint length;
            Check(((delegate* unmanaged<void*, byte**, uint*, uint*, int>)Method(buffer, 3))(buffer, &source, null, &length));
            try
            {
                int width = Math.Min(_width, _stride) & ~1, height = Math.Min(_height, _rows) & ~1;
                if (length < (long)_stride * _rows * 3 / 2 || rgba.Length < _width * _height * 4) return;

                nint luma = (nint)source, chroma = (nint)(source + ((long)_stride * _rows));
                int stride = _stride, across = _width;
                fixed (byte* first = rgba)
                {
                    nint target = (nint)first;
                    Parallel.For(0, height / 2, row =>
                    {
                        byte* y0 = (byte*)luma + (2 * row * stride), y1 = y0 + stride;
                        byte* uv = (byte*)chroma + (row * stride);
                        uint* out0 = (uint*)target + (2 * row * across), out1 = out0 + across;
                        for (int x = 0; x < width; x += 2)
                        {
                            int u = uv[x] - 128, v = uv[x + 1] - 128;
                            int red = (459 * v) + 128, green = (-55 * u) - (136 * v) + 128, blue = (541 * u) + 128;
                            out0[x] = Pixel(y0[x], red, green, blue);
                            out0[x + 1] = Pixel(y0[x + 1], red, green, blue);
                            out1[x] = Pixel(y1[x], red, green, blue);
                            out1[x + 1] = Pixel(y1[x + 1], red, green, blue);
                        }
                    });
                }
            }
            finally
            {
                ((delegate* unmanaged<void*, int>)Method(buffer, 4))(buffer);
            }
        }
        finally
        {
            Release(buffer);
        }

        static uint Pixel(byte luma, int red, int green, int blue)
        {
            int light = 298 * (luma - 16);
            return Clamp(light + red) | (Clamp(light + green) << 8) | (Clamp(light + blue) << 16) | 0xFF000000;
        }

        static uint Clamp(int value) => (uint)Math.Clamp(value >> 8, 0, 255);
    }

    public void Dispose()
    {
        ReleasePicture();
        if (_transform is null) return;
        Release(_transform);
        _transform = null;
        MFShutdown();
        if (_uninitialize) CoUninitialize();
    }

    private void Message(int message) => Check(((delegate* unmanaged<void*, int, nuint, int>)Method(_transform, 23))(_transform, message, 0));

    private static void SetGuid(void* attributes, ref Guid name, ref Guid value)
    {
        fixed (Guid* key = &name)
        fixed (Guid* held = &value)
            Check(((delegate* unmanaged<void*, Guid*, Guid*, int>)Method(attributes, 24))(attributes, key, held));
    }

    private static void* Method(void* instance, int index) => (*(void***)instance)[index];

    private static void Release(void* instance) => ((delegate* unmanaged<void*, uint>)Method(instance, 2))(instance);

    private static void Check(int result)
    {
        if (result < 0) throw new InvalidOperationException(L.T("The video from the Mac could not be decoded (0x{0}).", result.ToString("X8")));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputBuffer
    {
        public uint Stream;
        public void* Sample;
        public uint Status;
        public void* Events;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(void* reserved, uint model);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(Guid* kind, void* outer, uint context, Guid* face, void** instance);

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(void** type);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(void** sample);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint bytes, void** buffer);
}
