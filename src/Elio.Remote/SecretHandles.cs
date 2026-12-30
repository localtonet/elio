using Elio.Core;

namespace Elio.Remote;

/// <summary>Where a secret is about to go, which says what may go there.</summary>
public enum SecretUse
{
    /// <summary>To the server at the other end, as a password does. The browser chooses that server.</summary>
    Password,

    /// <summary>Into a private key or its passphrase, which are used on this computer and go nowhere.</summary>
    Local,
}

/// <summary>
/// What the browser is given in place of a saved secret. The window in the browser works as the one on this
/// computer does: it takes what the vault says and puts it into the connection it asks for. What the browser's
/// vault says is a name, and the program puts the secret in its place when the connection is made. So a saved
/// password, passphrase or key never leaves this computer.
/// </summary>
/// <remarks>
/// The window reads into some of what it is given: an identity is a password and a key together. Such a value is
/// handed over in the same shape with a name in each place that holds a secret. A shape that is not known here is
/// handed over as one name for the whole, which the window then cannot read into but which gives nothing away.
/// </remarks>
public static class SecretHandles
{
    private const string Mark = "elio-kept:";
    private const string PasswordPart = "password";
    private const string KeyPart = "key";
    private const string PassphrasePart = "passphrase";
    private const string ScreenPart = "screen";

    /// <summary>The name for what <paramref name="id"/> keeps, which is <paramref name="secret"/>.</summary>
    public static string Cover(Guid id, string secret)
    {
        if (secret.StartsWith('{') && IdentitySecret.Read(secret) is { IsEmpty: false } identity)
        {
            return new IdentitySecret
            {
                Password = string.IsNullOrEmpty(identity.Password) ? identity.Password : Name(id, PasswordPart),
                PrivateKey = string.IsNullOrEmpty(identity.PrivateKey) ? identity.PrivateKey : Name(id, KeyPart),
                Passphrase = string.IsNullOrEmpty(identity.Passphrase) ? identity.Passphrase : Name(id, PassphrasePart),
            }.Write();
        }

        // The login of a remote screen: the window shows its user and port, and needs no more than a name for the password.
        if (DesktopLogin.Read(secret) is { } screen)
            return (screen with { Password = screen.Password.Length == 0 ? string.Empty : Name(id, ScreenPart) }).Write();

        return Name(id);
    }

    /// <summary>
    /// The secret a name stands for. What is not a name is given back as it is: that is what the user has just typed.
    /// </summary>
    /// <param name="kept">What the vault of this computer keeps under an id, or null.</param>
    /// <param name="use">
    /// Where it goes. A browser names a server and a secret, so without this it could name a saved key as the password
    /// for a server of its own, and read the key there.
    /// </param>
    /// <exception cref="InvalidOperationException">It is a name for something that is not kept any more, the vault is shut, or it may not go there.</exception>
    public static string? Reveal(string? value, Func<Guid, string?> kept, SecretUse use = SecretUse.Password)
    {
        if (value is null || !value.StartsWith(Mark, StringComparison.Ordinal)) return value;

        string name = value[Mark.Length..];
        int hash = name.IndexOf('#');
        string part = hash < 0 ? string.Empty : name[(hash + 1)..];
        if (!Guid.TryParse(hash < 0 ? name : name[..hash], out Guid id) || kept(id) is not string secret)
            throw new InvalidOperationException(L.T("A saved password could not be read. Open the vault on the computer that runs Elio."));

        string? found = part switch
        {
            PasswordPart => IdentitySecret.Read(secret)?.Password,
            KeyPart => IdentitySecret.Read(secret)?.PrivateKey,
            PassphrasePart => IdentitySecret.Read(secret)?.Passphrase,
            ScreenPart => DesktopLogin.Read(secret)?.Password,
            _ => secret,
        };
        if (use == SecretUse.Password && !MayBeSent(part, found))
            throw new InvalidOperationException("A saved key or passphrase stays on the computer that runs Elio, and cannot be used as a password.");

        return found;
    }

    // A key is told by what it is as well as by its name, since it may have been kept on its own. The whole of an
    // identity or of a remote screen's login is not a password either.
    private static bool MayBeSent(string part, string? secret) =>
        part is not (KeyPart or PassphrasePart)
        && (secret is null || !(IsKey(secret) || (part.Length == 0 && (Identity(secret) is not null || DesktopLogin.Read(secret) is not null))));

    private static bool IsKey(string secret) =>
        (secret.Contains("BEGIN", StringComparison.Ordinal) && secret.Contains("PRIVATE KEY", StringComparison.Ordinal))
        || secret.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal);

    // An identity with anything in it, one with only a passphrase included.
    private static IdentitySecret? Identity(string value) =>
        value.StartsWith('{') && IdentitySecret.Read(value) is { } identity && (identity.Password ?? identity.PrivateKey ?? identity.Passphrase) is not null ? identity : null;

    /// <summary>What of a value was typed into the browser, rather than named: the value, or the places in it.</summary>
    public static IEnumerable<string> Typed(string value)
    {
        IdentitySecret? identity = Identity(value);
        string?[] places = [value, identity?.Password, identity?.PrivateKey, identity?.Passphrase, DesktopLogin.Read(value)?.Password];
        return places.OfType<string>().Where(place => place.Length > 0 && !IsHandle(place));
    }

    /// <summary>
    /// What is to be saved when the browser saves <paramref name="value"/>: it may be what it was given, to keep
    /// under another id, or made of that and of something typed.
    /// </summary>
    public static string RevealAll(string value, Func<Guid, string?> kept)
    {
        if (!IsHandle(value)) return value;

        // A name on its own is kept again as what it stands for. Not a part of an identity that stays here: on its own
        // under a new id nothing would say any more what it is.
        if (value.StartsWith(Mark, StringComparison.Ordinal))
        {
            return value.EndsWith("#" + KeyPart, StringComparison.Ordinal) || value.EndsWith("#" + PassphrasePart, StringComparison.Ordinal)
                ? throw new InvalidOperationException("A saved key or passphrase can only be saved again as what it is.")
                : Reveal(value, kept, SecretUse.Local)!;
        }

        if (value.StartsWith('{') && IdentitySecret.Read(value) is { } identity)
        {
            return new IdentitySecret
            {
                Password = Reveal(identity.Password, kept),
                PrivateKey = Reveal(identity.PrivateKey, kept, SecretUse.Local),
                Passphrase = Reveal(identity.Passphrase, kept, SecretUse.Local),
            }.Write();
        }

        if (DesktopLogin.Read(value) is { } screen) return (screen with { Password = Reveal(screen.Password, kept)! }).Write();

        throw new InvalidOperationException("That value holds the name of a secret in a way that cannot be saved.");
    }

    /// <summary>Whether a value is a name rather than something typed. A name is never saved over what it names.</summary>
    public static bool IsHandle(string? value) => value is not null && value.Contains(Mark, StringComparison.Ordinal);

    private static string Name(Guid id, string part = "") => Mark + id.ToString("N") + (part.Length == 0 ? string.Empty : "#" + part);
}
