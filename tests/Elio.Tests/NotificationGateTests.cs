using System.Text.Json;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// When something in a tab goes out as a notification of the operating system, with a setting that is switched and a
/// clock that is moved by hand.
/// </summary>
public sealed class NotificationGateTests
{
    private sealed class Desk
    {
        public bool SettingOn { get; set; } = true;

        public long Now { get; set; } = 1_000_000;

        public NotificationGate Gate { get; }

        public Desk() => Gate = new NotificationGate(() => SettingOn, () => Now);

        public void Wait(TimeSpan time) => Now += (long)time.TotalMilliseconds;

        /// <summary>Something asks for attention in a tab while the user is in another program.</summary>
        public bool Rings(object tab) => Gate.Allows(tab, windowInFront: false);
    }

    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void TheFirstThingInATab_WhileTheUserIsElsewhere_GoesOut()
    {
        var desk = new Desk();

        Assert.True(desk.Rings(new object()));
    }

    [Fact]
    public void WhileTheWindowIsInFront_NothingGoesOut()
    {
        var desk = new Desk();
        object tab = new();

        Assert.False(desk.Gate.Allows(tab, windowInFront: true));

        desk.Wait(TimeSpan.FromMinutes(10));
        Assert.False(desk.Gate.Allows(tab, windowInFront: true));
    }

    [Fact]
    public void WithTheSettingOff_NothingGoesOut()
    {
        var desk = new Desk { SettingOn = false };
        object tab = new();

        Assert.False(desk.Rings(tab));

        desk.Wait(TimeSpan.FromMinutes(10));
        Assert.False(desk.Rings(tab));
    }

    [Fact]
    public void TheSetting_IsReadEachTime()
    {
        var desk = new Desk { SettingOn = false };
        object tab = new();
        Assert.False(desk.Rings(tab));

        desk.SettingOn = true;
        Assert.True(desk.Rings(tab));

        desk.SettingOn = false;
        desk.Wait(NotificationGate.Pause);
        Assert.False(desk.Rings(tab));
    }

    [Fact]
    public void ATab_WaitsOutThePause_BeforeItsNextOne()
    {
        var desk = new Desk();
        object tab = new();
        Assert.True(desk.Rings(tab));

        Assert.False(desk.Rings(tab));

        desk.Wait(NotificationGate.Pause - Moment);
        Assert.False(desk.Rings(tab));

        desk.Wait(Moment);
        Assert.True(desk.Rings(tab));
        Assert.False(desk.Rings(tab));
    }

    [Fact]
    public void ThePause_IsAFewSeconds() =>
        Assert.InRange(NotificationGate.Pause, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

    [Fact]
    public void ATabThatNeverStopsRinging_GetsOneNotificationPerPause()
    {
        var desk = new Desk();
        object tab = new();
        TimeSpan step = TimeSpan.FromMilliseconds(100);
        TimeSpan watched = TimeSpan.FromMinutes(1);

        int sent = 0;
        for (TimeSpan at = TimeSpan.Zero; at < watched; at += step)
        {
            if (desk.Rings(tab)) sent++;
            desk.Wait(step);
        }

        Assert.Equal((int)(watched / NotificationGate.Pause), sent);
    }

    [Fact]
    public void EachTab_HasItsOwnPause()
    {
        var desk = new Desk();
        object first = new();
        object second = new();

        Assert.True(desk.Rings(first));
        Assert.True(desk.Rings(second));
        Assert.False(desk.Rings(first));
        Assert.False(desk.Rings(second));

        desk.Wait(NotificationGate.Pause - Moment);
        object third = new();
        Assert.True(desk.Rings(third));

        // The first two are due again, and the third has only just had its own.
        desk.Wait(Moment);
        Assert.True(desk.Rings(first));
        Assert.True(desk.Rings(second));
        Assert.False(desk.Rings(third));
    }

    [Fact]
    public void WhatWasNotSent_DoesNotStartAPause()
    {
        var desk = new Desk();
        object tab = new();

        // Seen in the window, and kept back by the setting: neither was a notification, so the next one is the first.
        Assert.False(desk.Gate.Allows(tab, windowInFront: true));
        desk.SettingOn = false;
        Assert.False(desk.Rings(tab));
        desk.SettingOn = true;
        Assert.True(desk.Rings(tab));

        // One that was kept back by the pause does not make the pause longer.
        desk.Wait(NotificationGate.Pause - Moment);
        Assert.False(desk.Rings(tab));
        desk.Wait(Moment);
        Assert.True(desk.Rings(tab));
    }

    [Fact]
    public void AClockThatWentBackwards_DoesNotSilenceTheTab()
    {
        var desk = new Desk();
        object tab = new();
        Assert.True(desk.Rings(tab));

        desk.Now -= (long)TimeSpan.FromDays(3).TotalMilliseconds;
        Assert.True(desk.Rings(tab));

        // And the pause counts from there again.
        Assert.False(desk.Rings(tab));
        desk.Wait(NotificationGate.Pause);
        Assert.True(desk.Rings(tab));
    }

    [Fact]
    public void TheSetting_IsOn_ForANewInstall() =>
        Assert.True(new AppSettings().SystemNotifications);

    [Fact]
    public void TheSetting_IsOn_ForASettingsFileFromBeforeItExisted()
    {
        // A file written by an earlier version says nothing about it, and that must not read as "off".
        AppSettings? old = JsonSerializer.Deserialize("""{ "SchemaVersion": 1, "Theme": "Elio", "FontSize": 15, "ConfirmClose": false }""", CoreJsonContext.Default.AppSettings);

        Assert.NotNull(old);
        Assert.False(old.ConfirmClose);
        Assert.True(old.SystemNotifications);
    }

    [Fact]
    public void TheSetting_TurnedOff_IsRememberedInTheSettingsFile()
    {
        string saved = JsonSerializer.Serialize(new AppSettings { SystemNotifications = false }, CoreJsonContext.Default.AppSettings);

        Assert.Contains("\"SystemNotifications\"", saved);
        Assert.False(JsonSerializer.Deserialize(saved, CoreJsonContext.Default.AppSettings)!.SystemNotifications);
        Assert.True(JsonSerializer.Deserialize(JsonSerializer.Serialize(new AppSettings(), CoreJsonContext.Default.AppSettings), CoreJsonContext.Default.AppSettings)!.SystemNotifications);
    }
}
