using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Elio.UI;

namespace Elio.Android;

// One window for the whole app, so that a link opened while Elio is running comes to it and does not start a second one.
[Activity(
    Label = "Elio",
    Icon = "@mipmap/icon",
    Theme = "@style/Theme.AppCompat.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation)]

// The link in the QR code a device that already syncs shows: elio://sync/..., as the phone's own camera hands it over.
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "elio",
    DataHost = "sync")]

// elio://connect/<server> and elio://workspace/<name>, and ssh:// links clicked in a browser or a chat. Elio asks before it follows one.
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["elio"],
    DataHosts = ["connect", "workspace"])]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "ssh")]
public class MainActivity : AvaloniaMainActivity
{
    private const int ScanRequest = 4711;
    private const int NotificationRequest = 4713;

    // Not each activity's own: the one the camera's screen comes back to may have been made anew meanwhile, and who
    // waits for the code is the view, which goes on.
    private static TaskCompletionSource<string?>? _scan;
    private static bool _askedForNotifications;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Current = this;
        AppServices.ScanQrCode = ScanAsync;
        AppServices.LeaveApp = () => MoveTaskToBack(true);
        AppServices.KeepGesturesOut = KeepGesturesOut;
        AppServices.SettingsChanged += KeepOutOfPictures;
        KeepOutOfPictures();
        AppServices.SettingsChanged += FollowAiTools;
        AppServices.SettingsChanged += FollowConnections;
        AppServices.ConnectionsChanged += FollowConnections;

        // One that is made anew still has the link it was first opened with, and that was followed then.
        if (savedInstanceState is null) TakeLink(Intent);
    }

    /// <summary>The app's one window while it exists, for what has to be shown from it: the device's own check.</summary>
    internal static MainActivity? Current { get; private set; }

    protected override void OnDestroy()
    {
        AppServices.SettingsChanged -= KeepOutOfPictures;
        AppServices.SettingsChanged -= FollowAiTools;
        AppServices.SettingsChanged -= FollowConnections;
        AppServices.ConnectionsChanged -= FollowConnections;
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnDestroy();
    }

    // The view Avalonia draws the app in and hears its touches from.
    private AvaloniaView? AppView => FindViewById<ViewGroup>(global::Android.Resource.Id.Content)?.GetChildAt(0) as AvaloniaView;

    // The swipe back from the edges of the screen came with Android 10, and so did the way to ask for a part without it.
    private void KeepGesturesOut(IReadOnlyCollection<PixelRect> parts)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29) && AppView is { } view)
            view.SystemGestureExclusionRects = [.. parts.Select(part => new global::Android.Graphics.Rect(part.X, part.Y, part.Right, part.Bottom))];
    }

    // The fingers Avalonia was told are on the screen, by the numbers Android gives them.
    private readonly HashSet<int> _fingers = [];

    // Avalonia (12.1) counts a finger as down until it hears of its end, and Android does not tell of each. A touch that it takes
    // away, for a gesture of its own or because the screen turns, ends once for all the fingers, which Avalonia takes for the first
    // of them only. And an app that has left the screen hears of the last finger to go, not of those before it. One that is left
    // behind stays down for good, and takes the later ones that get its number to wherever it was. So those that Avalonia would
    // miss end here.
    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e is { ActionMasked: not MotionEventActions.Move } && AppView is { } view)
        {
            int finger = e.GetPointerId(e.ActionIndex);
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    EndFingers(view, e);
                    goto case MotionEventActions.PointerDown;
                case MotionEventActions.PointerDown:
                    if (e.GetToolType(e.ActionIndex) == MotionEventToolType.Finger) _fingers.Add(finger);
                    break;
                case MotionEventActions.PointerUp:
                    _fingers.Remove(finger);
                    break;
                case MotionEventActions.Up or MotionEventActions.Cancel:
                    _fingers.Remove(finger);
                    EndFingers(view, e);
                    break;
            }
        }

        return base.DispatchTouchEvent(e);
    }

    // Each as a touch of its own that is taken away.
    private void EndFingers(AvaloniaView view, MotionEvent e)
    {
        foreach (int finger in _fingers)
        {
            using var who = new MotionEvent.PointerProperties { Id = finger, ToolType = MotionEventToolType.Finger };
            using var where = new MotionEvent.PointerCoords { X = e.GetX(), Y = e.GetY() };
            using MotionEvent? end = MotionEvent.Obtain(
                e.DownTime, e.EventTime, MotionEventActions.Cancel, 1, [who], [where], e.MetaState, 0, 1, 1, e.DeviceId, 0, e.Source, 0);
            view.DispatchTouchEvent(end);
            end?.Recycle();
        }

        _fingers.Clear();
    }

    // Leaving and coming back are what the app lock counts its time by.
    protected override void OnPause()
    {
        base.OnPause();
        AppServices.AppWentToBackground();
    }

    protected override void OnResume()
    {
        base.OnResume();
        AppServices.AppCameToForeground();
        FollowAiTools();
        FollowConnections();
    }

    // Keeps Elio running out of sight while AI tools may reach it from elsewhere, and only then.
    private void FollowAiTools() => RunOnUiThread(() =>
    {
        if (AppServices.Settings.McpRelayEnabled || AppServices.Settings.McpHttpEnabled) AskToShowNotifications();
        AiToolsService.Follow(this);
    });

    // Keeps Elio running out of sight while connections are open, and only then. Called whenever one may have
    // opened or ended, and when a window comes up, which is the one time Android lets the service start.
    private void FollowConnections() => RunOnUiThread(() =>
    {
        if (ConnectionsService.Wanted) AskToShowNotifications();
        ConnectionsService.Follow(this);
    });

    // The services run without this too, but then nothing shows that they do. Android asks twice at most, and after
    // that it answers no by itself.
    private void AskToShowNotifications()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || _askedForNotifications) return;
        if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted) return;

        _askedForNotifications = true;
        RequestPermissions([global::Android.Manifest.Permission.PostNotifications], NotificationRequest);
    }

    // With the app lock on, Android is told to keep Elio out of screenshots and to show it blank in the list of
    // open apps, where a terminal would otherwise be readable by anyone who picks the phone up. Off again with the lock.
    private void KeepOutOfPictures() => RunOnUiThread(() =>
    {
        if (AppServices.Settings.LockApp) Window?.AddFlags(WindowManagerFlags.Secure);
        else Window?.ClearFlags(WindowManagerFlags.Secure);
    });

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        TakeLink(intent);
    }

    private static void TakeLink(Intent? intent)
    {
        if (intent?.Action == Intent.ActionView && intent.DataString is { Length: > 0 } link) AppServices.OpenLink(link);
    }

    /// <summary>Opens the camera on a screen of its own and waits for a QR code. Null if the user came back without one.</summary>
    private Task<string?> ScanAsync()
    {
        _scan?.TrySetResult(null);
        _scan = new TaskCompletionSource<string?>();
        StartActivityForResult(new Intent(this, typeof(ScanActivity)), ScanRequest);
        return _scan.Task;
    }

    protected override void OnActivityResult(int requestCode, [GeneratedEnum] Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == DeviceCheck.CredentialRequest) DeviceCheck.CredentialAnswered(resultCode == Result.Ok);
        if (requestCode != ScanRequest) return;

        _scan?.TrySetResult(resultCode == Result.Ok ? data?.GetStringExtra(ScanActivity.ResultText) : null);
        _scan = null;
    }
}
