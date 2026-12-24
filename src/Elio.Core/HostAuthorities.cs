using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elio.Core;

/// <summary>
/// Host patterns as OpenSSH's known_hosts file has them: a list separated by commas, in which * stands for any run of
/// characters and ? for any single one, and an entry that starts with ! takes servers out again.
/// </summary>
public static class HostPatterns
{
    /// <summary>The port a name stands for when it says nothing of one.</summary>
    public const int DefaultPort = 22;

    /// <summary>
    /// The name a server is looked up by: its host name in lower case, and for any port but 22 that name in brackets
    /// with the port behind it, "[host]:port". This is how OpenSSH writes the names in known_hosts.
    /// </summary>
    public static string NameOf(string host, int port)
    {
        string name = LowerAscii(host);
        return port == DefaultPort ? name : string.Create(CultureInfo.InvariantCulture, $"[{name}]:{port}");
    }

    /// <summary>
    /// Whether a list of patterns takes a name, the way OpenSSH's match_pattern_list decides it: the name has to fit
    /// at least one entry, and must fit none of the entries that start with !. So a list of nothing but exclusions
    /// takes no name at all, and an exclusion wins wherever it stands in the list. Letters are compared without
    /// regard to case.
    /// </summary>
    public static bool ListMatches(string patterns, string name)
    {
        name = LowerAscii(name);
        bool taken = false;
        foreach (string entry in patterns.Split(','))
        {
            bool excludes = entry.StartsWith('!');
            if (!Matches(LowerAscii(excludes ? entry[1..] : entry), name)) continue;
            if (excludes) return false;
            taken = true;
        }

        return taken;
    }

    /// <summary>
    /// Whether one pattern is the whole of a text, with * for any run of characters, an empty one too, and ? for any
    /// one character. Nothing else in a pattern is special, and case counts: the caller lowers what it wants lowered.
    /// </summary>
    /// <remarks>
    /// A certificate brings patterns of its own, so the pattern can be a stranger's. A matcher that calls itself for
    /// every * can be made to take time that grows with the power of their number. This one walks both texts once and
    /// only ever steps back to the last *, which is at worst the one length times the other.
    /// </remarks>
    public static bool Matches(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                // Taken as matching nothing for now. If that leads nowhere, it is made to swallow one character more.
                star = p++;
                resume = t;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>
    /// The text with A to Z made small and every other character left as it is, which is what OpenSSH does to a host
    /// name. The lower case of a whole language is not used on purpose: it maps some characters outside ASCII onto
    /// ASCII letters (the Kelvin sign becomes k), and two different names must never become the same one here.
    /// </summary>
    public static string LowerAscii(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('A', 'Z')) return text;

        return string.Create(text.Length, text, static (lowered, source) =>
        {
            for (int i = 0; i < lowered.Length; i++) lowered[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + ('a' - 'A')) : source[i];
        });
    }
}

/// <summary>Reads the SSH wire format (RFC 4251, section 5), as far as public keys and signatures need it.</summary>
public static class SshWire
{
    /// <summary>
    /// Takes one "string" off the front: four bytes of length, big end first, then that many bytes of anything.
    /// </summary>
    /// <returns>False, with <paramref name="from"/> left as it was, if what is there is not a whole string.</returns>
    /// <remarks>
    /// What is read here was sent by a server or pasted by the user. The length is compared with what is left before
    /// anything is taken, as numbers without a sign, so no length can reach past the end or wrap around.
    /// </remarks>
    public static bool TryReadString(ref ReadOnlySpan<byte> from, out ReadOnlySpan<byte> field)
    {
        field = default;
        if (from.Length < sizeof(uint)) return false;

        uint length = BinaryPrimitives.ReadUInt32BigEndian(from);
        if (length > (uint)(from.Length - sizeof(uint))) return false;

        field = from.Slice(sizeof(uint), (int)length);
        from = from[(sizeof(uint) + (int)length)..];
        return true;
    }
}

/// <summary>One trusted authority as the file keeps it. Nothing here is believed until <see cref="HostAuthority"/> has read it.</summary>
internal sealed class HostAuthorityEntry
{
    public string Patterns { get; set; } = string.Empty;
    public string KeyType { get; set; } = string.Empty;

    /// <summary>The public key in base64, as a known_hosts line carries it.</summary>
    public string Key { get; set; } = string.Empty;
    public string Comment { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>What the file of trusted certificate authorities holds.</summary>
internal sealed class HostAuthoritiesFile : IVersionedFile
{
    public const int CurrentVersion = 1;

    public int SchemaVersion { get; set; } = CurrentVersion;
    int IVersionedFile.SupportedVersion => CurrentVersion;

    public List<HostAuthorityEntry> Authorities { get; set; } = [];
}

/// <summary>
/// A certificate authority the user trusts to vouch for servers: a server whose name fits the patterns and that shows
/// a certificate signed with this key is trusted without a question.
/// </summary>
/// <remarks>
/// There is no way to make one but <see cref="Parse(string)"/> and reading the file back, and both go through the
/// same checks. Whoever holds one can rely on it: the patterns are a list with at least one entry that takes servers
/// in, and the key is a plain public key of a type Elio can verify signatures of, with nothing missing and nothing
/// left over.
/// </remarks>
public sealed class HostAuthority
{
    /// <summary>What a line of known_hosts starts with when it names an authority.</summary>
    public const string Marker = "@cert-authority";

    // The types of key an authority can have, by the names OpenSSH gives them. These are the ones Elio can verify a
    // signature of; a key on a FIDO security key (sk-...) or a DSA key cannot be an authority here.
    public const string Ed25519 = "ssh-ed25519";
    public const string Rsa = "ssh-rsa";
    public const string EcdsaP256 = "ecdsa-sha2-nistp256";
    public const string EcdsaP384 = "ecdsa-sha2-nistp384";
    public const string EcdsaP521 = "ecdsa-sha2-nistp521";

    // An RSA key of 16384 bits is under three thousand characters in base64, and no list of patterns anyone keeps
    // comes near the rest.
    private const int MaxLineLength = 16 * 1024;
    private const int MaxCommentLength = 200;
    private const int MaxShownTypeLength = 40;

    // What OpenSSH asks of an RSA key before it has anything to do with it, and the most it reads of one.
    private const int MinRsaBits = 1024;
    private const int MaxRsaBits = 16384;
    private const int MaxRsaExponentLength = 8;
    private const int Ed25519KeyLength = 32;

    // The three curves an ECDSA key of SSH can be on: the prime their numbers are counted in, and the b of their
    // equation y² = x³ - 3x + b (FIPS 186-4, D.1.2).
    private static readonly BigInteger P256Prime = Number("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    private static readonly BigInteger P256B = Number("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    private static readonly BigInteger P384Prime = Number("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFFFF0000000000000000FFFFFFFF");
    private static readonly BigInteger P384B = Number("B3312FA7E23EE7E4988E056BE3F82D19181D9C6EFE8141120314088F5013875AC656398D8A2ED19D2A85C8EDD3EC2AEF");
    private static readonly BigInteger P521Prime = BigInteger.Pow(2, 521) - 1;
    private static readonly BigInteger P521B = Number("0051953EB9618E1C9A1F929A21A0B68540EEA2DA725B99B315F3B8B489918EF109E156193951EC7E937B1652C0BD3BB1BF073573DF883D2C34F1EF451FD46B503F00");

    private const string CertificateSuffix = "-cert-v01@openssh.com";

    // Every name OpenSSH writes where the type of a key stands. A line that has one of them where the patterns
    // belong has no patterns, and is told so, instead of being told that its key is of an unknown type.
    private static readonly string[] KeyTypeNames =
    [
        Ed25519, Rsa, EcdsaP256, EcdsaP384, EcdsaP521, "ssh-dss", "sk-ssh-ed25519@openssh.com", "sk-ecdsa-sha2-nistp256@openssh.com",
    ];

    private readonly byte[] _key;
    private readonly byte[][] _keyParts;

    private HostAuthority(string patterns, string keyType, byte[] key, byte[][] keyParts, string comment, DateTimeOffset addedAt)
    {
        (Patterns, KeyType, _key, _keyParts, Comment, AddedAt) = (patterns, keyType, key, keyParts, comment, addedAt);
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
    }

    /// <summary>The host patterns as they were written, separated by commas.</summary>
    public string Patterns { get; }

    /// <summary>The type of the authority's key, one of the five names above.</summary>
    public string KeyType { get; }

    /// <summary>The authority's public key as it goes over the wire and into a certificate, byte for byte.</summary>
    public ReadOnlySpan<byte> Key => _key;

    /// <summary>
    /// The numbers the key is made of, for whoever verifies a signature with it: the 32 bytes of an Ed25519 key;
    /// the exponent and then the modulus of an RSA key, each big end first without leading zeros; x and then y of
    /// the point of an ECDSA key, each as long as the curve's numbers are.
    /// </summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> KeyParts => [.. _keyParts.Select(static part => (ReadOnlyMemory<byte>)part)];

    /// <summary>The key's fingerprint as OpenSSH prints it: "SHA256:" and the hash in base64 without padding.</summary>
    public string Fingerprint { get; }

    /// <summary>What stood behind the key on the line, usually a name for the authority. Empty when nothing did.</summary>
    public string Comment { get; }

    public DateTimeOffset AddedAt { get; }

    /// <summary>
    /// Whether this authority is trusted for the server at this name and port. A pattern without a port is for port
    /// 22 alone; any other port is only taken by a pattern written as "[host]:port".
    /// </summary>
    /// <remarks>
    /// OpenSSH looks a second time without the port when a server on another port was not found with it, which is
    /// left over from when known_hosts kept no ports. That second look is left out here: it would make "example.com"
    /// stand for every port of the server, and would let "*,![example.com]:2222" trust the very port it excludes.
    /// </remarks>
    public bool Covers(string host, int port) => HostPatterns.ListMatches(Patterns, HostPatterns.NameOf(host, port));

    /// <summary>Whether another one is the same key trusted for the same patterns.</summary>
    public bool IsSameAs(HostAuthority other) => Key.SequenceEqual(other.Key) && string.Equals(Patterns, other.Patterns, StringComparison.Ordinal);

    /// <summary>
    /// Reads a line as OpenSSH's known_hosts writes it for an authority:
    /// "@cert-authority *.example.com,10.0.* ssh-ed25519 AAAA... comment".
    /// </summary>
    /// <exception cref="FormatException">The line is not an authority Elio can use. The message says why, for the user.</exception>
    public static HostAuthority Parse(string line) => Parse(line, DateTimeOffset.UtcNow);

    /// <param name="addedAt">When the authority counts as added.</param>
    internal static HostAuthority Parse(string line, DateTimeOffset addedAt)
    {
        ArgumentNullException.ThrowIfNull(line);

        // Pasted text often ends in a line break, and text out of a file can start with the mark some editors put there.
        string text = line.Trim(' ', '\t', '\r', '\n', '\uFEFF');
        if (text.Length > MaxLineLength) throw new FormatException(L.T("This line is too long to be a certificate authority."));
        if (text.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new FormatException(L.T("Paste one line. Each authority is added on its own."));
        if (text.Any(static c => char.IsControl(c) && c != '\t')) throw new FormatException(L.T("The line holds characters that do not belong in it."));

        // The marker, the patterns, the key's type, the key, and whatever is left as the comment.
        string[] parts = text.Split([' ', '\t'], 5, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts[0] != Marker)
            throw new FormatException(L.T("The line has to start with @cert-authority, then the host patterns, then the authority's public key."));

        if (parts.Length < 2 || IsKeyTypeName(parts[1]))
            throw new FormatException(L.T("The host patterns are missing. They come right after @cert-authority, for example *.example.com."));

        if (PatternsProblem(parts[1]) is string problem) throw new FormatException(problem);
        if (parts.Length < 4) throw new FormatException(L.T("The authority's public key is missing."));

        return Read(parts[1], parts[2], parts[3], parts.Length > 4 ? parts[4] : string.Empty, addedAt, out string? refused)
            ?? throw new FormatException(refused);
    }

    /// <summary>An authority out of the file, or null if what the file says is not one. The file is not believed either.</summary>
    internal static HostAuthority? FromEntry(HostAuthorityEntry? entry)
    {
        if (entry is not { Patterns: not null, KeyType: not null, Key: not null }) return null;
        if (entry.Patterns.Length + entry.Key.Length > MaxLineLength || PatternsProblem(entry.Patterns) is not null) return null;

        return Read(entry.Patterns, entry.KeyType, entry.Key, entry.Comment ?? string.Empty, entry.AddedAt, out _);
    }

    internal HostAuthorityEntry ToEntry() =>
        new() { Patterns = Patterns, KeyType = KeyType, Key = Convert.ToBase64String(_key), Comment = Comment, AddedAt = AddedAt };

    private static bool IsKeyTypeName(string text) =>
        KeyTypeNames.Contains(text.EndsWith(CertificateSuffix, StringComparison.Ordinal) ? text[..^CertificateSuffix.Length] : text, StringComparer.Ordinal);

    /// <summary>What is wrong with a list of patterns, in words for the user, or null if it is one.</summary>
    private static string? PatternsProblem(string patterns)
    {
        // OpenSSH can keep a name as a hash, "|1|salt|hash". That stands for one name nobody can read, where the
        // user has to see what they are about to trust.
        if (patterns.StartsWith('|')) return L.T("Hashed host names cannot be used for an authority. Write the host patterns in plain text.");

        // The patterns are shown to the user as what the authority is trusted for. A character that cannot be seen,
        // or one that turns the direction of the text around, would let them show one thing and mean another.
        if (patterns.Any(static c => !IsShown(c))) return L.T("The host patterns hold characters that do not belong in them.");

        bool takesAny = false;
        foreach (string entry in patterns.Split(','))
        {
            if (entry.Length == 0 || entry == "!") return L.T("The host patterns have an empty entry. Take out the comma that is too many.");
            takesAny |= entry[0] != '!';
        }

        return takesAny ? null : L.T("These patterns only take servers out, so they leave none. Put a pattern such as * before the ones that start with !.");
    }

    private static bool IsShown(char c) => CharUnicodeInfo.GetUnicodeCategory(c) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    // The comment is only ever shown. It is kept short and free of what cannot be seen, wherever it came from.
    private static string Tidy(string comment)
    {
        string shown = string.Concat(comment.Select(static c => c == '\t' ? ' ' : c).Where(static c => c == ' ' || IsShown(c))).Trim();
        return shown.Length > MaxCommentLength ? shown[..MaxCommentLength] : shown;
    }

    private static HostAuthority? Read(string patterns, string keyType, string base64, string comment, DateTimeOffset addedAt, out string? refused)
    {
        if (keyType.EndsWith(CertificateSuffix, StringComparison.Ordinal))
        {
            refused = L.T("This is a certificate. An authority is named by its own public key, on a line that starts with the type of the key, such as ssh-ed25519.");
            return null;
        }

        if (keyType is not (Ed25519 or Rsa or EcdsaP256 or EcdsaP384 or EcdsaP521))
        {
            string shown = Tidy(keyType);
            refused = L.T("Elio cannot verify certificates signed with a key of type {0}.", shown.Length > MaxShownTypeLength ? shown[..MaxShownTypeLength] : shown);
            return null;
        }

        byte[] key = new byte[base64.Length];
        if (!Convert.TryFromBase64String(base64, key, out int length) || length == 0)
        {
            refused = L.T("The authority's public key is damaged. Copy the whole line again.");
            return null;
        }

        key = key[..length];
        refused = KeyProblem(keyType, key, out byte[][] keyParts);
        return refused is null ? new HostAuthority(patterns, keyType, key, keyParts, Tidy(comment), addedAt) : null;
    }

    /// <summary>
    /// Takes a public key apart and says what is wrong with it, or null if it is a whole key of the type named.
    /// </summary>
    /// <remarks>
    /// Everything a key of its type has must be there, in the one form it can be written in, and nothing may follow.
    /// Elio compares this key with the one inside a certificate byte for byte, which only means "the same key" when a
    /// key has a single way of being written: a number with zeros in front of it that are not needed is refused for
    /// that reason, and so is a point of a curve written in its short form.
    /// </remarks>
    private static string? KeyProblem(string keyType, ReadOnlySpan<byte> key, out byte[][] parts)
    {
        string damaged = L.T("The authority's public key is damaged. Copy the whole line again.");
        parts = [];

        if (!SshWire.TryReadString(ref key, out ReadOnlySpan<byte> named)) return damaged;
        if (!named.SequenceEqual(Encoding.ASCII.GetBytes(keyType))) return L.T("The public key is not of the type the line says it is.");

        switch (keyType)
        {
            case Ed25519:
                if (!SshWire.TryReadString(ref key, out ReadOnlySpan<byte> point) || point.Length != Ed25519KeyLength || !key.IsEmpty) return damaged;
                parts = [point.ToArray()];
                return null;

            case Rsa:
                if (!SshWire.TryReadString(ref key, out ReadOnlySpan<byte> e) || !SshWire.TryReadString(ref key, out ReadOnlySpan<byte> n) || !key.IsEmpty) return damaged;
                if (!IsPositiveNumber(ref e) || !IsPositiveNumber(ref n)) return damaged;

                // An even exponent, or one of 1, is no RSA key: with 1 anything at all is a valid signature. One that
                // does not fit 64 bits is one no authority has, and one not every platform can verify with.
                if ((e[^1] & 1) == 0 || e is [1] || e.Length > MaxRsaExponentLength || (n[^1] & 1) == 0) return damaged;

                long bits = (n.Length - 1) * 8L + (8 - BitOperations.LeadingZeroCount((uint)n[0] << 24));
                if (bits < MinRsaBits) return L.T("This RSA key is too short for an authority. It needs 1024 bits at least.");
                if (bits > MaxRsaBits) return damaged;
                parts = [e.ToArray(), n.ToArray()];
                return null;

            default:
                // The curve is said three times: in the type, by name, and by how long the point is. All three have to agree.
                (string curve, int size, BigInteger prime, BigInteger b) = keyType switch
                {
                    EcdsaP256 => ("nistp256", 32, P256Prime, P256B),
                    EcdsaP384 => ("nistp384", 48, P384Prime, P384B),
                    _ => ("nistp521", 66, P521Prime, P521B),
                };
                if (!SshWire.TryReadString(ref key, out ReadOnlySpan<byte> curveName) || !SshWire.TryReadString(ref key, out ReadOnlySpan<byte> q) || !key.IsEmpty) return damaged;
                if (!curveName.SequenceEqual(Encoding.ASCII.GetBytes(curve))) return damaged;

                // 4 says that both x and y follow in full, which is the only form OpenSSH writes and reads.
                if (q.Length != 1 + 2 * size || q[0] != 4) return damaged;
                if (!IsOnCurve(q.Slice(1, size), q.Slice(1 + size, size), prime, b)) return damaged;
                parts = [q.Slice(1, size).ToArray(), q.Slice(1 + size, size).ToArray()];
                return null;
        }
    }

    private static BigInteger Number(string hex) => new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);

    // Whether x and y are a point of the curve. Two numbers that are not are no key, whatever a platform would make
    // of them, and each has to be below the prime: above it, the same point could be written a second way.
    private static bool IsOnCurve(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y, BigInteger prime, BigInteger b)
    {
        var px = new BigInteger(x, isUnsigned: true, isBigEndian: true);
        var py = new BigInteger(y, isUnsigned: true, isBigEndian: true);
        if (px >= prime || py >= prime) return false;

        return ((py * py) - ((px * px * px) - (3 * px) + b)) % prime == 0;
    }

    // An "mpint" that is above zero and written the one way such a number may be: no sign bit set, and a zero byte
    // in front only where the number's own first bit would otherwise be read as the sign. The zero byte is taken off.
    private static bool IsPositiveNumber(ref ReadOnlySpan<byte> number)
    {
        if (number.IsEmpty || (number[0] & 0x80) != 0) return false;
        if (number[0] != 0) return true;
        if (number.Length < 2 || (number[1] & 0x80) == 0) return false;

        number = number[1..];
        return true;
    }
}

/// <summary>
/// The certificate authorities the user trusts on this device, kept in a file of their own beside the known hosts.
/// </summary>
/// <remarks>
/// <para>
/// The list is not part of the known hosts file on purpose. Known hosts are held in memory by the running app and
/// written back whole whenever a key is learned, so a second list in that file would be put back by the next save
/// after the user took an authority out of it. Known hosts also travel: they are synced and are in a backup. An
/// authority is a far wider trust than one server's key, and it stays on the device it was added on: nothing reads
/// this file but this class, so sync, backups and exported server files cannot carry it.
/// </para>
/// <para>
/// The file is read again each time it is needed, by the window and by the process an AI tool starts alike, so an
/// authority that was removed stops counting for the very next connection.
/// </para>
/// </remarks>
public static class HostAuthorities
{
    private const string FileName = "host-authorities.json";

    private static readonly Lock Writing = new();

    private static string FilePath => Path.Combine(ElioPaths.DataDirectory, FileName);

    private static JsonFileStore<HostAuthoritiesFile> Store() => new(FilePath, CoreJsonContext.Default.HostAuthoritiesFile);

    /// <summary>
    /// The authorities trusted on this device, in the order they were added. An entry of the file that is not an
    /// authority Elio can use, because the file was damaged or changed by hand, is left out and so trusts nothing.
    /// </summary>
    /// <exception cref="NewerFileException">The file was written by a newer Elio.</exception>
    public static IReadOnlyList<HostAuthority> Load() => Read(Store().Load());

    /// <summary>Trusts an authority from now on.</summary>
    /// <returns>False if this key was trusted for these very patterns already, in which case nothing changes.</returns>
    public static bool Add(HostAuthority authority)
    {
        lock (Writing)
        {
            List<HostAuthority> authorities = Read(Store().Load());
            if (authorities.Exists(authority.IsSameAs)) return false;

            authorities.Add(authority);
            Save(authorities);
            return true;
        }
    }

    /// <summary>Stops trusting an authority. Servers it vouched for are asked about again, like any server that is new.</summary>
    public static void Remove(HostAuthority authority)
    {
        lock (Writing)
        {
            List<HostAuthority> authorities = Read(Store().Load());
            if (authorities.RemoveAll(authority.IsSameAs) > 0) Save(authorities);
        }
    }

    private static List<HostAuthority> Read(HostAuthoritiesFile file) =>
        [.. (file.Authorities ?? []).Select(HostAuthority.FromEntry).OfType<HostAuthority>()];

    /// <summary>
    /// Replaces the file in one step, so that what is on the disk is always either the list from before or the new one.
    /// </summary>
    /// <remarks>
    /// Elio's other files keep the version from before a save beside them, and reading falls back on that copy when
    /// the file itself cannot be read. This list is written without one, and a copy that lies there all the same is
    /// taken away: it would be the list from before an authority was removed, and an authority the user removed must
    /// not come back because the newer file got damaged. A list that cannot be read trusts nobody, which costs the
    /// user a question about a server and nothing more.
    /// </remarks>
    private static void Save(List<HostAuthority> authorities)
    {
        var file = new HostAuthoritiesFile { Authorities = [.. authorities.Select(static authority => authority.ToEntry())] };
        string path = FilePath;
        PrivateFiles.CreateDirectory(Path.GetDirectoryName(path)!);

        string temporary = path + ".tmp";
        using (FileStream stream = PrivateFiles.Open(temporary, FileMode.Create))
        {
            JsonSerializer.Serialize(stream, file, CoreJsonContext.Default.HostAuthoritiesFile);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        File.Delete(path + ".bak");
    }
}
