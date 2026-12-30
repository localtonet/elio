using System.IO.Compression;
using System.Security.Cryptography;
using Elio.Core;

namespace Elio.Remote;

/// <summary>The files a browser is given could not be had.</summary>
public sealed class WebPackageException(string message, Exception? cause = null) : Exception(message, cause);

/// <summary>
/// The files a browser is given, which no download of Elio carries: they are several megabytes that most users have
/// no use for. They are fetched when the web version is first turned on, from the release the running program is
/// from, and only taken if they are what that release's signed manifest says, as an update is.
/// </summary>
/// <param name="folder">Where the files are kept, one folder for each version.</param>
/// <param name="version">The version of the running program. Files of any other do not fit it.</param>
public sealed class WebPackage(string folder, Version version)
{
    /// <summary>The name of the file in a release, and in its manifest.</summary>
    public const string FileName = "elio-web.zip";

    private const string Releases = "https://github.com/localtonet/elio/releases/download/";
    private const long MostUnpacked = 300L * 1024 * 1024;
    private const int MostFiles = 2000;

    /// <summary>A folder to use as it is, for working on the web version: what a build of Elio.Browser published.</summary>
    public static string? Built => Environment.GetEnvironmentVariable("ELIO_WEB_DIR") is { Length: > 0 } built ? built : null;

    /// <summary>The folder to serve, or null while the files are not here.</summary>
    public string? Ready
    {
        get
        {
            if (Built is string built) return File.Exists(Path.Combine(built, "index.html")) ? built : null;

            string here = Target;
            return File.Exists(Path.Combine(here, "index.html")) ? here : null;
        }
    }

    private string Target => Path.Combine(folder, version.ToString(3));

    /// <summary>Removes the files, of this and every other version.</summary>
    public void Remove()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>Fetches the files of this version and returns the folder to serve.</summary>
    /// <param name="fetch">Gives the body of an address, at most so many bytes of it.</param>
    /// <param name="keys">The keys a manifest may be signed with.</param>
    /// <exception cref="WebPackageException">They could not be fetched, or were not what the release says they are.</exception>
    public async Task<string> FetchAsync(Func<Uri, long, CancellationToken, Task<byte[]>> fetch, IEnumerable<byte[]> keys, CancellationToken cancellation)
    {
        if (Ready is string already) return already;

        try
        {
            string release = Releases + "v" + version.ToString(3) + "/";
            byte[] manifestBytes = await fetch(new Uri(release + "update.json"), UpdateManifest.LargestManifest, cancellation).ConfigureAwait(false);
            byte[] signature = await fetch(new Uri(release + "update.json.sig"), 1024, cancellation).ConfigureAwait(false);
            if (!UpdateSignature.Verify(manifestBytes, signature, keys)
                || !UpdateManifest.TryParse(manifestBytes, out UpdateManifest? manifest)
                || manifest.Version != version
                || !manifest.Files.TryGetValue(FileName, out UpdateFile? file))
                throw new WebPackageException(L.T("The release of this version does not offer the web version, or its signature is not right."));

            byte[] zip = await fetch(new Uri(release + FileName), file.Size, cancellation).ConfigureAwait(false);
            if (zip.LongLength != file.Size || Convert.ToHexStringLower(SHA256.HashData(zip)) != file.Sha256)
                throw new WebPackageException(L.T("The web version that was downloaded is not the one the release describes."));

            return Unpack(zip);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            || (ex is TaskCanceledException && !cancellation.IsCancellationRequested))
        {
            throw new WebPackageException(L.T("The web version could not be downloaded: {0}", ex.Message), ex);
        }
    }

    // Unpacked beside where it goes and moved there at the end, so that what is served is always whole.
    private string Unpack(byte[] zip)
    {
        string fresh = Target + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
        PrivateFiles.CreateDirectory(fresh);

        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            if (archive.Entries.Count > MostFiles) throw new InvalidDataException("Too many files.");

            long left = MostUnpacked;
            string root = Path.GetFullPath(fresh) + Path.DirectorySeparatorChar;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;

                string path = Path.GetFullPath(Path.Combine(fresh, entry.FullName));
                if (!path.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("A file in it would be written outside its folder.");

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using Stream source = entry.Open();
                using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                var buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if ((left -= read) < 0) throw new InvalidDataException("It unpacks to more than the web version can be.");
                    target.Write(buffer, 0, read);
                }
            }
        }

        if (!File.Exists(Path.Combine(fresh, "index.html"))) throw new InvalidDataException("It holds no web version.");
        if (Directory.Exists(Target)) Directory.Delete(Target, recursive: true);
        Directory.Move(fresh, Target);

        // Versions from before are of no use to this one.
        foreach (string other in Directory.GetDirectories(folder))
            if (!string.Equals(Path.GetFullPath(other), Path.GetFullPath(Target), StringComparison.OrdinalIgnoreCase))
                Directory.Delete(other, recursive: true);

        return Target;
    }
}
