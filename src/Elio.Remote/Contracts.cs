using System.Text.Json.Serialization;
using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

/// <summary>The names of what can be asked, in one place for both sides.</summary>
internal static class Ask
{
    public const string FilesSftp = "files.sftp";
    public const string FilesFtp = "files.ftp";
    public const string FilesList = "files.list";
    public const string FilesStat = "files.stat";
    public const string FilesMakeFolder = "files.mkdir";
    public const string FilesMakeFile = "files.mkfile";
    public const string FilesRename = "files.rename";
    public const string FilesChangeMode = "files.chmod";
    public const string FilesRemove = "files.remove";
    public const string FilesCopy = "files.copy";
    public const string FilesDeleteFile = "files.delfile";
    public const string FilesDeletePart = "files.delpart";
    public const string FilesRead = "files.read";
    public const string FilesWrite = "files.write";
    public const string FilesOpenRead = "files.open";
    public const string FilesReadAt = "files.readat";
    public const string FilesCloseRead = "files.closeread";
    public const string FilesReceive = "files.receive";
    public const string FilesClose = "files.close";
    public const string FilesSourceRead = "files.source.read";
    public const string FilesProgress = "files.progress";
    public const string FilesLost = "files.lost";

    public const string FilesSinkWrite = "files.sink.write";

    // Files worked on through a server's shell.
    public const string ShellOpen = "sh.open";
    public const string ShellOver = "sh.over";
    public const string ShellStart = "sh.start";
    public const string ShellList = "sh.list";
    public const string ShellStat = "sh.stat";
    public const string ShellMakeFolder = "sh.mkdir";
    public const string ShellPrivateFolder = "sh.private";
    public const string ShellFolderOfTerminal = "sh.folderof";
    public const string ShellWaits = "sh.waits";
    public const string ShellMakeFile = "sh.mkfile";
    public const string ShellMove = "sh.move";
    public const string ShellDelete = "sh.delete";
    public const string ShellChangeMode = "sh.chmod";
    public const string ShellRead = "sh.read";
    public const string ShellWrite = "sh.write";
    public const string ShellDownload = "sh.download";
    public const string ShellUpload = "sh.upload";
    public const string ShellRun = "sh.run";
    public const string ShellClose = "sh.close";
    public const string ShellLost = "sh.lost";

    public const string TunnelOpen = "tunnel.open";
    public const string TunnelStart = "tunnel.start";
    public const string TunnelStop = "tunnel.stop";
    public const string TunnelClose = "tunnel.close";
    public const string TunnelLost = "tunnel.lost";

    public const string DesktopWay = "desktop.way";
    public const string DesktopWayMac = "desktop.way.mac";
    public const string DesktopWayClose = "desktop.way.close";
    public const string DesktopRdp = "desktop.rdp";
    public const string DesktopVnc = "desktop.vnc";
    public const string DesktopMac = "desktop.mac";
    public const string DesktopStart = "desktop.start";
    public const string DesktopFrame = "desktop.frame";
    public const string DesktopInput = "desktop.input";
    public const string DesktopClose = "desktop.close";
    public const string DesktopDrop = "desktop.drop";
    public const string MacLoginWindow = "mac.loginwindow";

    // Said or asked by the program about a screen that is open.
    public const string DesktopTrust = "desktop.trust";
    public const string DesktopCursor = "desktop.cursor";
    public const string DesktopAccess = "desktop.access";
    public const string DesktopClipboard = "desktop.clipboard";

    public const string DataLoad = "data.load";
    public const string DataMerge = "data.merge";
    public const string DataSave = "data.save";
    public const string SecretSet = "data.secret.set";
    public const string SecretRemove = "data.secret.remove";

    /// <summary>Said by the program when the servers or secrets changed.</summary>
    public const string DataChanged = "data.changed";

    // Asked of the program.
    public const string Ssh = "ssh.open";
    public const string SshRun = "ssh.run";
    public const string Telnet = "telnet.open";
    public const string RawTcp = "rawtcp.open";
    public const string Serial = "serial.open";
    public const string Mosh = "mosh.open";
    public const string Shell = "shell.open";
    public const string Diagnose = "net.diagnose";
    public const string Containers = "local.containers";
    public const string KeyNew = "key.new";
    public const string KeyPublic = "key.public";

    public const string Read = "term.read";
    public const string Write = "term.write";
    public const string Resize = "term.resize";
    public const string Binary = "term.binary";
    public const string Close = "term.close";

    public const string System = "ssh.system";
    public const string CommandNames = "ssh.commands";
    public const string History = "ssh.history";
    public const string Status = "ssh.status";
    public const string Command = "ssh.command";

    // Asked of the browser, by a connection that is being made.
    public const string TrustKey = "login.trust";
    public const string Question = "login.question";
    public const string Waiting = "login.waiting";
    public const string CodeFailed = "login.codeFailed";
}

/// <summary>One server on the way to another, as the browser names it. A secret here may be a reference to one the program keeps.</summary>
internal sealed class HopDto
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string User { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? PrivateKeyPath { get; set; }
    public string? KeyPassphrase { get; set; }
    public bool UseAgent { get; set; }
    public string? PrivateKeyText { get; set; }
    public ProxyDto? Proxy { get; set; }
    public double? KeepAliveSeconds { get; set; }
    public string? OneTimeKey { get; set; }
    public bool UseKerberos { get; set; }
    public bool KeyIsPinned { get; set; }

    /// <summary>Whether there is somebody to put the server's questions to.</summary>
    public bool Asks { get; set; }
}

internal sealed class ProxyDto
{
    public ProxyKind Kind { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? Command { get; set; }
}

internal sealed class SshOpenDto
{
    /// <summary>Which opening this is, so that a question that comes back finds who asked for it.</summary>
    public int Attempt { get; set; }

    public List<HopDto> Path { get; set; } = [];
    public int Columns { get; set; }
    public int Rows { get; set; }
    public List<PortForward>? Forwards { get; set; }
    public bool ForwardAgent { get; set; }
    public bool ForwardX11 { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public bool ShareConnection { get; set; }
    public string? TerminalType { get; set; }
    public string? Command { get; set; }

    /// <summary>The port on the far computer that a way to its desktop leads to.</summary>
    public int TargetPort { get; set; }

    public int? MaxWidth { get; set; }
    public int? FramesPerSecond { get; set; }
}

/// <summary>Why a connection was not made, where the browser has to know which server of the path it was about.</summary>
internal sealed class HopFailureDto
{
    public int Attempt { get; set; }
    public int Hop { get; set; }
    public string? Algorithm { get; set; }
    public string? Fingerprint { get; set; }
    public string? CertificateNote { get; set; }
    public bool CodeSent { get; set; }
    public string? KerberosProblem { get; set; }
}

internal sealed class QuestionDto
{
    public int Attempt { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool Echo { get; set; }
    public string Instruction { get; set; } = string.Empty;
    public double WaitSeconds { get; set; }
}

internal sealed class AnswerDto
{
    public string? Text { get; set; }
    public bool Yes { get; set; }
}

internal sealed class OpenDto
{
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public int Columns { get; set; }
    public int Rows { get; set; }
    public string? TerminalType { get; set; }
    public string? Key { get; set; }
    public SerialSettings? Serial { get; set; }
    public string? Directory { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
}

/// <summary>A terminal the program has opened for the browser.</summary>
internal sealed class TerminalDto
{
    public int Handle { get; set; }
    public string? Description { get; set; }
    public bool KeepsScreen { get; set; }
    public bool PlainKeyboard { get; set; }
    public List<string>? ForwardProblems { get; set; }
}

/// <summary>What goes with the bytes of one read.</summary>
internal sealed class ReadDto
{
    public bool Ended { get; set; }
    public bool Lost { get; set; }
    public bool Repeats { get; set; }
}

internal sealed class SizeDto
{
    public int Columns { get; set; }
    public int Rows { get; set; }
}

internal sealed class RunDto
{
    public string Command { get; set; } = string.Empty;
    public int Most { get; set; }
}

internal sealed class CommandResultDto
{
    public int? ExitCode { get; set; }
    public string Output { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public double Seconds { get; set; }
    public string? Failure { get; set; }
}

internal sealed class TextDto
{
    public string? Text { get; set; }
    public string[]? Lines { get; set; }
    public ServerSystem System { get; set; }
    public ServerStatus? Status { get; set; }
    public CommandResultDto? Result { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(SshOpenDto))]
[JsonSerializable(typeof(HopFailureDto))]
[JsonSerializable(typeof(DataDto))]
[JsonSerializable(typeof(TunnelDto))]
[JsonSerializable(typeof(DesktopDto))]
[JsonSerializable(typeof(DesktopInputDto))]
[JsonSerializable(typeof(FileDto))]
[JsonSerializable(typeof(ShellDto))]
[JsonSerializable(typeof(List<DiagnosticStep>))]
[JsonSerializable(typeof(List<HostEntry>))]
[JsonSerializable(typeof(FilesOpenedDto))]
[JsonSerializable(typeof(FtpDto))]
[JsonSerializable(typeof(ListingDto))]
[JsonSerializable(typeof(StatDto))]
[JsonSerializable(typeof(ProgressDto))]
[JsonSerializable(typeof(QuestionDto))]
[JsonSerializable(typeof(AnswerDto))]
[JsonSerializable(typeof(OpenDto))]
[JsonSerializable(typeof(TerminalDto))]
[JsonSerializable(typeof(ReadDto))]
[JsonSerializable(typeof(SizeDto))]
[JsonSerializable(typeof(RunDto))]
[JsonSerializable(typeof(TextDto))]
internal sealed partial class RemoteJsonContext : JsonSerializerContext;
