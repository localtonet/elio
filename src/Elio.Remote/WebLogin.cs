using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elio.Core;
using Konscious.Security.Cryptography;

namespace Elio.Remote;

/// <summary>One browser that is logged in. Only the hash of what it carries is kept.</summary>
public sealed class WebSession
{
    public string Hash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime SeenUtc { get; set; }
}

internal sealed class WebLoginFile
{
    public int Version { get; set; } = 1;
    public string? Salt { get; set; }
    public string? PasswordHash { get; set; }
    public int MemoryKiB { get; set; }
    public int Iterations { get; set; }
    public List<WebSession> Sessions { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WebLoginFile))]
internal sealed partial class WebLoginJson : JsonSerializerContext;

/// <summary>How an attempt to log in went.</summary>
public enum WebLoginResult
{
    Done,
    Wrong,

    /// <summary>Too many wrong attempts; nothing is looked at for a while.</summary>
    Wait,

    /// <summary>The password asked for is too short.</summary>
    TooShort,
}

/// <summary>
/// Who may use Elio from a browser. There is one password. It is first set in a browser that was given a code this
/// computer made, so that nobody who only finds the address can take it. A browser that has logged in carries a
/// random token in a cookie; here only its hash is kept, so the file gives nobody a way in.
/// </summary>
/// <remarks>
/// Wrong attempts are counted all together, not by address: behind a tunnel every address is the tunnel's.
/// </remarks>
public sealed class WebLogin
{
    public const int MinPasswordLength = 10;

    private const int FreeAttempts = 5;
    private const int CodeLength = 10;
    private const int MostSessions = 20;
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    private static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SessionIdle = TimeSpan.FromDays(30);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(15);

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Func<DateTime> _now;
    private readonly (int MemoryKiB, int Iterations) _cost;
    private WebLoginFile _file;
    private byte[]? _code;
    private DateTime _codeUntil;
    private int _failures;
    private DateTime _waitUntil;

    public WebLogin(string path, Func<DateTime>? now = null, (int MemoryKiB, int Iterations)? cost = null)
    {
        _path = path;
        _now = now ?? (() => DateTime.UtcNow);
        _cost = cost ?? (64 * 1024, 3);
        _file = Read(path);
    }

    /// <summary>Raised when a browser logs in or is logged out.</summary>
    public event Action? Changed;

    public bool HasPassword
    {
        get
        {
            lock (_gate) return _file.PasswordHash is not null;
        }
    }

    public IReadOnlyList<WebSession> Sessions
    {
        get
        {
            lock (_gate) return [.. _file.Sessions.Where(Alive)];
        }
    }

    /// <summary>
    /// A new code to type into the browser, grouped for reading. It lets whoever has it set the password, also in
    /// place of a forgotten one, for ten minutes and once.
    /// </summary>
    public string NewCode()
    {
        string code = RandomNumberGenerator.GetString(Alphabet, CodeLength);
        lock (_gate)
        {
            _code = Hash(code);
            _codeUntil = _now() + CodeLife;
        }

        return code[..5] + "-" + code[5..];
    }

    /// <summary>Sets the password with a code from <see cref="NewCode"/>, logs out every browser, and logs this one in.</summary>
    public WebLoginResult SetUp(string code, string password, string name, out string? token)
    {
        token = null;
        if (password.Length < MinPasswordLength) return WebLoginResult.TooShort;

        lock (_gate)
        {
            // Neither the wait after wrong passwords nor a count of tries applies to the code: anyone who reaches the
            // address could keep either going, and the owner could then never get in. There are too many codes to
            // guess one in the ten minutes it lasts.
            string typed = new(code.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
            if (_code is null || _now() > _codeUntil || !CryptographicOperations.FixedTimeEquals(Hash(typed), _code))
            {
                return WebLoginResult.Wrong;
            }

            _code = null;
            _failures = 0;
            _waitUntil = default;
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            _file = new WebLoginFile
            {
                Salt = Convert.ToBase64String(salt),
                PasswordHash = Convert.ToBase64String(Stretch(password, salt, _cost.MemoryKiB, _cost.Iterations)),
                MemoryKiB = _cost.MemoryKiB,
                Iterations = _cost.Iterations,
            };
            token = Add(name);
        }

        Changed?.Invoke();
        return WebLoginResult.Done;
    }

    public WebLoginResult LogIn(string password, string name, out string? token)
    {
        token = null;

        // One at a time, on purpose: each guess costs memory, and a flood of them must not cost a flood of it.
        lock (_gate)
        {
            if (_now() < _waitUntil) return WebLoginResult.Wait;

            if (_file.PasswordHash is null || _file.Salt is null
                || !CryptographicOperations.FixedTimeEquals(Stretch(password, Convert.FromBase64String(_file.Salt), _file.MemoryKiB, _file.Iterations), Convert.FromBase64String(_file.PasswordHash)))
            {
                Fail();
                return WebLoginResult.Wrong;
            }

            _failures = 0;
            token = Add(name);
        }

        Changed?.Invoke();
        return WebLoginResult.Done;
    }

    /// <summary>Whether a token is that of a browser that is logged in.</summary>
    public bool Knows(string? token)
    {
        if (token is not { Length: > 0 and <= 128 }) return false;

        string hash = Convert.ToHexStringLower(Hash(token));
        lock (_gate)
        {
            WebSession? session = _file.Sessions.FirstOrDefault(s => s.Hash == hash && Alive(s));
            if (session is null) return false;

            // Written now and then, not on every request.
            if (_now() - session.SeenUtc > TimeSpan.FromHours(1))
            {
                session.SeenUtc = _now();
                Save();
            }

            return true;
        }
    }

    public void LogOut(string token) => Forget(Convert.ToHexStringLower(Hash(token)));

    /// <summary>Logs a browser out by the hash its <see cref="WebSession"/> shows.</summary>
    public void Forget(string hash)
    {
        lock (_gate)
        {
            if (_file.Sessions.RemoveAll(s => s.Hash == hash) == 0) return;
            Save();
        }

        Changed?.Invoke();
    }

    public void ForgetAll()
    {
        lock (_gate)
        {
            _file.Sessions.Clear();
            Save();
        }

        Changed?.Invoke();
    }

    private bool Alive(WebSession session) => _now() - session.SeenUtc < SessionIdle;

    private string Add(string name)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _file.Sessions.RemoveAll(s => !Alive(s));
        while (_file.Sessions.Count >= MostSessions) _file.Sessions.Remove(_file.Sessions.MinBy(s => s.SeenUtc)!);
        _file.Sessions.Add(new WebSession { Hash = Convert.ToHexStringLower(Hash(token)), Name = name.Length > 120 ? name[..120] : name, CreatedUtc = _now(), SeenUtc = _now() });
        Save();
        return token;
    }

    private void Fail()
    {
        if (++_failures < FreeAttempts) return;

        double seconds = Math.Pow(2, Math.Min(_failures - FreeAttempts, 20));
        _waitUntil = _now() + TimeSpan.FromSeconds(Math.Min(seconds, LongestWait.TotalSeconds));
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static byte[] Stretch(string password, byte[] salt, int memoryKiB, int iterations)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            // What a file may ask for is bounded: a damaged one must not be able to ask for all the memory there is.
            MemorySize = Math.Clamp(memoryKiB, 32, 1024 * 1024),
            Iterations = Math.Clamp(iterations, 1, 16),
            DegreeOfParallelism = 4,
        };
        return argon.GetBytes(32);
    }

    private static WebLoginFile Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize(AtomicFile.Read(path), WebLoginJson.Default.WebLoginFile) ?? new WebLoginFile();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // Without the file nobody is logged in and there is no password, and only a code from here sets one.
            return new WebLoginFile();
        }
    }

    private void Save() => AtomicFile.Write(_path, stream => JsonSerializer.Serialize(stream, _file, WebLoginJson.Default.WebLoginFile));
}
