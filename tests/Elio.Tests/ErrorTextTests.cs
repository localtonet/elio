using System.Net.Sockets;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>Run in English, which is the key every translation is looked up by.</summary>
public sealed class ErrorTextTests
{
    [Fact]
    public void Of_ForeignExceptions_AreToldInElioWords()
    {
        Assert.Equal("The connection was refused. Check the address and the port.", ErrorText.Of(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal("No server was found with that name. Check the address.", ErrorText.Of(new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound))));
        Assert.Equal("The server could not be reached.", ErrorText.Of(new HttpRequestException("Connection failure")));
        Assert.Equal("The sign-in was not accepted. Check the user name, password or key.", ErrorText.Of(new SshAuthenticationException("Permission denied (password).")));
        Assert.Equal("No such file or folder.", ErrorText.Of(new SftpPathNotFoundException("No such file")));
        Assert.Equal("The server could not do that: Failure", ErrorText.Of(new SshException("Failure")));
        Assert.Equal("Access denied: /root/x", ErrorText.Of(new UnauthorizedAccessException("Access to the path '/root/x' is denied.")));
    }

    [Fact]
    public void Of_ElioOwnMessages_AreKeptAsTheyAre()
    {
        Assert.Equal("our words", ErrorText.Of(new UnauthorizedAccessException("our words")));
        Assert.Equal("our words", ErrorText.Of(new IOException("our words")));
        Assert.Equal("our words", ErrorText.Of(new InvalidOperationException("our words")));
    }
}
