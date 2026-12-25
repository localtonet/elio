using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;

namespace Elio.Tests;

/// <summary>
/// The server's side of Network Level Authentication, as a Windows computer does it: NTLM ([MS-NLMP]) inside CredSSP
/// ([MS-CSSP]). It knows one user, and checks what it is told down to the password it is handed at the end.
/// </summary>
internal sealed class RdpServerLogin(byte[] publicKey, Version windows)
{
    public const string User = "someone", Password = "not-a-real-password";

    // What Windows keeps of that password: the MD4 of its characters.
    private static readonly byte[] PasswordHash = Convert.FromHexString("324afb390af597313897a8be3c14f6da");

    private static readonly byte[] Challenge = [1, 2, 3, 4, 5, 6, 7, 8];
    private Direction? _incoming, _outgoing;

    public async Task RunAsync(Stream stream, CancellationToken limit)
    {
        // First the client only says hello.
        await ReadAsync(stream, limit);
        await WriteAsync(stream, 1, Token(ChallengeMessage()), limit);

        Dictionary<int, byte[]> proof = await ReadAsync(stream, limit);
        TakeKeys(proof[1]);

        // Both sides show that they have seen the same certificate, over what only they can encrypt.
        Assert.Equal(Binding("CredSSP Client-To-Server Binding Hash\0"), _incoming!.Open(proof[3]));
        byte[] Binding(string purpose) => SHA256.HashData([.. Encoding.ASCII.GetBytes(purpose), .. proof[5], .. publicKey]);
        await WriteAsync(stream, 3, _outgoing!.Seal(Binding("CredSSP Server-To-Client Binding Hash\0")), limit);

        // Only then does the client hand over the password.
        AsnReader credentials = new AsnReader(_incoming.Open((await ReadAsync(stream, limit))[2]), AsnEncodingRules.DER).ReadSequence();
        credentials.ReadSequence(Tag(0));
        AsnReader password = new AsnReader(Explicit(credentials, 1).ReadOctetString(), AsnEncodingRules.DER).ReadSequence();
        Explicit(password, 0).ReadOctetString();
        Assert.Equal(User, Encoding.Unicode.GetString(Explicit(password, 1).ReadOctetString()));
        Assert.Equal(Password, Encoding.Unicode.GetString(Explicit(password, 2).ReadOctetString()));
    }

    private byte[] ChallengeMessage()
    {
        // The computer's name, twice, and the end of the list.
        byte[] name = Encoding.Unicode.GetBytes("STANDIN");
        byte[] about = [2, 0, (byte)name.Length, 0, .. name, 1, 0, (byte)name.Length, 0, .. name, 0, 0, 0, 0];
        return
        [
            .. "NTLMSSP\0"u8, 2, 0, 0, 0,
            .. Place(name.Length, 56), .. Convert.FromHexString("35828AE2"), .. Challenge, .. new byte[8], .. Place(about.Length, 56 + name.Length),
            (byte)windows.Major, (byte)windows.Minor, (byte)windows.Build, (byte)(windows.Build >> 8), 0, 0, 0, 15,
            .. name, .. about,
        ];

        static byte[] Place(int length, int at) => [(byte)length, 0, (byte)length, 0, (byte)at, 0, 0, 0];
    }

    private void TakeKeys(byte[] token)
    {
        byte[] message = new AsnReader(token, AsnEncodingRules.DER).ReadSequence().ReadSequence().ReadSequence(Tag(0)).ReadOctetString();
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8)));
        byte[] answer = Part(20), domain = Part(28), user = Part(36), sessionKey = Part(52);
        Assert.Equal(User, Encoding.Unicode.GetString(user));

        byte[] own = Keyed(PasswordHash, [.. Encoding.Unicode.GetBytes(User.ToUpperInvariant()), .. domain]);
        Assert.Equal(Keyed(own, [.. Challenge, .. answer[16..]]), answer[..16]);
        byte[] key = new Rc4(Keyed(own, answer[..16])).Apply(sessionKey);
        _incoming = new Direction(key, "client-to-server");
        _outgoing = new Direction(key, "server-to-client");

        byte[] Part(int at)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(at)), from = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(at + 4));
            return message[from..(from + length)];
        }
    }

    private static byte[] Keyed(byte[] key, byte[] data) => HMACMD5.HashData(key, data);

    // What the two send each other is one sequence, whose parts are known by their numbers.
    private static async Task<Dictionary<int, byte[]>> ReadAsync(Stream stream, CancellationToken limit)
    {
        var start = new byte[2];
        await stream.ReadExactlyAsync(start, limit);
        var more = new byte[start[1] < 0x80 ? 0 : start[1] & 0x7F];
        await stream.ReadExactlyAsync(more, limit);
        var rest = new byte[more.Length == 0 ? start[1] : more.Aggregate(0, (sum, value) => sum << 8 | value)];
        await stream.ReadExactlyAsync(rest, limit);

        AsnReader sequence = new AsnReader((byte[])[.. start, .. more, .. rest], AsnEncodingRules.DER).ReadSequence();
        var parts = new Dictionary<int, byte[]>();
        while (sequence.HasData)
        {
            int number = sequence.PeekTag().TagValue;
            AsnReader part = Explicit(sequence, number);
            parts[number] = part.PeekTag().TagValue == (int)UniversalTagNumber.OctetString ? part.ReadOctetString() : part.ReadEncodedValue().ToArray();
        }

        return parts;
    }

    private static async Task WriteAsync(Stream stream, int number, byte[] part, CancellationToken limit)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger(6);
            using (writer.PushSequence(Tag(number)))
            {
                if (number == 1) writer.WriteEncodedValue(part);
                else writer.WriteOctetString(part);
            }
        }

        await stream.WriteAsync(writer.Encode(), limit);
    }

    private static byte[] Token(byte[] message)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence(Tag(0)))
            writer.WriteOctetString(message);
        return writer.Encode();
    }

    private static AsnReader Explicit(AsnReader reader, int number) => reader.ReadSequence(Tag(number));

    private static Asn1Tag Tag(int number) => new(TagClass.ContextSpecific, number, isConstructed: true);

    /// <summary>What goes one way: encrypted, and with a mark that nobody else could make.</summary>
    private sealed class Direction(byte[] key, string name)
    {
        private readonly byte[] _signing = MD5.HashData([.. key, .. Encoding.ASCII.GetBytes($"session key to {name} signing key magic constant\0")]);
        private readonly Rc4 _cipher = new(MD5.HashData([.. key, .. Encoding.ASCII.GetBytes($"session key to {name} sealing key magic constant\0")]));
        private int _number;

        public byte[] Seal(byte[] message)
        {
            byte[] hidden = _cipher.Apply(message);
            return [.. Mark(message), .. hidden];
        }

        public byte[] Open(byte[] message)
        {
            byte[] shown = _cipher.Apply(message[16..]);
            Assert.Equal(Mark(shown), message[..16]);
            return shown;
        }

        private byte[] Mark(byte[] message)
        {
            var number = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(number, _number++);
            return [1, 0, 0, 0, .. _cipher.Apply(Keyed(_signing, [.. number, .. message])[..8]), .. number];
        }
    }

    private sealed class Rc4
    {
        private readonly byte[] _state = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        private byte _i, _j;

        public Rc4(byte[] key)
        {
            byte j = 0;
            for (int i = 0; i < 256; i++)
            {
                j += (byte)(_state[i] + key[i % key.Length]);
                (_state[i], _state[j]) = (_state[j], _state[i]);
            }
        }

        public byte[] Apply(byte[] data) => [.. data.Select(value => (byte)(value ^ Next()))];

        private byte Next()
        {
            _j += _state[++_i];
            (_state[_i], _state[_j]) = (_state[_j], _state[_i]);
            return _state[(byte)(_state[_i] + _state[_j])];
        }
    }
}
