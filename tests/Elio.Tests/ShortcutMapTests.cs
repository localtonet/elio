using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The shortcuts Elio starts with: each can be read as keys, no two ask for the same keys, and the ones that go to
/// a tab by its place are told apart from every other command.
/// </summary>
public sealed class ShortcutMapTests
{
    [Fact]
    public void Defaults_CanAllBeReadAsKeys()
    {
        foreach ((string action, string keys) in ShortcutMap.Defaults) Assert.True(ShortcutMap.IsValid(keys), $"{action}: {keys}");
    }

    [Fact]
    public void Defaults_GiveNoTwoCommandsTheSameKeys()
    {
        // Read and written back, so that two spellings of one key count as the same.
        var map = new ShortcutMap(new Dictionary<string, string>());

        IEnumerable<string> shared = ShortcutMap.Defaults.Keys
            .GroupBy(action => map.KeysFor(action), StringComparer.OrdinalIgnoreCase)
            .Where(sameKeys => sameKeys.Count() > 1)
            .Select(sameKeys => $"{sameKeys.Key}: {string.Join(", ", sameKeys)}");

        Assert.Empty(shared);
    }

    [Fact]
    public void Defaults_HaveAShortcutForEachOfTheFirstNineTabs()
    {
        for (int tab = 1; tab <= ShortcutMap.TabShortcuts; tab++) Assert.Contains(ShortcutMap.TabAction(tab), ShortcutMap.Defaults.Keys);
    }

    [Fact]
    public void TabOf_ReadsBackThePlaceTabActionWrote()
    {
        for (int tab = 1; tab <= ShortcutMap.TabShortcuts; tab++) Assert.Equal(tab, ShortcutMap.TabOf(ShortcutMap.TabAction(tab)));
    }

    [Theory]
    [InlineData("tab-0")]
    [InlineData("tab-10")]
    [InlineData("tab--1")]
    [InlineData("tab-+1")]
    [InlineData("tab- 1")]
    [InlineData("tab-x")]
    [InlineData("tab-")]
    [InlineData("next-tab")]
    [InlineData("last-tab")]
    [InlineData("reopen-tab")]
    [InlineData("")]
    public void TabOf_IsNullForAnyOtherCommand(string action) =>
        Assert.Null(ShortcutMap.TabOf(action));

    [Fact]
    public void AShortcutOfTheUsersOwn_TakesThePlaceOfTheDefault()
    {
        var map = new ShortcutMap(new Dictionary<string, string> { ["fullscreen"] = "Ctrl+K Ctrl+F" });

        Assert.Equal("Ctrl+K Ctrl+F", map.KeysFor("fullscreen"));
        Assert.NotNull(map.KeysFor("next-pane"));
    }
}
