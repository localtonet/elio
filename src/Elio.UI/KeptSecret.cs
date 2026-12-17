namespace Elio.UI;

/// <summary>
/// Something random this device made up and keeps in its vault, on this device only: it is never synced. Made the first
/// time it is needed, and the same from one start to the next after that.
/// </summary>
internal sealed class KeptSecret(string name, Func<string> make)
{
    private string? _unsaved;

    /// <summary>The secret, made first if there is none and <paramref name="create"/> says so.</summary>
    public string? Get(bool create)
    {
        if (AppServices.Vault.GetLocal(name) is { Length: > 0 } saved) return saved;
        if (_unsaved is not null) return _unsaved;
        return create ? Renew() : null;
    }

    /// <summary>Puts a new one in its place.</summary>
    public string Renew()
    {
        string made = make();
        AppServices.Vault.SetLocal(name, made);

        // A vault that cannot be opened keeps nothing. The secret then lasts as long as this run, and no shorter.
        _unsaved = AppServices.Vault.GetLocal(name) is { Length: > 0 } ? null : made;
        return made;
    }
}
