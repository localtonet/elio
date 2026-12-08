using System.ComponentModel;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace Elio.Core;

/// <summary>
/// What to tell the user about a failure, in their language. Elio's own exceptions are already written that way; those
/// of .NET, the system and the SSH library are in English, so they are told apart by what they are and put into words here.
/// </summary>
public static class ErrorText
{
    // The SSH library is known by its type names, so that this can stay below everything that uses it.
    private const string SshNamespace = "Renci.SshNet.Common";

    // What Windows calls a file held by another program, and a full disk.
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private const int FileExists = unchecked((int)0x80070050);
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private const int InvalidName = unchecked((int)0x8007007B);
    private const int InvalidParameter = unchecked((int)0x80070057);
    private const int NotADirectory = unchecked((int)0x8007010B);

    public static string Of(Exception error) => error switch
    {
        SocketException socket => OfSocket(socket.SocketErrorCode),
        HttpRequestException http => OfHttp(http),

        // How HttpClient says that it gave up waiting.
        TaskCanceledException { InnerException: TimeoutException } => L.T("No answer came in time."),
        _ when error.GetType().Namespace == SshNamespace => OfSsh(error),

        FileNotFoundException { FileName: { Length: > 0 } file } => L.T("{0} not found.", file),
        FileNotFoundException or DirectoryNotFoundException => L.T("No such file or folder."),

        // Elio throws this one too, with words of its own; only the system's is replaced.
        UnauthorizedAccessException when error.Message.StartsWith("Access to the path", StringComparison.Ordinal) => L.T("Access denied: {0}", Quoted(error.Message)),

        // A stream over a socket wraps what went wrong with the socket.
        IOException { InnerException: SocketException socket } wrapped when wrapped.GetType() == typeof(IOException) => OfSocket(socket.SocketErrorCode),
        IOException { HResult: SharingViolation or LockViolation } => L.T("The file is being used by another program."),
        IOException { HResult: DiskFull or HandleDiskFull } => L.T("There is not enough space on the disk."),

        IOException { HResult: FileExists or AlreadyExists } => L.T("A file or folder with that name already exists."),
        IOException { HResult: InvalidName or InvalidParameter or NotADirectory } => L.T("That name is not valid."),

        AuthenticationException => L.T("A secure connection could not be set up."),
        FormatException when error.Message.Contains("Base-64", StringComparison.Ordinal) => L.T("The data could not be read: it is not in the expected format."),
        JsonException => L.T("The data could not be read: it is not in the expected format."),
        Win32Exception when error.Message.StartsWith("An error occurred trying to start process", StringComparison.Ordinal) => L.T("Could not start the program: {0}", Quoted(error.Message)),
        _ => error.Message,
    };

    private static string OfSocket(SocketError error) => error switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => L.T("No server was found with that name. Check the address."),
        SocketError.ConnectionRefused => L.T("The connection was refused. Check the address and the port."),
        SocketError.TimedOut => L.T("No answer came in time."),
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostDown => L.T("The network cannot reach the server."),
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => L.T("The other side closed the connection."),
        SocketError.AddressAlreadyInUse or SocketError.AccessDenied => L.T("The port is in use by another program, or access is not allowed."),
        _ => L.T("Network error ({0}).", error),
    };

    private static string OfHttp(HttpRequestException error)
    {
        if (error.StatusCode is { } status) return L.T("The server answered with error {0}.", (int)status);

        for (Exception? inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException socket) return OfSocket(socket.SocketErrorCode);
            if (inner is AuthenticationException) return L.T("A secure connection could not be set up.");
        }

        return error.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => L.T("No server was found with that name. Check the address."),
            HttpRequestError.SecureConnectionError => L.T("A secure connection could not be set up."),
            _ => L.T("The server could not be reached."),
        };
    }

    private static string OfSsh(Exception error) => error.GetType().Name switch
    {
        "SshAuthenticationException" => L.T("The sign-in was not accepted. Check the user name, password or key."),
        "SshPassPhraseNullOrEmptyException" => L.T("This key is protected by a passphrase. Enter it below."),
        "SshOperationTimeoutException" => L.T("No answer came in time."),
        "SshConnectionException" => L.T("The other side closed the connection."),
        "SftpPathNotFoundException" => L.T("No such file or folder."),
        "SftpPermissionDeniedException" => L.T("Permission denied."),

        // Whatever else the server said is kept, since it is all there is to go on.
        _ => L.T("The server could not do that: {0}", error.Message),
    };

    // The name between the quotes of a .NET message, or the whole message if it has none.
    private static string Quoted(string message)
    {
        int from = message.IndexOf('\'');
        int to = message.IndexOf('\'', from + 1);
        return from >= 0 && to > from ? message[(from + 1)..to] : message;
    }
}
