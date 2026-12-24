using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Elio.Core;

/// <summary>
/// Locks the vault's key with a password of the user's own: for a system that has no keyring to keep the key, and
/// for anyone who would rather not leave it to the system alone.
/// </summary>
/// <remarks>
/// The password is stretched into a key with Argon2id, and that key wraps the vault's key with AES-GCM. What it was
/// stretched with is written in front, so that it can be made dearer one day without losing the files made before.
/// Nothing of the password is kept anywhere: only someone who knows it can make the wrapping key again, and each
/// guess costs them the same stretching.
/// </remarks>
internal static class VaultPassword
{
    /// <summary>The shortest password that is taken. It is typed at every start, so it is not asked to be long, and the stretching makes up for some of that.</summary>
    public const int MinLength = 8;

    private const byte Version = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int WrappingKeySize = 32;

    // The vault's key is always this long, so a file of any other length was cut short or added to.
    private const int KeySize = 32;

    // The same as a sync password is stretched with: 64 MiB, which a phone can still spare, three passes.
    private const int MemoryKiB = 64 * 1024;
    private const int Iterations = 3;
    private const int Parallelism = 4;

    // What a file may ask for. The file is the user's own, but a damaged one must not be able to ask for all the
    // memory there is, or for a day of work.
    private const int MaxMemoryKiB = 1024 * 1024;
    private const int MaxIterations = 16;
    private const int MaxParallelism = 16;

    private static readonly byte[] Magic = "ELIOPASS"u8.ToArray();

    // What stands in front of the blob in a key file that versions of Elio from before passwords read as well: the
    // beginning of a key behind Windows Hello, of a version there is none of. Such an Elio takes a key file it cannot
    // make out for one from another computer. It puts that and the vault aside and starts an empty one, and whoever
    // went back to it for a day would have lost every saved password. This it takes for the work of a newer Elio: it
    // says so, and leaves both files alone.
    private static readonly byte[] HandsOff = [.. "ELIOHELO"u8, 2];

    // Magic, version, memory, iterations, parallelism, salt. All of it is also fed to AES-GCM, so none of it can be swapped.
    private static readonly int HeaderSize = Magic.Length + 1 + sizeof(int) + 1 + 1 + SaltSize;

    /// <summary>A lighter stretching for tests, which would otherwise spend their time in it. Never set by the app.</summary>
    internal static (int MemoryKiB, int Iterations, int Parallelism)? CostOverride { get; set; }

    /// <summary>Whether these bytes, already out of the device's own wrapping, are a key locked with a password.</summary>
    public static bool IsPasswordBlob(ReadOnlySpan<byte> blob) => Bare(blob).StartsWith(Magic);

    /// <summary>The blob as it goes into a key file that an Elio from before passwords would look at as well.</summary>
    public static byte[] ForKeyFile(byte[] blob) => [.. HandsOff, .. blob];

    private static ReadOnlySpan<byte> Bare(ReadOnlySpan<byte> blob) => blob.StartsWith(HandsOff) ? blob[HandsOff.Length..] : blob;

    /// <summary>The key, locked with the password. Layout: magic, version, memory, iterations, parallelism, salt, nonce, tag, wrapped key.</summary>
    public static byte[] Seal(byte[] key, string password)
    {
        (int memory, int iterations, int parallelism) = CostOverride ?? (MemoryKiB, Iterations, Parallelism);

        byte[] blob = new byte[HeaderSize + NonceSize + TagSize + key.Length];
        Magic.CopyTo(blob, 0);
        int at = Magic.Length;
        blob[at++] = Version;
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(at), memory);
        at += sizeof(int);
        blob[at++] = (byte)iterations;
        blob[at++] = (byte)parallelism;
        RandomNumberGenerator.Fill(blob.AsSpan(at, SaltSize));
        RandomNumberGenerator.Fill(blob.AsSpan(HeaderSize, NonceSize));

        byte[] wrapping = Stretch(password, blob.AsSpan(at, SaltSize).ToArray(), memory, iterations, parallelism);
        try
        {
            using var aes = new AesGcm(wrapping, TagSize);
            aes.Encrypt(
                blob.AsSpan(HeaderSize, NonceSize),
                key,
                blob.AsSpan(HeaderSize + NonceSize + TagSize),
                blob.AsSpan(HeaderSize + NonceSize, TagSize),
                blob.AsSpan(0, HeaderSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapping);
        }

        return blob;
    }

    /// <summary>The key back, or null when the password is not the one it was locked with.</summary>
    /// <exception cref="VaultLockedException">The bytes are damaged, or were written by a newer Elio. No password would open them here.</exception>
    public static byte[]? Open(byte[] blob, string password)
    {
        blob = Bare(blob).ToArray();
        if (blob.Length != HeaderSize + NonceSize + TagSize + KeySize || !IsPasswordBlob(blob))
            throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key file is damaged."));

        int at = Magic.Length;
        if (blob[at++] != Version)
            throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault was locked by a newer version of Elio."));

        int memory = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(at));
        at += sizeof(int);
        int iterations = blob[at++];
        int parallelism = blob[at++];

        // Argon2 itself wants at least eight blocks of memory for each lane.
        if (parallelism is < 1 or > MaxParallelism || iterations is < 1 or > MaxIterations || memory < 8 * parallelism || memory > MaxMemoryKiB)
            throw new VaultLockedException(VaultLockReason.Failed, L.T("The vault's key file is damaged."));

        // No vault is ever locked with nothing, and the stretching refuses to work on nothing.
        if (password.Length == 0) return null;

        byte[] wrapping = Stretch(password, blob.AsSpan(at, SaltSize).ToArray(), memory, iterations, parallelism);
        byte[] key = new byte[KeySize];
        try
        {
            using var aes = new AesGcm(wrapping, TagSize);
            aes.Decrypt(
                blob.AsSpan(HeaderSize, NonceSize),
                blob.AsSpan(HeaderSize + NonceSize + TagSize),
                blob.AsSpan(HeaderSize + NonceSize, TagSize),
                key,
                blob.AsSpan(0, HeaderSize));
            return key;
        }
        catch (CryptographicException)
        {
            // Another password, or a file that was changed. From here the two cannot be told apart, and the answer
            // to both is the same: this does not open it.
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapping);
        }
    }

    // Half of a pair of code units, as a paste can leave one, is not text that has a form to be brought to. It is
    // taken as it is, the same way each time, rather than failing where a password is only being tried.
    private static string OneForm(string password)
    {
        try
        {
            return password.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return password;
        }
    }

    // The same letters typed on two keyboards can arrive as different code points, so they are brought to one form first.
    private static byte[] Stretch(string password, byte[] salt, int memoryKiB, int iterations, int parallelism)
    {
        byte[] typed = Encoding.UTF8.GetBytes(OneForm(password));
        try
        {
            using var argon = new Argon2id(typed)
            {
                Salt = salt,
                MemorySize = memoryKiB,
                Iterations = iterations,
                DegreeOfParallelism = parallelism,
            };
            return argon.GetBytes(WrappingKeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(typed);
        }
    }
}
