using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Elio.Core;

/// <summary>The hash a one-time code is worked out with. Nearly every server and authenticator app uses SHA-1.</summary>
public enum OneTimeHash
{
    Sha1,
    Sha256,
    Sha512,
}

/// <summary>
/// The key the one-time codes of a login are worked out from, and how: what a server shows, as a QR code or as a row
/// of letters, when two-step login is set up on it. The codes are the time-based ones of RFC 6238 (TOTP), the kind an
/// authenticator app shows.
/// </summary>
/// <remarks>
/// A class and not a record, so that printing one can never print the key. The key is kept in the vault and nowhere
/// else: under <see cref="SecretId"/>, that of the server for its own login and that of the identity for a login the
/// keychain supplies. Whoever can open the vault therefore has the password and the key both, which is what the user
/// chooses when they save one here.
/// </remarks>
public sealed class OneTimeKey
{
    public const int UsualDigits = 6;
    public const int UsualPeriod = 30;

    // RFC 4226 asks for six digits at the least, and RFC 6238 knows codes of up to eight.
    private const int FewestDigits = 6;
    private const int MostDigits = 8;

    // A day. No server changes its codes more slowly than that, and a larger number is a slip of the hand.
    private const int LongestPeriod = 86400;

    // Ten bytes are the sixteen letters of the shortest keys in use, and the least Google Authenticator takes.
    // What is shorter was pasted by mistake: a code, for one, when its digits happen to be letters of the alphabet.
    private const int FewestKeyBytes = 10;

    // A key or an address is a few hundred characters at the very most.
    private const int LongestText = 4096;

    private const string Scheme = "otpauth://";

    private static readonly byte[] SecretContext = "elio-one-time-secret"u8.ToArray();

    private readonly byte[] _secret;

    private OneTimeKey(byte[] secret, OneTimeHash hash, int digits, int period)
    {
        (_secret, Hash, Digits, Period) = (secret, hash, digits, period);
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Write())));
    }

    public OneTimeHash Hash { get; }

    /// <summary>How many digits a code has.</summary>
    public int Digits { get; }

    /// <summary>How many seconds one code is good for.</summary>
    public int Period { get; }

    /// <summary>
    /// Tells this key from any other without giving it away: a hash of the key and its settings. It is what the
    /// record of codes already given out is kept under, so that the key itself is held in one place less.
    /// </summary>
    public string Fingerprint { get; }

    /// <summary>
    /// Where the vault keeps the key of a server's own login, or of an identity. The vault holds one secret per id and
    /// their own id is taken by the password, so this is another id worked out from the first: the same on every device,
    /// which lets the key sync and go into a backup like the password beside it. It is not part of that other secret,
    /// not even an identity's, which has room for it: a version of Elio that knows nothing of such keys drops it there
    /// when the identity is edited, and leaves alone what it finds under an id it does not know.
    /// </summary>
    public static Guid SecretId(Guid owner) =>
        new(SHA256.HashData([.. SecretContext, .. owner.ToByteArray()]).AsSpan(0, 16));

    /// <summary>
    /// Reads what the user pasted: the address a QR code holds (otpauth://totp/...), or the bare key in Base32.
    /// Never throws, whatever the text.
    /// </summary>
    /// <param name="problem">What is wrong with the text, in words for the user. Empty when it is a key.</param>
    /// <returns>The key, or null when the text is not one.</returns>
    public static OneTimeKey? Parse(string? text, out string problem)
    {
        string pasted = text?.Trim() ?? string.Empty;
        if (pasted.Length is 0 or > LongestText) return Refuse(NotAKey(), out problem);

        return pasted.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            ? FromAddress(pasted[Scheme.Length..], out problem)
            : FromSecret(pasted, OneTimeHash.Sha1, UsualDigits, UsualPeriod, out problem);
    }

    /// <summary>Reads what the vault holds, which is what <see cref="Write"/> produced. Null for nothing, or for text that is not a key.</summary>
    public static OneTimeKey? Read(string? stored) => string.IsNullOrWhiteSpace(stored) ? null : Parse(stored, out _);

    /// <summary>
    /// The key as the vault keeps it: an address with nothing in it but what the codes are worked out from. The
    /// account name and the issuer an address may carry are left out, and the key is written one way only, so that
    /// the same key is the same text on every device.
    /// </summary>
    public string Write()
    {
        string hash = Hash switch
        {
            OneTimeHash.Sha256 => "SHA256",
            OneTimeHash.Sha512 => "SHA512",
            _ => "SHA1",
        };
        return string.Create(CultureInfo.InvariantCulture, $"{Scheme}totp/?secret={Base32.Encode(_secret)}&algorithm={hash}&digits={Digits}&period={Period}");
    }

    /// <summary>Which of the periods since 1970 a moment falls in. That number is what a code is worked out from.</summary>
    public long StepAt(DateTimeOffset time)
    {
        long seconds = time.ToUnixTimeSeconds();
        long step = seconds / Period;

        // Rounded down for a time before 1970 as well, where dividing rounds towards zero.
        return seconds < 0 && seconds % Period != 0 ? step - 1 : step;
    }

    /// <summary>How long it is from a moment until a period begins. Zero for one that has begun.</summary>
    public TimeSpan Until(long step, DateTimeOffset time)
    {
        double seconds = ((double)step * Period) - (time.ToUnixTimeMilliseconds() / 1000.0);
        return seconds <= 0 ? TimeSpan.Zero
            : seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue
            : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>The code that is good at a moment.</summary>
    public string CodeAt(DateTimeOffset time) => CodeFor(StepAt(time));

    /// <summary>The code of one period, as RFC 6238 works it out.</summary>
    public string CodeFor(long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);

        Span<byte> mac = stackalloc byte[HMACSHA512.HashSizeInBytes];
        int length = Hash switch
        {
            OneTimeHash.Sha256 => HMACSHA256.HashData(_secret, counter, mac),
            OneTimeHash.Sha512 => HMACSHA512.HashData(_secret, counter, mac),
            _ => HMACSHA1.HashData(_secret, counter, mac),
        };

        // RFC 4226, 5.3: the last four bits say where in the hash the number is taken from, and its top bit is
        // dropped so that it reads the same whether or not a system takes numbers to have a sign.
        int offset = mac[length - 1] & 0x0f;
        int number = BinaryPrimitives.ReadInt32BigEndian(mac.Slice(offset, sizeof(int))) & 0x7fffffff;

        int modulus = 1;
        for (int i = 0; i < Digits; i++) modulus *= 10;
        return (number % modulus).ToString(CultureInfo.InvariantCulture).PadLeft(Digits, '0');
    }

    // What comes after "otpauth://": the kind of code, a name nobody here needs, and the settings.
    private static OneTimeKey? FromAddress(string rest, out string problem)
    {
        int fragment = rest.IndexOf('#');
        if (fragment >= 0) rest = rest[..fragment];

        int queryAt = rest.IndexOf('?');
        string head = queryAt < 0 ? rest : rest[..queryAt];
        string query = queryAt < 0 ? string.Empty : rest[(queryAt + 1)..];

        int slash = head.IndexOf('/');
        string kind = slash < 0 ? head : head[..slash];
        if (kind.Equals("hotp", StringComparison.OrdinalIgnoreCase))
            return Refuse(L.T("This address is for counter-based codes (HOTP), which are not supported. Elio works out time-based codes (TOTP) only."), out problem);
        if (!kind.Equals("totp", StringComparison.OrdinalIgnoreCase)) return Refuse(NotAKey(), out problem);

        string? secret = null, algorithm = null, digitsText = null, periodText = null;
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string name = equals < 0 ? pair : pair[..equals];
            string value = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);

            // A setting written twice leaves it open which one is meant, and guessing would give wrong codes.
            bool twice = false;
            if (name.Equals("secret", StringComparison.OrdinalIgnoreCase)) (twice, secret) = (secret is not null, value);
            else if (name.Equals("algorithm", StringComparison.OrdinalIgnoreCase)) (twice, algorithm) = (algorithm is not null, value);
            else if (name.Equals("digits", StringComparison.OrdinalIgnoreCase)) (twice, digitsText) = (digitsText is not null, value);
            else if (name.Equals("period", StringComparison.OrdinalIgnoreCase)) (twice, periodText) = (periodText is not null, value);
            if (twice) return Refuse(NotAKey(), out problem);
        }

        if (string.IsNullOrWhiteSpace(secret)) return Refuse(L.T("This address has no key in it."), out problem);

        var hash = OneTimeHash.Sha1;
        if (algorithm is not null)
        {
            switch (algorithm.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant())
            {
                case "SHA1":
                    break;
                case "SHA256":
                    hash = OneTimeHash.Sha256;
                    break;
                case "SHA512":
                    hash = OneTimeHash.Sha512;
                    break;
                default:
                    return Refuse(L.T("This key asks for a hash other than SHA-1, SHA-256 and SHA-512, which is not supported."), out problem);
            }
        }

        int digits = UsualDigits;
        if (digitsText is not null && (!int.TryParse(digitsText, NumberStyles.None, CultureInfo.InvariantCulture, out digits) || digits is < FewestDigits or > MostDigits))
            return Refuse(L.T("A code has 6 to 8 digits, and this key asks for another number."), out problem);

        int period = UsualPeriod;
        if (periodText is not null && (!int.TryParse(periodText, NumberStyles.None, CultureInfo.InvariantCulture, out period) || period is < 1 or > LongestPeriod))
            return Refuse(L.T("The time a code of this key is good for is not between 1 second and a day."), out problem);

        return FromSecret(secret, hash, digits, period, out problem);
    }

    private static OneTimeKey? FromSecret(string secret, OneTimeHash hash, int digits, int period, out string problem)
    {
        if (Base32.Decode(secret) is not byte[] key) return Refuse(L.T("The key may only hold the letters A to Z and the digits 2 to 7."), out problem);
        if (key.Length < FewestKeyBytes) return Refuse(L.T("This key is too short to be one: a key has at least 16 letters and digits."), out problem);

        problem = string.Empty;
        return new OneTimeKey(key, hash, digits, period);
    }

    private static string NotAKey() => L.T("This is not a key for one-time codes. Paste the key itself, or the address that starts with otpauth://.");

    private static OneTimeKey? Refuse(string why, out string problem)
    {
        problem = why;
        return null;
    }
}

/// <summary>
/// Base32 as RFC 4648 has it, which is how the key for one-time codes is written down: the letters A to Z and the
/// digits 2 to 7, five bits to a character.
/// </summary>
internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>The bytes as capital letters and digits, without the padding at the end.</summary>
    public static string Encode(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder(((data.Length * 8) + 4) / 5);
        int buffer = 0;
        int bits = 0;
        foreach (byte value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0) text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return text.ToString();
    }

    /// <summary>
    /// The bytes a text stands for, or null when it is not Base32. Small and capital letters are the same; spaces
    /// and dashes, which keys are printed with to make them readable, are passed over, and so is the padding at the
    /// end. Bits left over after the last whole byte are dropped, as authenticator apps drop them: a key that some
    /// service made as a row of random letters need not come out even.
    /// </summary>
    public static byte[]? Decode(string? text)
    {
        if (text is null) return null;

        var bytes = new List<byte>(text.Length * 5 / 8);
        int buffer = 0;
        int bits = 0;
        bool padded = false;
        foreach (char c in text)
        {
            if (c == '-' || char.IsWhiteSpace(c)) continue;
            if (c == '=')
            {
                padded = true;
                continue;
            }

            // Padding ends a key. A letter after it means the text is something else.
            if (padded) return null;

            int value = c switch
            {
                >= 'A' and <= 'Z' => c - 'A',
                >= 'a' and <= 'z' => c - 'a',
                >= '2' and <= '7' => c - '2' + 26,
                _ => -1,
            };
            if (value < 0) return null;

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. bytes];
    }
}
