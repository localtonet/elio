using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Elio.Core;
using Elio.UI;

namespace Elio.Android;

/// <summary>
/// Keeps Elio running while AI tools or web browsers may reach it from elsewhere, also when another app is in front or the screen is off.
/// Android would otherwise stop it soon after it goes out of sight. In return it shows a notification for as long as this
/// lasts, which is fair: the user sees that the phone can be reached, and can turn it off right there.
/// </summary>
/// <remarks>
/// It does nothing itself. The connection belongs to the app (<see cref="McpRelayHost"/>, <see cref="McpHttpHost"/> and <c>WebHosting</c>),
/// which starts it whenever the app's process starts, with or without a window.
/// </remarks>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeSpecialUse)]
[Property(
    "android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE",
    Value = "Keeps the connection open over which an AI tool the user has chosen reaches the servers the user has allowed, or over which the user's own web browser uses the app. Runs only after the user turns this on in Settings, and ends when it is turned off there or in the notification.")]
public sealed class AiToolsService : Service
{
    private const string LogTag = "Elio";
    private const string Channel = "ai-tools";
    private const string TurnOff = "sh.elio.app.AI_TOOLS_OFF";
    private const int NotificationId = 4712;

    // Longer than any one call may take, so that a call that goes wrong cannot keep the phone awake for good.
    private const long LongestCallMs = 12 * 60 * 1000;

    private static bool ForAiTools => AppServices.Settings.McpRelayEnabled || AppServices.Settings.McpHttpEnabled;

    /// <summary>Whether it should run, which is when something outside may reach Elio.</summary>
    public static bool Wanted => ForAiTools || AppServices.Settings.WebEnabled;

    /// <summary>
    /// Starts or stops it to match Settings. Android lets an app start it only while the app is in front, so this is
    /// called when a window comes up and when Settings is saved.
    /// </summary>
    public static void Follow(Context context)
    {
        var intent = new Intent(context, typeof(AiToolsService));
        if (!Wanted)
        {
            context.StopService(intent);
            return;
        }

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            // Not in front after all. It is tried again the next time a window comes up.
            Log.Warn(LogTag, "Android did not let the service for AI tools start: " + ex.Message);
        }
    }

    /// <summary>Keeps the processor running, with the screen off if it is, until what this returns is disposed of.</summary>
    public static IDisposable KeepAwake()
    {
        var power = (PowerManager?)global::Android.App.Application.Context.GetSystemService(PowerService);
        PowerManager.WakeLock? held = power?.NewWakeLock(WakeLockFlags.Partial, "elio:ai-tools");
        held?.Acquire(LongestCallMs);
        return new Awake(held);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        // Shown first, whatever the intent says: Android ends an app that asked for a service like this and does not.
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34)) StartForeground(NotificationId, Notice(), ForegroundService.TypeSpecialUse);
            else StartForeground(NotificationId, Notice());
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            // Started again by Android itself after the app was ended, which newer versions do not always allow.
            Log.Warn(LogTag, "Android did not let the service for AI tools carry on: " + ex.Message);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        if (intent?.Action == TurnOff)
        {
            AppServices.Settings.McpRelayEnabled = false;
            AppServices.Settings.McpHttpEnabled = false;
            AppServices.Settings.WebEnabled = false;
            AppServices.SaveSettings();
        }

        if (Wanted) return StartCommandResult.Sticky;

        StopSelf();
        return StartCommandResult.NotSticky;
    }

    private Notification Notice()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && GetSystemService(NotificationService) is NotificationManager manager)
        {
            // Low: it is there to be seen, not to make a sound.
            manager.CreateNotificationChannel(new NotificationChannel(Channel, ForAiTools ? L.T("AI tools") : "Elio", NotificationImportance.Low));
        }

        var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop);
        PendingIntent? opened = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        PendingIntent? off = PendingIntent.GetService(this, 0, new Intent(this, typeof(AiToolsService)).SetAction(TurnOff), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

#pragma warning disable CA1422 // The builder without a channel is the only one there is before Android 8.
        Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26) ? new Notification.Builder(this, Channel) : new Notification.Builder(this);
#pragma warning restore CA1422
        builder.SetSmallIcon(Resource.Drawable.ic_notification);
        builder.SetContentTitle(ForAiTools ? L.T("AI tools can reach Elio") : "Elio");
        builder.SetContentText(ForAiTools ? L.T("Elio keeps running for them. Tap to open it.") : L.T("Web browsers can use Elio. Tap to open it."));
        builder.SetContentIntent(opened);
        builder.SetOngoing(true);
        builder.AddAction(new Notification.Action.Builder(null, L.T("Turn off"), off).Build());
        return builder.Build();
    }

    private sealed class Awake(PowerManager.WakeLock? held) : IDisposable
    {
        public void Dispose()
        {
            // It may have run out by itself already, and letting go of it twice is an error.
            if (held?.IsHeld == true) held.Release();
            held?.Dispose();
        }
    }
}
