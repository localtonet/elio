using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Elio.Core;

namespace Elio.Sync;

/// <summary>An earlier state that is kept on this device.</summary>
/// <param name="KeptUtc">When it was kept, as the sealed file has it.</param>
/// <param name="File">Where it is kept.</param>
public sealed record KeptState(DateTime KeptUtc, string File);

/// <summary>
/// The earlier states of the servers and what goes with them, one file each, on this device only. They are what
/// <see cref="EarlierState.GoBack"/> goes back to.
/// </summary>
/// <remarks>
/// A state has the saved passwords and keys in it. It is sealed with AES-256-GCM while it is still in memory, so
/// nothing that can be read ever reaches the disk, the temporary file included. The key is one of the vault's values
/// that belong to this device: it is protected the way the vault is, follows the vault through a change of its
/// password, and is in nothing that is synced, backed up or exported. No key, no states: while the vault is shut
/// nothing can be kept and nothing opened.
/// <para>
/// Someone who can write into the data folder and has not got the vault can remove states, as they could remove any
/// of Elio's files. They cannot make one up or alter one, its time included, since it would not open with the key,
/// and nothing in a file is looked at before it has opened. They could put a file back that was removed. That is
/// then one of the user's own states, offered with the time it was really kept at, and nothing comes of it unless
/// the user picks it and agrees to what it would change.
/// </para>
/// </remarks>
/// <param name="folder">The folder the files are in.</param>
public sealed class EarlierStateStore(string folder)
{
    /// <summary>The name the vault keeps the key under, among the values that belong to this device.</summary>
    public const string KeyName = "history-key";

    /// <summary>States from the last day are all kept, up to this many.</summary>
    internal const int MostOfTheLastDay = 30;

    /// <summary>For how long the last state of each day is kept.</summary>
    internal static readonly TimeSpan OldestDay = TimeSpan.FromDays(30);

    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    // Thousands of servers with their keys come to a few megabytes. A file far larger than that is not a state, and is
    // not read into memory to find out.
    internal const int LargestFile = 32 * 1024 * 1024;

    private const string Extension = ".state";
    private const string Unfinished = ".tmp";
    private const byte Version = 1;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    // A file is what it is and its version, when it was kept, the nonce, the tag, and the sealed content. The first two are
    // covered by the tag as well.
    private static readonly byte[] Magic = [.. "elio-state"u8, Version];
    private static readonly int HeaderSize = Magic.Length + sizeof(long);
    private static readonly int ContentAt = HeaderSize + NonceSize + TagSize;

    private readonly Lock _gate = new();

    // What the newest state holds, so that a change that changed nothing does not have to read it again each time.
    private (byte[] Key, string File, byte[] Fingerprint)? _newest;
    private DateTime _thinnedOut;

    /// <summary>The folder of the running app.</summary>
    public static string DefaultFolder => Path.Combine(ElioPaths.DataDirectory, "history");

    /// <summary>
    /// The key the states are sealed with, made up the first time it is wanted. Null while the vault is shut, and
    /// where there is none that lasts: a state nobody can open after the next start is worth nothing. Never prompts.
    /// </summary>
    /// <param name="create">Whether to make one where there is none. Without a key there is no state to open either.</param>
    /// <exception cref="IOException">The vault could not be saved with a new key in it, and there still is none.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static byte[]? KeyFrom(Vault vault, bool create)
    {
        if (!vault.IsAvailable || vault.IsLocked) return null;
        if (Parse(vault.GetLocal(KeyName)) is { } saved) return saved;
        if (!create) return null;

        try
        {
            vault.SetLocal(KeyName, Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySize)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In memory the vault has it all the same, and would hand it out from now on. States sealed with it would
            // be lost at the next start, so it is taken out again, which cannot be saved any more than the key could.
            try
            {
                vault.SetLocal(KeyName, null);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        // Asked for again, so that what is sealed with it is sealed with what the vault really keeps.
        return Parse(vault.GetLocal(KeyName));
    }

    /// <summary>
    /// Takes the key out of the vault, if that is open. A file that was sealed with it and could not be removed is not
    /// opened again either.
    /// </summary>
    public static void ForgetKey(Vault vault)
    {
        if (vault.IsAvailable && !vault.IsLocked && vault.GetLocal(KeyName) is not null) vault.SetLocal(KeyName, null);
    }

    private static byte[]? Parse(string? text)
    {
        byte[] key = new byte[KeySize];
        return text is not null && Convert.TryFromBase64String(text, key, out int length) && length == KeySize ? key : null;
    }

    /// <summary>
    /// Keeps a state, unless the newest one kept already holds the same, and drops those that have had their time.
    /// </summary>
    /// <returns>Whether the state is kept now. False when it is too large to be read back.</returns>
    /// <exception cref="IOException">It could not be written.</exception>
    public bool Keep(byte[] key, SyncDocument state, DateTime now)
    {
        byte[] fingerprint = EarlierState.Fingerprint(state);
        lock (_gate)
        {
            bool kept = NewestFingerprint(key, now) is { } newest && newest.AsSpan().SequenceEqual(fingerprint);
            if (!kept)
            {
                byte[] sealedState = Seal(key, state, now);
                if (sealedState.Length > LargestFile) return false;

                _newest = (key, Write(sealedState, now), fingerprint);
            }

            // Also now and then while nothing changes: what is too old goes whether or not something new came.
            if (!kept || now - _thinnedOut >= OneDay) ThinOut(key, now);
            return true;
        }
    }

    /// <summary>The kept states that open with the key, the newest first.</summary>
    /// <exception cref="IOException">The folder could not be read.</exception>
    public IReadOnlyList<KeptState> All(byte[] key)
    {
        lock (_gate) return Opened(key, removeOthersFrom: null);
    }

    /// <summary>What a kept state holds. Null when it can no longer be opened, or the file is not the state it was.</summary>
    public SyncDocument? Open(byte[] key, KeptState state)
    {
        lock (_gate)
        {
            try
            {
                if (Unseal(key, state.File) is not { } opened || opened.KeptUtc != state.KeptUtc) return null;

                using var brotli = new BrotliStream(new MemoryStream(opened.Content), CompressionMode.Decompress);
                return JsonSerializer.Deserialize(brotli, SyncJson.Default.SyncDocument);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException or NotSupportedException)
            {
                // It cannot be read just now, or it was written by a newer Elio and holds what this one does not know.
                return null;
            }
        }
    }

    /// <summary>Removes every kept state.</summary>
    /// <exception cref="IOException">Some of them are still there. The others are gone.</exception>
    public void Forget()
    {
        lock (_gate)
        {
            _newest = null;
            Exception? failed = null;
            foreach (string file in Files(Extension).Concat(Files(Unfinished)))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed = ex;
                }
            }

            if (failed is not null) throw new IOException(failed.Message, failed);
        }
    }

    /// <summary>
    /// The states that have had their time: too many within the last day, older than that and not the last one of their
    /// day, or more than a month old. The newest two always stay, however old: the newest is what is there now, and the
    /// one before it is what there is to go back to.
    /// </summary>
    /// <param name="zone">Says where one day ends and the next begins.</param>
    internal static List<KeptState> HadTheirTime(IEnumerable<KeptState> states, DateTime now, TimeZoneInfo zone)
    {
        // What seems to come from the future was kept while the clock was wrong, or the clock is wrong now, as it is on a
        // device whose battery was empty until it has asked for the time. Neither may cost a state, so these are left
        // alone until their time has come.
        List<KeptState> past = [.. states.Where(s => s.KeptUtc <= now).OrderByDescending(s => s.KeptUtc)];
        var over = new List<KeptState>();

        // Of too many within a day the ones that go are those that were soonest followed by the next, and the older of
        // two alike. Deleting forty servers one after another leaves forty states within minutes, and the one that is
        // wanted afterwards is the one from before the first of them.
        TimeSpan Lasted(int i) => past[i - 1].KeptUtc - past[i].KeptUtc;
        for (int recent = past.Count(s => now - s.KeptUtc <= OneDay); recent > MostOfTheLastDay; recent--)
        {
            int briefest = 2;
            for (int i = 3; i < recent; i++)
                if (Lasted(i) <= Lasted(briefest)) briefest = i;
            over.Add(past[briefest]);
            past.RemoveAt(briefest);
        }

        var days = new HashSet<DateOnly>();
        for (int i = 0; i < past.Count; i++)
        {
            TimeSpan age = now - past[i].KeptUtc;
            bool lastOfItsDay = days.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(past[i].KeptUtc, zone)));
            if (i >= 2 && age > OneDay && !(lastOfItsDay && age <= OldestDay)) over.Add(past[i]);
        }

        return over;
    }

    private void ThinOut(byte[] key, DateTime now)
    {
        _thinnedOut = now;

        // Left behind when Elio was stopped in the middle of writing. Such a file was never a state.
        foreach (string file in Files(Unfinished)) Remove(file);
        foreach (KeptState state in HadTheirTime(Opened(key, removeOthersFrom: now - OldestDay), now, TimeZoneInfo.Local)) Remove(state.File);
    }

    /// <summary>The states that open with the key, the newest first.</summary>
    /// <param name="removeOthersFrom">
    /// Files that do not open are removed when they are from this time or before. They are damaged, or from before the
    /// vault was started empty, and most will never open again. But a vault that is empty by some misfortune can come
    /// back, and what was kept until then is worth the most on that very day. So they get the time any state gets.
    /// </param>
    private List<KeptState> Opened(byte[] key, DateTime? removeOthersFrom)
    {
        var states = new List<KeptState>();
        foreach (string file in Files(Extension))
        {
            try
            {
                if (Unseal(key, file) is { } opened) states.Add(new KeptState(opened.KeptUtc, file));
                else if (removeOthersFrom is DateTime from && File.GetLastWriteTimeUtc(file) <= from) Remove(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It cannot be read just now, which says nothing about what it is.
            }
        }

        return [.. states.OrderByDescending(s => s.KeptUtc)];
    }

    private static void Remove(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Someone is looking at it. It goes the next time.
        }
    }

    private byte[]? NewestFingerprint(byte[] key, DateTime now)
    {
        if (_newest is { } known && known.Key.AsSpan().SequenceEqual(key) && File.Exists(known.File)) return known.Fingerprint;

        _newest = null;
        if (All(key).FirstOrDefault(s => s.KeptUtc <= now) is not { } newest || Open(key, newest) is not { } state) return null;

        // Worked out from what it holds, not read from a note beside it. An Elio that has learned a new property since
        // then still finds the two the same, and no hash of the passwords lies about for guesses to be tried against.
        byte[] fingerprint = EarlierState.Fingerprint(state);
        _newest = (key, newest.File, fingerprint);
        return fingerprint;
    }

    private IEnumerable<string> Files(string extension) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder).Where(f => f.EndsWith(extension, StringComparison.Ordinal)) : [];

    /// <summary>Writes a state that is already sealed. The name says when for whoever looks into the folder; Elio goes by what is inside.</summary>
    private string Write(ReadOnlySpan<byte> sealedState, DateTime time)
    {
        PrivateFiles.CreateDirectory(folder);
        string path;
        do
        {
            path = Path.Combine(folder, time.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture) + Extension);
            time = time.AddTicks(1);
        }
        while (File.Exists(path));

        // Under its own name only once all of it is on the disk, so that being stopped halfway leaves nothing that looks
        // like a state.
        string temporary = path + Unfinished;
        try
        {
            using (FileStream stream = PrivateFiles.Open(temporary, FileMode.Create))
            {
                stream.Write(sealedState);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path);
            return path;
        }
        catch (IOException)
        {
            // The disk is full, most likely. What there is of the file only takes room.
            Remove(temporary);
            throw;
        }
    }

    private static byte[] Seal(byte[] key, SyncDocument state, DateTime time)
    {
        using var compressed = new MemoryStream();
        using (var brotli = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(brotli, state, SyncJson.Default.SyncDocument);

        ReadOnlySpan<byte> plain = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
        byte[] file = new byte[ContentAt + plain.Length];
        Magic.CopyTo(file, 0);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(Magic.Length), time.Ticks);
        RandomNumberGenerator.Fill(file.AsSpan(HeaderSize, NonceSize));

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(file.AsSpan(HeaderSize, NonceSize), plain, file.AsSpan(ContentAt), file.AsSpan(HeaderSize + NonceSize, TagSize), file.AsSpan(0, HeaderSize));
        return file;
    }

    /// <summary>
    /// Reads a file and takes the state out of its seal. The key says that this device wrote the file, and wrote it
    /// exactly so, before anything in it is used. So neither the time nor the compressed content has to be mistrusted.
    /// </summary>
    /// <returns>Null when the file is not a state of this device's: damaged, cut short, sealed with another key, or far too large.</returns>
    private static (DateTime KeptUtc, byte[] Content)? Unseal(byte[] key, string path)
    {
        byte[] file;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length < ContentAt || stream.Length > LargestFile) return null;

            file = new byte[stream.Length];
            stream.ReadExactly(file);
        }

        if (!file.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return null;

        byte[] content = new byte[file.Length - ContentAt];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(file.AsSpan(HeaderSize, NonceSize), file.AsSpan(ContentAt), file.AsSpan(HeaderSize + NonceSize, TagSize), content, file.AsSpan(0, HeaderSize));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return (new DateTime(BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(Magic.Length)), DateTimeKind.Utc), content);
    }
}
