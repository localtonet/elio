using System.Globalization;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>The names of files on an FTP server, which can be in any character set, and have to go back as they came.</summary>
public class FtpTextTests
{
    private static readonly byte[] Turkish = [0xD6, 0xF0, 0x72, 0x65, 0x6E, 0x63, 0x69]; // Öğrenci in the set of Windows for Turkish

    private static Encoding Set(string name) => Charsets.Find(name) ?? throw new ArgumentException(name);

    [Fact]
    public void Names_AreUtf8_WhereNothingSpeaksAgainstIt()
    {
        var text = new FtpText(null);

        Assert.Equal("Öğrenci 日本.txt", text.Read(Encoding.UTF8.GetBytes("Öğrenci 日本.txt")));
        Assert.Equal(Encoding.UTF8.GetBytes("RETR Öğrenci 日本.txt"), text.Write("RETR Öğrenci 日本.txt"));
        Assert.Equal(Encoding.UTF8.GetBytes("a 😀 b"), text.Write("a 😀 b"));
    }

    [Fact]
    public void OneNameThatIsNot_SettlesItForTheWholeList()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");

            // A system without anything about languages does not know what was usual where.
            if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 1254) return;

            var text = new FtpText(null);
            text.LookAt([.. "plain.txt\n"u8, .. Turkish]);

            // Read by itself, the first would have passed for UTF-8 as well, and so would this pair of letters.
            Assert.Equal("plain.txt", text.Read("plain.txt"u8));
            Assert.Equal("Öğrenci", text.Read(Turkish));
            Assert.Equal("Ã¶", text.Read("ö"u8));
            Assert.Equal(Turkish, text.Write("Öğrenci"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void WhatAServerSays_SettlesNothing_ButANameInItDoes()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            if (CultureInfo.CurrentCulture.TextInfo.ANSICodePage != 1254) return;

            // Half of a name that was asked for, as it stands in the message of a server that puts it in quotation marks.
            var text = new FtpText(null);
            text.Read([.. "550 '"u8, 0xC4, .. "\\x9f': No such file"u8]);
            Assert.Equal(Encoding.UTF8.GetBytes("RETR ğ 日本.txt"), text.Write("RETR ğ 日本.txt"));

            // It is still shown as what it most likely is.
            string said = text.Read(Turkish);
            Assert.Equal("Öğrenci", FtpText.ForPeople(said));
            Assert.Equal("550 Öğrenci", new FtpReply(550, [said]).ToString());

            Assert.Equal("/Öğrenci", text.ReadName("/" + said));
            Assert.Equal([.. "CWD /"u8, .. Turkish], text.Write("CWD /Öğrenci"));
            Assert.Equal("Öğrenci", text.Read(Turkish));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void AServerThatPromisesUtf8_MayStillHaveAnOldName_WhichGoesBackAsItCame()
    {
        var text = new FtpText(null) { IsUtf8Promised = true };
        text.LookAt([.. "ö\n"u8, .. Turkish]);

        Assert.Equal("ö", text.Read("ö"u8));
        string old = text.Read(Turkish);
        Assert.EndsWith("renci", old);
        Assert.Equal([.. "DELE /srv/"u8, .. Turkish], text.Write("DELE /srv/" + old));
    }

    [Fact]
    public void AChosenSet_IsTakenAtItsWord()
    {
        var text = new FtpText(Set("CP1254"));
        text.LookAt("ö"u8);

        Assert.True(text.IsChosen);
        Assert.Equal("Öğrenci", text.Read(Turkish));
        Assert.Equal(Turkish, text.Write("Öğrenci"));
    }

    [Fact]
    public void ANameTheSetHasNoLettersFor_IsNotSentAsAnother()
    {
        var text = new FtpText(Set("CP1254"));

        Assert.Throws<IOException>(() => text.Write("DELE 日本.txt"));

        // Half of a pair stands for nothing, unless it is what a byte was kept as.
        Assert.Throws<IOException>(() => new FtpText(null).Write("DELE \uD83D.txt"));
        Assert.Throws<IOException>(() => new FtpText(null).Write("DELE \uDC41.txt"));
    }
}
