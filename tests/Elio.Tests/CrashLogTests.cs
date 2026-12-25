using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

public sealed class CrashLogTests : TempDataDirectoryTest
{
    [Fact]
    public void ACrashIsToldAboutOnce()
    {
        string? report = CrashLog.Write(new InvalidOperationException("the end of it"), closesElio: true);

        Assert.Contains("the end of it", File.ReadAllText(report!), StringComparison.Ordinal);
        Assert.Equal(report, CrashLog.TakeUnseen());
        Assert.Null(CrashLog.TakeUnseen());
    }

    [Fact]
    public void AnErrorThatDidNotCloseElio_IsWrittenDownButNotTakenForACrash()
    {
        string? report = CrashLog.Write(new IOException("a read nobody waited for"), closesElio: false);

        Assert.Contains("a read nobody waited for", File.ReadAllText(report!), StringComparison.Ordinal);
        Assert.Null(CrashLog.TakeUnseen());
    }

    [Fact]
    public void ErrorsThatDidNotCloseElio_DoNotPushOutTheReportOfACrash()
    {
        string? crash = CrashLog.Write(new InvalidOperationException("the end of it"), closesElio: true);
        for (int i = 0; i < 15; i++)
        {
            Assert.NotNull(CrashLog.Write(new IOException("a read nobody waited for"), closesElio: false));

            // The time, down to the millisecond, is the name of the file.
            Thread.Sleep(2);
        }

        Assert.Equal(10, Directory.GetFiles(ElioPaths.LogDirectory, "error-*.log").Length);
        Assert.Equal(crash, CrashLog.TakeUnseen());
    }
}
