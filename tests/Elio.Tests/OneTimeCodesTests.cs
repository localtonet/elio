using System.Text;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// One-time codes as RFC 6238 works them out, the Base32 their key is written in, and reading what a user pastes:
/// the bare key or an otpauth:// address. The expected codes are the ones the RFCs print, and the others were worked
/// out a second time by a program that shares no code with Elio.
/// </summary>
public sealed class OneTimeCodesTests
{
    // The keys of RFC 6238, appendix B: the ASCII digits "1234567890" repeated to 20, 32 and 64 bytes, in Base32.
    private const string Sha1Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
    private const string Sha256Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZA====";
    private const string Sha512Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNA=";

    // The key every example of an authenticator app uses: ten bytes, sixteen letters.
    private const string Example = "JBSWY3DPEHPK3PXP";

    private static DateTimeOffset At(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);

    private static OneTimeKey Key(string text)
    {
        OneTimeKey? key = OneTimeKey.Parse(text, out string problem);
        Assert.True(key is not null, problem);
        Assert.Equal(string.Empty, problem);
        return key!;
    }

    private static string Refused(string? text)
    {
        Assert.Null(OneTimeKey.Parse(text, out string problem));
        Assert.NotEqual(string.Empty, problem);
        return problem;
    }

    // The codes.

    [Fact]
    public void TheKeysOfTheRfc_AreTheDigitsTheRfcNames()
    {
        Assert.Equal("12345678901234567890", Encoding.ASCII.GetString(Base32.Decode(Sha1Secret)!));
        Assert.Equal("12345678901234567890123456789012", Encoding.ASCII.GetString(Base32.Decode(Sha256Secret)!));
        Assert.Equal("1234567890123456789012345678901234567890123456789012345678901234", Encoding.ASCII.GetString(Base32.Decode(Sha512Secret)!));
    }

    [Theory]
    [InlineData(59L, "94287082", "46119246", "90693936")]
    [InlineData(1111111109L, "07081804", "68084774", "25091201")]
    [InlineData(1111111111L, "14050471", "67062674", "99943326")]
    [InlineData(1234567890L, "89005924", "91819424", "93441116")]
    [InlineData(2000000000L, "69279037", "90698825", "38618901")]
    [InlineData(20000000000L, "65353130", "77737706", "47863826")]
    public void CodeAt_TheTimesOfRfc6238_GivesTheCodesOfItsTable(long seconds, string sha1, string sha256, string sha512)
    {
        Assert.Equal(sha1, Key($"otpauth://totp/rfc?secret={Sha1Secret}&algorithm=SHA1&digits=8").CodeAt(At(seconds)));
        Assert.Equal(sha256, Key($"otpauth://totp/rfc?secret={Sha256Secret}&algorithm=SHA256&digits=8").CodeAt(At(seconds)));
        Assert.Equal(sha512, Key($"otpauth://totp/rfc?secret={Sha512Secret}&algorithm=SHA512&digits=8").CodeAt(At(seconds)));
    }

    [Fact]
    public void CodeFor_TheCountersOfRfc4226_GivesItsSixDigitCodes()
    {
        OneTimeKey key = Key(Sha1Secret);
        string[] expected = ["755224", "287082", "359152", "969429", "338314", "254676", "287922", "162583", "399871", "520489"];

        Assert.Equal(expected, Enumerable.Range(0, 10).Select(counter => key.CodeFor(counter)));
    }

    [Fact]
    public void CodeAt_BareKey_UsesSha1SixDigitsAndThirtySeconds()
    {
        OneTimeKey key = Key(Example);

        Assert.Equal((OneTimeHash.Sha1, 6, 30), (key.Hash, key.Digits, key.Period));
        Assert.Equal("282760", key.CodeAt(At(0)));
        Assert.Equal("282760", key.CodeAt(At(29)));
        Assert.Equal("996554", key.CodeAt(At(30)));
        Assert.Equal("324550", key.CodeAt(At(1700000000)));
        Assert.Equal("367665", key.CodeAt(At(1700000030)));
    }

    [Fact]
    public void CodeAt_OtherDigitsPeriodAndHash_AreAllTakenFromTheAddress()
    {
        OneTimeKey key = Key($"otpauth://totp/Example:alice@example.com?secret={Example}&issuer=Example&algorithm=SHA256&digits=7&period=60");

        Assert.Equal((OneTimeHash.Sha256, 7, 60), (key.Hash, key.Digits, key.Period));
        Assert.Equal("1205722", key.CodeAt(At(1700000000)));
    }

    [Fact]
    public void CodeFor_KeepsLeadingZeros()
    {
        // 07081804 in the RFC's table begins with one, and a code cut short would be refused by the server.
        string code = Key($"otpauth://totp/rfc?secret={Sha1Secret}&digits=8").CodeAt(At(1111111109));

        Assert.Equal(8, code.Length);
        Assert.StartsWith("0", code, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeFor_APeriodBefore1970_IsWorkedOutAllTheSame()
    {
        Assert.Equal("094451", Key(Sha1Secret).CodeFor(-1));
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(29L, 0L)]
    [InlineData(30L, 1L)]
    [InlineData(59L, 1L)]
    [InlineData(-1L, -1L)]
    [InlineData(-30L, -1L)]
    [InlineData(-31L, -2L)]
    public void StepAt_CountsWholePeriods_RoundedDown(long seconds, long step)
    {
        Assert.Equal(step, Key(Example).StepAt(At(seconds)));
    }

    [Fact]
    public void Until_IsTheTimeLeftBeforeAPeriodBegins_AndNothingOnceItHas()
    {
        OneTimeKey key = Key(Example);

        Assert.Equal(TimeSpan.FromSeconds(30), key.Until(1, At(0)));
        Assert.Equal(TimeSpan.FromMilliseconds(500), key.Until(1, At(29).AddMilliseconds(500)));
        Assert.Equal(TimeSpan.Zero, key.Until(1, At(30)));
        Assert.Equal(TimeSpan.Zero, key.Until(0, At(10)));
        Assert.Equal(TimeSpan.FromSeconds(45), key.Until(2, At(15)));
    }

    [Fact]
    public void Until_APeriodTooFarAwayToCount_DoesNotOverflow()
    {
        Assert.Equal(TimeSpan.MaxValue, Key(Example).Until(long.MaxValue, At(0)));
    }

    // What is kept, and what is shown.

    [Fact]
    public void Write_IsAnAddressWithTheKeyAndItsSettings_AndNothingElse()
    {
        Assert.Equal($"otpauth://totp/?secret={Example}&algorithm=SHA1&digits=6&period=30", Key(Example).Write());
        Assert.Equal(
            $"otpauth://totp/?secret={Example}&algorithm=SHA512&digits=8&period=45",
            Key($"otpauth://totp/Example%20Corp:alice@example.com?issuer=Example%20Corp&secret={Example}&algorithm=sha512&digits=8&period=45").Write());
    }

    [Fact]
    public void Write_TheSameKeyTypedInDifferentWays_IsOneText()
    {
        string written = Key(Example).Write();

        Assert.Equal(written, Key("jbsw y3dp ehpk 3pxp").Write());
        Assert.Equal(written, Key("JBSW-Y3DP-EHPK-3PXP").Write());
        Assert.Equal(written, Key("  " + Example + "\r\n").Write());
        Assert.Equal(written, Key(Example + "======").Write());
        Assert.Equal(written, Key($"OTPAUTH://TOTP/label?SECRET={Example.ToLowerInvariant()}").Write());
    }

    [Fact]
    public void Read_WhatWriteProduced_IsTheSameKey()
    {
        OneTimeKey key = Key($"otpauth://totp/x?secret={Sha256Secret}&algorithm=SHA256&digits=8&period=60");

        OneTimeKey? read = OneTimeKey.Read(key.Write());

        Assert.NotNull(read);
        Assert.Equal((key.Hash, key.Digits, key.Period, key.Fingerprint), (read.Hash, read.Digits, read.Period, read.Fingerprint));
        Assert.Equal(key.CodeAt(At(1234567890)), read.CodeAt(At(1234567890)));
        Assert.Equal(key.Write(), read.Write());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a key at all")]
    [InlineData("{\"Password\":\"x\"}")]
    public void Read_NothingOrSomethingElse_IsNoKey(string? stored)
    {
        Assert.Null(OneTimeKey.Read(stored));
    }

    [Fact]
    public void Fingerprint_TellsKeysApart_WithoutBeingTheKey()
    {
        OneTimeKey key = Key(Example);

        Assert.Equal(key.Fingerprint, Key("jbsw-y3dp-ehpk-3pxp").Fingerprint);
        Assert.NotEqual(key.Fingerprint, Key(Sha1Secret).Fingerprint);
        Assert.NotEqual(key.Fingerprint, Key($"otpauth://totp/?secret={Example}&digits=8").Fingerprint);
        Assert.NotEqual(key.Fingerprint, Key($"otpauth://totp/?secret={Example}&period=60").Fingerprint);
        Assert.NotEqual(key.Fingerprint, Key($"otpauth://totp/?secret={Example}&algorithm=SHA256").Fingerprint);

        Assert.Matches("^[0-9A-F]{64}$", key.Fingerprint);
        Assert.DoesNotContain(Example, key.Fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToString_NeverShowsTheKey()
    {
        // What ends up in a log or a message by accident is whatever ToString gives.
        OneTimeKey key = Key(Example);

        Assert.DoesNotContain(Example, key.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Example, $"{key}", StringComparison.OrdinalIgnoreCase);
    }

    // Addresses.

    [Theory]
    [InlineData("otpauth://totp/Example:alice@example.com?secret=JBSWY3DPEHPK3PXP&issuer=Example")]
    [InlineData("otpauth://totp?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://totp/?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://totp/a/b/c?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP#and-a-fragment")]
    [InlineData("otpauth://totp/x?secret=JBSW%20Y3DP%20EHPK%203PXP")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP%3D%3D")]
    [InlineData("otpauth://totp/x?&&secret=JBSWY3DPEHPK3PXP&")]
    [InlineData("otpauth://totp/x?image=https%3A%2F%2Fexample.com%2Flogo.png&secret=JBSWY3DPEHPK3PXP&lock=true&counter=7")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&algorithm=SHA1&digits=6&period=30")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&algorithm=sha1")]
    [InlineData("Otpauth://Totp/x?Secret=JBSWY3DPEHPK3PXP&Algorithm=SHA1&Digits=6&Period=30")]
    public void Parse_AnAddress_GivesTheSameKeyAsTheBareOne(string address)
    {
        Assert.Equal(Key(Example).Write(), Key(address).Write());
    }

    [Theory]
    [InlineData("SHA1", OneTimeHash.Sha1)]
    [InlineData("sha1", OneTimeHash.Sha1)]
    [InlineData("SHA-1", OneTimeHash.Sha1)]
    [InlineData("SHA256", OneTimeHash.Sha256)]
    [InlineData("sha-256", OneTimeHash.Sha256)]
    [InlineData("SHA512", OneTimeHash.Sha512)]
    [InlineData("Sha-512", OneTimeHash.Sha512)]
    public void Parse_Algorithm_IsReadInEitherCaseWithOrWithoutADash(string algorithm, OneTimeHash hash)
    {
        Assert.Equal(hash, Key($"otpauth://totp/x?secret={Example}&algorithm={algorithm}").Hash);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Parse_Digits_SixToEight_AreTaken(int digits)
    {
        OneTimeKey key = Key($"otpauth://totp/x?secret={Example}&digits={digits}");

        Assert.Equal(digits, key.Digits);
        Assert.Equal(digits, key.CodeAt(At(1700000000)).Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(86400)]
    public void Parse_Period_AnyFromASecondToADay_IsTaken(int period)
    {
        Assert.Equal(period, Key($"otpauth://totp/x?secret={Example}&period={period}").Period);
    }

    [Theory]
    [InlineData("otpauth://hotp/Example:alice?secret=JBSWY3DPEHPK3PXP&counter=0")]
    [InlineData("otpauth://HOTP/x?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("OTPAUTH://hotp?secret=JBSWY3DPEHPK3PXP&counter=12")]
    [InlineData("otpauth://hotp")]
    public void Parse_AnAddressForCounterBasedCodes_IsRefused_AndTheMessageSaysWhy(string address)
    {
        string problem = Refused(address);

        Assert.Contains("counter-based", problem, StringComparison.Ordinal);
        Assert.Contains("HOTP", problem, StringComparison.Ordinal);
        Assert.Contains("not supported", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("otpauth://totp/x")]
    [InlineData("otpauth://totp/x?")]
    [InlineData("otpauth://totp/x?secret=")]
    [InlineData("otpauth://totp/x?secret=%20%20")]
    [InlineData("otpauth://totp/x?issuer=Example&digits=6")]
    [InlineData("otpauth://totp/x?secret")]
    public void Parse_AnAddressWithoutAKey_IsRefused(string address)
    {
        Assert.Contains("no key", Refused(address), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MD5")]
    [InlineData("SHA384")]
    [InlineData("SHA3-256")]
    [InlineData("")]
    [InlineData("SHA1 ")]
    [InlineData("SHA2560")]
    public void Parse_AHashThatIsNotOneOfTheThree_IsRefused(string algorithm)
    {
        Assert.Contains("hash", Refused($"otpauth://totp/x?secret={Example}&algorithm={Uri.EscapeDataString(algorithm)}"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("9")]
    [InlineData("0")]
    [InlineData("-6")]
    [InlineData("+6")]
    [InlineData("6.0")]
    [InlineData(" 6")]
    [InlineData("six")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void Parse_DigitsOtherThanSixToEight_AreRefused(string digits)
    {
        Assert.Contains("6 to 8 digits", Refused($"otpauth://totp/x?secret={Example}&digits={Uri.EscapeDataString(digits)}"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-30")]
    [InlineData("86401")]
    [InlineData("30s")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public void Parse_APeriodThatIsNotOne_IsRefused(string period)
    {
        Assert.Contains("between 1 second and a day", Refused($"otpauth://totp/x?secret={Example}&period={Uri.EscapeDataString(period)}"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&SECRET=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&digits=6&digits=8")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&period=30&period=60")]
    [InlineData("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&algorithm=SHA1&algorithm=SHA512")]
    public void Parse_ASettingGivenTwice_IsRefused_RatherThanGuessedAt(string address)
    {
        Refused(address);
    }

    [Theory]
    [InlineData("otpauth://")]
    [InlineData("otpauth:///x?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://steam/x?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://totpx/x?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth://yaotp/x?secret=JBSWY3DPEHPK3PXP")]
    public void Parse_AnAddressOfAnotherKind_IsRefused(string address)
    {
        Assert.Contains("otpauth://", Refused(address), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void Parse_Nothing_IsRefused(string? text)
    {
        Refused(text);
    }

    [Theory]
    [InlineData("JBSWY3DPEHPK3PX1")]
    [InlineData("JBSWY3DPEHPK3PX8")]
    [InlineData("JBSWY3DPEHPK3PX0")]
    [InlineData("JBSWY3DP!EHPK3PXP")]
    [InlineData("JBSWY3DP=EHPK3PXP")]
    [InlineData("JBSWY3DPEHPK3PXÉ")]
    [InlineData("https://example.com/?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("otpauth:/totp/x?secret=JBSWY3DPEHPK3PXP")]
    [InlineData("123456")]
    public void Parse_TextThatIsNotBase32_IsRefused(string text)
    {
        Assert.Contains("A to Z", Refused(text), StringComparison.Ordinal);
        Assert.Contains("A to Z", Refused($"otpauth://totp/x?secret={Uri.EscapeDataString(text)}"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("ABCDEF")]
    [InlineData("234567")]
    [InlineData("JBSWY3DP")]
    [InlineData("JBSWY3DPEHPK3PX")]
    [InlineData("====")]
    [InlineData("- - -")]
    public void Parse_AKeyTooShortToBeOne_IsRefused(string text)
    {
        Assert.Contains("too short", Refused(text), StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TextFarLongerThanAnyKey_IsRefused_WithoutBeingLookedAt()
    {
        Refused(new string('A', 4097));
        Refused("otpauth://totp/x?secret=" + new string('A', 5000));

        // And the longest that is still read is a key.
        Assert.NotNull(OneTimeKey.Parse(new string('A', 4096), out _));
    }

    [Fact]
    public void Parse_AProblem_NeverRepeatsWhatWasPasted()
    {
        // The messages are shown in a dialog, and what was pasted may be most of a key.
        string[] pasted =
        [
            "JBSWY3DPEHPK3PX1", "JBSWY3DP", $"otpauth://hotp/x?secret={Example}", $"otpauth://totp/x?secret={Example}&digits=12",
            $"otpauth://totp/x?secret={Example}&period=0", $"otpauth://totp/x?secret={Example}&algorithm=MD5", $"otpauth://totp/x?secret={Example}&secret={Example}",
        ];

        foreach (string text in pasted)
        {
            string problem = Refused(text);
            Assert.DoesNotContain("JBSWY3DP", problem, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Parse_AnyText_NeverThrows()
    {
        const string alphabet = "otpauth://totp/hotp?secret=&algorithm=SHA1SHA256SHA512&digits=678&period=30%=#-+ \t\r\nABCDEFGHIJKLMNOPQRSTUVWXYZ234567abc019\u00e9\ud83d\ude00\ud800\udc00\0";
        string[] good =
        [
            Example,
            $"otpauth://totp/Example:alice@example.com?secret={Example}&issuer=Example&algorithm=SHA256&digits=8&period=60",
            $"otpauth://hotp/x?secret={Example}&counter=1",
        ];
        var random = new Random(6238);

        for (int round = 0; round < 20000; round++)
        {
            string text;
            if (round % 2 == 0)
            {
                var noise = new StringBuilder();
                int length = random.Next(120);
                for (int i = 0; i < length; i++) noise.Append(random.Next(8) == 0 ? (char)random.Next(char.MaxValue + 1) : alphabet[random.Next(alphabet.Length)]);
                text = (random.Next(3) == 0 ? "otpauth://totp/x?" : string.Empty) + noise;
            }
            else
            {
                // A good address with a few characters changed, dropped or added, or its end cut off.
                var changed = new StringBuilder(good[random.Next(good.Length)]);
                for (int c = random.Next(1, 5); c > 0 && changed.Length > 0; c--)
                {
                    int at = random.Next(changed.Length);
                    switch (random.Next(4))
                    {
                        case 0:
                            changed[at] = (char)random.Next(char.MaxValue + 1);
                            break;
                        case 1:
                            changed.Remove(at, 1);
                            break;
                        case 2:
                            changed.Insert(at, alphabet[random.Next(alphabet.Length)]);
                            break;
                        default:
                            changed.Length = at;
                            break;
                    }
                }

                text = changed.ToString();
            }

            Exception? thrown = Record.Exception(() =>
            {
                OneTimeKey? key = OneTimeKey.Parse(text, out string problem);

                // Either a key that works and no complaint, or no key and a complaint.
                Assert.Equal(key is null, problem.Length > 0);
                if (key is null) return;

                Assert.InRange(key.Digits, 6, 8);
                Assert.InRange(key.Period, 1, 86400);
                Assert.Equal(key.Digits, key.CodeAt(At(1700000000)).Length);
                Assert.Equal(key.Fingerprint, OneTimeKey.Read(key.Write())?.Fingerprint);
            });
            Assert.True(thrown is null, $"Round {round} threw {thrown?.GetType().Name} for a text of {text.Length} characters: {thrown?.Message}");
        }
    }

    // Base32.

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_Encode_TheExamplesOfRfc4648_WithoutThePadding(string text, string encoded)
    {
        Assert.Equal(encoded, Base32.Encode(Encoding.ASCII.GetBytes(text)));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("MY======", "f")]
    [InlineData("MZXQ====", "fo")]
    [InlineData("MZXW6===", "foo")]
    [InlineData("MZXW6YQ=", "foob")]
    [InlineData("MZXW6YTB", "fooba")]
    [InlineData("MZXW6YTBOI======", "foobar")]
    [InlineData("MZXW6YTBOI", "foobar")]
    [InlineData("mzxw6ytboi", "foobar")]
    [InlineData("MzXw6YtBoI", "foobar")]
    [InlineData("MZXW 6YTB OI", "foobar")]
    [InlineData("MZXW-6YTB-OI", "foobar")]
    [InlineData(" \tMZXW6\r\nYTBOI\u00a0=\n=", "foobar")]
    [InlineData("MZXW6YTBOI=", "foobar")]
    [InlineData("====", "")]
    public void Base32_Decode_EitherCase_PassingOverSpacesDashesAndPadding(string encoded, string text)
    {
        Assert.Equal(text, Encoding.ASCII.GetString(Base32.Decode(encoded)!));
    }

    [Theory]
    [InlineData("MZ", "f")]
    [InlineData("MZXW7", "foo")]
    [InlineData("M", "")]
    public void Base32_Decode_BitsLeftOverAfterTheLastByte_AreDropped(string encoded, string text)
    {
        Assert.Equal(text, Encoding.ASCII.GetString(Base32.Decode(encoded)!));
    }

    [Theory]
    [InlineData("MZXW6YTBO1")]
    [InlineData("MZXW6YTBO0")]
    [InlineData("MZXW6YTBO8")]
    [InlineData("MZXW6YTBO9")]
    [InlineData("MZXW6_YTBOI")]
    [InlineData("MZXW6+YTBOI")]
    [InlineData("MZXW6/YTBOI")]
    [InlineData("MZXW6YTBOÏ")]
    [InlineData("MZ=XW6")]
    [InlineData("MY======MY")]
    public void Base32_Decode_AnythingElse_IsNotBase32(string encoded)
    {
        Assert.Null(Base32.Decode(encoded));
    }

    [Fact]
    public void Base32_Decode_NothingAndWhatIsNotText_IsNotBase32()
    {
        Assert.Null(Base32.Decode(null));
        Assert.Null(Base32.Decode("\0"));
        Assert.Null(Base32.Decode("MZXW6\u0007YTBOI"));
        Assert.Null(Base32.Decode("MZXW6\u200bYTBOI"));
    }

    [Fact]
    public void Base32_EncodeThenDecode_GivesBackEveryLength()
    {
        var random = new Random(4648);
        for (int length = 0; length <= 70; length++)
        {
            byte[] data = new byte[length];
            random.NextBytes(data);

            string encoded = Base32.Encode(data);

            Assert.Equal(((length * 8) + 4) / 5, encoded.Length);
            Assert.Matches("^[A-Z2-7]*$", encoded);
            Assert.Equal(data, Base32.Decode(encoded));
            Assert.Equal(data, Base32.Decode(encoded.ToLowerInvariant()));
        }
    }
}
