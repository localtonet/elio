using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using Elio.UI;

namespace Elio.Desktop;

/// <summary>
/// Shows a notification of Windows, the kind that slides in at the corner of the screen under the program's name
/// and icon.
/// </summary>
/// <remarks>
/// Windows shows one for a program that has an icon in the notification area and gives that icon something to say.
/// Elio has no icon there unless a summon key is set, and that one is Avalonia's, which cannot be given anything to
/// say. So an icon is added for the notification and taken away again: when the notification has had its time on
/// the screen, when the user clicks it or comes back to the window, and when the window closes. A notification that
/// has left the screen is therefore not kept in the notification center, which would take an icon that stays.
/// Windows does not count the time nobody is at the computer towards a notification's time on the screen, and
/// keeps it there for them. That time is not counted here either, so the icon, and what it has to say, is still
/// there when they are back. All of it is done on the thread the windows live on.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsNotifications
{
    // What the shell is asked to do with an icon: NIM_ADD, NIM_MODIFY and NIM_DELETE.
    private const uint Add = 0x0;
    private const uint Modify = 0x1;
    private const uint Delete = 0x2;

    // Which parts of the structure are filled in: NIF_MESSAGE, NIF_ICON, NIF_TIP and NIF_INFO.
    private const uint HasMessage = 0x1;
    private const uint HasIcon = 0x2;
    private const uint HasTip = 0x4;
    private const uint HasInfo = 0x10;

    // How the notification looks: NIIF_USER with NIIF_LARGE_ICON shows the icon handed over with it. With
    // NIIF_RESPECT_QUIET_TIME nothing is shown during the first hour of someone's first day at a new computer.
    private const uint OwnIcon = 0x4;
    private const uint LargeIcon = 0x20;
    private const uint RespectQuietTime = 0x80;

    // The message the shell sends the window about the icon, in the range Windows leaves to programs (WM_APP and
    // up), and the number the icon is told apart by. Avalonia's own icon has a hidden window of its own for this.
    private const uint IconMessage = 0x8000 + 0x454;
    private const uint IconId = 0x454E;

    // What the shell says happened: the notification was clicked (NIN_BALLOONUSERCLICK), or the icon was (WM_LBUTTONUP).
    private const nint NotificationClicked = 0x405;
    private const nint IconClicked = 0x202;

    // WM_GETICON with ICON_BIG and ICON_SMALL2, and the icon Windows has for a program without one (IDI_APPLICATION).
    private const uint GetIcon = 0x7F;
    private const nint BigIcon = 1;
    private const nint SmallIcon = 2;
    private const nint StockIcon = 32512;

    // SPI_GETMESSAGEDURATION: for how many seconds the user wants a notification kept on the screen.
    private const uint GetMessageDuration = 0x2016;

    // A notification waits its turn behind the ones of other programs, and is given this long on top of its own time.
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(10);

    // Without a key or the mouse for this long, nobody is taken to be looking at the screen.
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(30);

    // How often the time a notification has left is looked at.
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    private const int TipLength = 128;
    private const int InfoLength = 256;
    private const int TitleLength = 64;

    // The shell reads the structure below by the layout Windows gives it: 976 bytes for a 64-bit program, 956 for a
    // 32-bit one. Should it ever come out differently here, nothing is handed to the shell at all, since a
    // structure of the wrong shape would have it read and write where it must not.
    private static readonly bool LayoutIsRight = sizeof(NotifyIconData) == (nint.Size == 8 ? 976 : 956);

    private static readonly ConditionalWeakTable<Window, Icon> Icons = new();

    /// <summary>What is known of a window's icon in the notification area.</summary>
    private sealed class Icon
    {
        /// <summary>The window's handle, kept for taking the icon away when the window itself no longer says.</summary>
        public nint Window;

        /// <summary>Whether the icon is in the notification area now.</summary>
        public bool Shown;

        /// <summary>What a click on the notification does.</summary>
        public Action? Clicked;

        /// <summary>The wait that takes the icon away once the notification has had its time.</summary>
        public IDisposable? Removal;
    }

    /// <summary>
    /// Shows the notification for a window. A click on it calls what the notification says to do. Where the
    /// notification area is not there to show it, as while Windows is starting its desktop again, nothing happens.
    /// </summary>
    public static void Show(Window window, SystemNotification notification)
    {
        if (!LayoutIsRight || window.TryGetPlatformHandle()?.Handle is not nint handle || handle == 0) return;

        Icon icon = Icons.GetValue(window, Attach);
        if (!icon.Shown)
        {
            NotifyIconData added = Describe(handle);
            added.Flags = HasMessage | HasIcon | HasTip;
            added.CallbackMessage = IconMessage;
            added.Icon = IconOf(handle, SmallIcon);
            NotificationText.Fill(new Span<char>(added.Tip, TipLength), "Elio");

            // An icon that could not be taken away earlier, because the shell did not answer then, is still there
            // and cannot be added twice. It is taken up again as it is.
            if (!ShellNotifyIcon(Add, &added) && !ShellNotifyIcon(Modify, &added)) return;

            icon.Window = handle;
            icon.Shown = true;
        }

        // The texts are already cleaned and cut to length. They are put into fields of a fixed size here, and the
        // copying stops where a field ends whatever it is given.
        NotifyIconData said = Describe(handle);
        said.Flags = HasInfo;
        NotificationText.Fill(new Span<char>(said.Info, InfoLength), notification.Text);
        NotificationText.Fill(new Span<char>(said.InfoTitle, TitleLength), notification.Title);
        said.BalloonIcon = IconOf(handle, BigIcon);
        said.InfoFlags = OwnIcon | LargeIcon | RespectQuietTime;
        if (!ShellNotifyIcon(Modify, &said))
        {
            Remove(icon);
            return;
        }

        icon.Clicked = notification.Clicked;
        icon.Removal?.Dispose();

        // Only time with someone at the computer is taken off. Taking the icon away while they are out would take
        // the notification Windows is keeping on the screen for them with it.
        TimeSpan left = TimeOnScreen() + Margin;
        icon.Removal = DispatcherTimer.Run(
            () =>
            {
                if (UserIsAway()) return true;

                left -= Step;
                if (left > TimeSpan.Zero) return true;

                Remove(icon);
                return false;
            },
            Step);
    }

    // Done once for a window: from then on it hears what happens to its icon, and takes the icon along when it goes.
    private static Icon Attach(Window window)
    {
        var icon = new Icon();
        Win32Properties.AddWndProcHookCallback(window, (nint _, uint message, nint wParam, nint lParam, ref bool handled) =>
        {
            if (message != IconMessage || wParam != IconId) return 0;

            handled = true;
            if (lParam is NotificationClicked or IconClicked)
            {
                // Taken away first: bringing the window forward is what the user asked for, and the icon has done its work.
                Action? clicked = icon.Clicked;
                Remove(icon);
                clicked?.Invoke();
            }

            return 0;
        });

        // Someone who is back at the window has seen what the notification was about.
        window.Activated += (_, _) => Remove(icon);
        window.Closed += (_, _) => Remove(icon);
        return icon;
    }

    // Takes the icon out of the notification area, and whatever it is still showing with it.
    private static void Remove(Icon icon)
    {
        icon.Removal?.Dispose();
        icon.Removal = null;
        icon.Clicked = null;
        if (!icon.Shown) return;

        icon.Shown = false;
        NotifyIconData gone = Describe(icon.Window);
        ShellNotifyIcon(Delete, &gone);
    }

    private static NotifyIconData Describe(nint window)
    {
        NotifyIconData data = default;
        data.Size = (uint)sizeof(NotifyIconData);
        data.Window = window;
        data.Id = IconId;
        return data;
    }

    // The icon the window was given, which is Elio's. It stays the window's own: the shell makes itself a copy.
    private static nint IconOf(nint window, nint size)
    {
        nint icon = SendMessage(window, GetIcon, size, 0);
        return icon != 0 ? icon : LoadIcon(0, StockIcon);
    }

    // As long as the user has asked notifications to stay, which is five seconds unless they chose otherwise.
    private static TimeSpan TimeOnScreen()
    {
        uint seconds = 0;
        if (!SystemParametersInfo(GetMessageDuration, 0, &seconds, 0)) seconds = 5;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 5u, 300u));
    }

    // Whether it has been a while since a key or the mouse was last used. When Windows will not say, someone is
    // taken to be there, and the icon goes when its time is up.
    private static bool UserIsAway()
    {
        LastInput last = default;
        last.Size = (uint)sizeof(LastInput);
        return GetLastInputInfo(&last) && unchecked((uint)Environment.TickCount - last.Time) >= Away.TotalMilliseconds;
    }

    /// <summary>LASTINPUTINFO: when the keyboard or the mouse was last used, on the clock that counts from the start of Windows.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    /// <summary>NOTIFYICONDATAW, field for field as Windows lays it out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[TipLength];
        public uint State;
        public uint StateMask;
        public fixed char Info[InfoLength];
        public uint TimeoutOrVersion;
        public fixed char InfoTitle[TitleLength];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [LibraryImport("shell32", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellNotifyIcon(uint message, NotifyIconData* data);

    [LibraryImport("user32", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32", EntryPoint = "LoadIconW")]
    private static partial nint LoadIcon(nint instance, nint name);

    [LibraryImport("user32", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, uint* value, uint update);

    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(LastInput* info);
}
