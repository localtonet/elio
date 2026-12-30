using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elio.Core;

namespace Elio.Remote;

/// <summary>One key a program uses for the API. Only its hash is kept.</summary>
public sealed class ApiKey
{
    public string Name { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;

    /// <summary>Whether it may run commands on the saved servers, which is far more than keeping their list.</summary>
    public bool RunsCommands { get; set; }

    public DateTime CreatedUtc { get; set; }
}

internal sealed class ApiKeyFile
{
    public int Version { get; set; } = 1;
    public List<ApiKey> Keys { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ApiKeyFile))]
internal sealed partial class ApiKeyJson : JsonSerializerContext;

/// <summary>
/// The keys of the API. With none there is no API. The file is read each time it is asked about, so that a key made or
/// taken away from the command line counts at once for the program that is serving.
/// </summary>
public sealed class ApiKeys(string path)
{
    public const int Most = 20;
    private const string Prefix = "elio_";

    private readonly Lock _gate = new();

    public IReadOnlyList<ApiKey> List
    {
        get
        {
            lock (_gate) return Read().Keys;
        }
    }

    /// <summary>Makes a key and returns it. This is the only time it can be had.</summary>
    /// <exception cref="ArgumentException">The name is empty or taken, or there are too many keys.</exception>
    public string Add(string name, bool runsCommands)
    {
        name = name.Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl)) throw new ArgumentException("A key needs a name of at most 60 characters.");

        lock (_gate)
        {
            ApiKeyFile file = Read();
            if (file.Keys.Any(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"There is already a key named \"{name}\".");
            if (file.Keys.Count >= Most) throw new ArgumentException($"There are already {Most} keys. Remove one first.");

            string key = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            file.Keys.Add(new ApiKey { Name = name, Hash = HashOf(key), RunsCommands = runsCommands, CreatedUtc = DateTime.UtcNow });
            Save(file);
            return key;
        }
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            ApiKeyFile file = Read();
            if (file.Keys.RemoveAll(k => k.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)) == 0) return false;
            Save(file);
            return true;
        }
    }

    public ApiKey? Find(string? presented)
    {
        if (presented is not { Length: > 0 and <= 128 } || !presented.StartsWith(Prefix, StringComparison.Ordinal)) return null;

        string hash = HashOf(presented);
        return List.FirstOrDefault(k => k.Hash == hash);
    }

    private static string HashOf(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private ApiKeyFile Read()
    {
        try
        {
            return JsonSerializer.Deserialize(AtomicFile.Read(path), ApiKeyJson.Default.ApiKeyFile) ?? new ApiKeyFile();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            // Without the file there are no keys, and nobody gets in.
            return new ApiKeyFile();
        }
    }

    private void Save(ApiKeyFile file) => AtomicFile.Write(path, stream => JsonSerializer.Serialize(stream, file, ApiKeyJson.Default.ApiKeyFile));
}
