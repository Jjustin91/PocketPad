using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace OsuTouchpad.Settings.Services;

/// <summary>
/// Manages the Windows system tray icon and context menu for PocketPad.
/// </summary>
internal sealed class TrayIconManager : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _pauseItem;
    private Drawing.Icon? _ownedIcon;
    private bool _balloonShown;
    private bool _disposed;

    public TrayIconManager(
        Action onOpenRequested,
        Action onTogglePauseRequested,
        Action onExitRequested)
    {
        _ownedIcon = LoadEmbeddedIcon();

        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Open PocketPad");
        openItem.Click += (_, _) => onOpenRequested();

        _pauseItem = new Forms.ToolStripMenuItem("Pause Cursor");
        _pauseItem.Click += (_, _) => onTogglePauseRequested();

        var exitItem = new Forms.ToolStripMenuItem("Exit PocketPad");
        exitItem.Click += (_, _) => onExitRequested();

        menu.Items.Add(openItem);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _ownedIcon ?? Drawing.SystemIcons.Application,
            Text = "PocketPad — Waiting for phone",
            Visible = true,
            ContextMenuStrip = menu,
        };

        _notifyIcon.DoubleClick += (_, _) => onOpenRequested();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                onOpenRequested();
            }
        };
    }

    public void UpdateStatus(string tooltip, bool isPaused)
    {
        if (_disposed)
        {
            return;
        }

        // NotifyIcon.Text has a 63-character limit in Windows Forms.
        _notifyIcon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
        _pauseItem.Text = isPaused ? "Resume Cursor" : "Pause Cursor";
    }

    public void ShowMinimizedTipOnce()
    {
        if (_disposed || _balloonShown)
        {
            return;
        }

        _balloonShown = true;
        _notifyIcon.ShowBalloonTip(
            2500,
            "PocketPad is still running",
            "Touch receiver stays active in the system tray. Right-click the tray icon to exit.",
            Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }

    private static Drawing.Icon? LoadEmbeddedIcon()
    {
        try
        {
            Uri uri = new("pack://application:,,,/Assets/pocketpad.ico", UriKind.Absolute);
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Drawing.Icon(stream);
            }
        }
        catch
        {
            // Fall back to default system icon if resource fails to load.
        }

        return null;
    }
}
