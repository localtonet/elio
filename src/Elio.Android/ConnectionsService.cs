using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Avalonia.Threading;
using Elio.Core;
using Elio.UI;

namespace Elio.Android;

/// <summary>
/// Keeps Elio running while connections are open, also when another app is in front or the screen is off. Android
/// would otherwise end the app soon after it goes out of sight, and every terminal, desktop and file transfer with
/// it. In return it shows a notification for as long as this lasts, which is fair: the user sees that connections
/// are being held open, and can stop that right there.
/// </summary>
/// <remarks>
/// It does nothing itself: the connections belong to the app. It does not keep the processor awake either. A
/// server that sends something wakes the phone to receive it, and holding the processor awake for hours to send
/// keep-alives on time would cost the battery more than a connection that has to be made again now and then.
/// </remarks>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
[Property(
    "android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE",
    Value = "Keeps the SSH, Telnet and remote desktop connections the user has opened from being cut when the user switches to another app. Runs only while such a connection is open, and ends when the last one is closed, or when the user turns it off in Settings or in the notification.")]
public sealed class ConnectionsService : Service
{
    private const string LogTag = "Elio";
    private const string Channel = "connections";
    private const string TurnOff = "sh.elio.app.CONNECTIONS_OFF";
    private const int NotificationId = 4714;

    // The one that runs and shows its notification, and whether one was asked for that has not come so far. Android
    // makes a new one for each start after a stop, and may put the old one away only after the new one was asked for.
    private static ConnectionsService? _running;
    private static bool _asked;

    // The count the notification shows.
    private static int _shown;

    /// <summary>Whether there is anything to keep running for, and the user has not said to leave it.</summary>
    public static bool Wanted => AppServices.Settings.KeepConnectionsInBackground && AppServices.OpenConnections > 0;

    /// <summary>
    /// Starts or stops it to match what is open, and brings the count in its notification up to date. Android lets
    /// an app start it only while the app is in front, which is where a connection is opened from. Called often,
    /// whenever a connection may have opened or ended, so it does nothing when nothing changed.
    /// </summary>
    public static void Follow(Context context)
    {
        if (!Wanted)
        {
            // One that was asked for and has not come yet is let come, and ends itself then: Android ends the whole
            // app when a service like this is stopped before it has shown its notification.
            _running?.StopSelf();
            _running = null;
            return;
        }

        if (_running is not null)
        {
            // The same notification again with the new count. Starting the service once more would do it too, but
            // that is not allowed while another app is in front, which is when a connection may well end.
            if (AppServices.OpenConnections != _shown && context.GetSystemService(NotificationService) is NotificationManager manager)
                manager.Notify(NotificationId, Notice(context));
            return;
        }

        // It looks at what is open when it comes.
        if (_asked) return;

        try
        {
            var intent = new Intent(context, typeof(ConnectionsService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
            _asked = true;
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            // Not in front after all, as when a lost connection comes back while another app is. It is tried
            // again the next time something changes or a window comes up.
            Log.Warn(LogTag, "Android did not let the service for open connections start: " + ex.Message);
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    // With the app's screen swiped away there is no activity left to follow what is open, and this goes on without one.
    public override void OnCreate()
    {
        base.OnCreate();
        AppServices.ConnectionsChanged += LookAgain;
        AppServices.SettingsChanged += LookAgain;
    }

    public override void OnDestroy()
    {
        AppServices.ConnectionsChanged -= LookAgain;
        AppServices.SettingsChanged -= LookAgain;
        if (ReferenceEquals(_running, this)) _running = null;
        base.OnDestroy();
    }

    private void LookAgain() => Dispatcher.UIThread.Post(() =>
    {
        if (ReferenceEquals(_running, this)) Follow(this);
    });

    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        _asked = false;

        // Shown first, whatever the intent says: Android ends an app that asked for a service like this and does not.
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34)) StartForeground(NotificationId, Notice(this), ForegroundService.TypeSpecialUse);
            else StartForeground(NotificationId, Notice(this));
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            // Started again by Android itself after the app was ended, which newer versions do not always allow.
            Log.Warn(LogTag, "Android did not let the service for open connections carry on: " + ex.Message);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        _running = this;
        if (intent?.Action == TurnOff)
        {
            AppServices.Settings.KeepConnectionsInBackground = false;
            AppServices.SaveSettings();
        }

        // Not sticky: started again by Android after the app was ended, there would be no connection left to keep.
        Follow(this);
        return StartCommandResult.NotSticky;
    }

    private static Notification Notice(Context context)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && context.GetSystemService(NotificationService) is NotificationManager manager)
        {
            // Low: it is there to be seen, not to make a sound.
            manager.CreateNotificationChannel(new NotificationChannel(Channel, L.T("Open connections"), NotificationImportance.Low));
        }

        var open = new Intent(context, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop);
        PendingIntent? opened = PendingIntent.GetActivity(context, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        PendingIntent? off = PendingIntent.GetService(context, 0, new Intent(context, typeof(ConnectionsService)).SetAction(TurnOff), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

#pragma warning disable CA1422 // The builder without a channel is the only one there is before Android 8.
        Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26) ? new Notification.Builder(context, Channel) : new Notification.Builder(context);
#pragma warning restore CA1422
        _shown = AppServices.OpenConnections;
        builder.SetSmallIcon(Resource.Drawable.ic_notification);
        builder.SetContentTitle(L.T("Connections open in Elio: {0}", _shown));
        builder.SetContentText(L.T("Elio keeps running for them. Tap to open it."));
        builder.SetContentIntent(opened);
        builder.SetOngoing(true);

        // The same notification again when the count changes, without it announcing itself each time.
        builder.SetOnlyAlertOnce(true);
        builder.AddAction(new Notification.Action.Builder(null, L.T("Turn off"), off).Build());
        return builder.Build();
    }
}
