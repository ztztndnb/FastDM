using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace FastDM.Views;

public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Drawing.Icon _icon;
    private readonly IntPtr _hIcon;
    private bool _disposed;

    public event Action? ShowWindowRequested;
    public event Action? AddDownloadRequested;
    public event Action? ResumeAllRequested;
    public event Action? PauseAllRequested;
    public event Action? OpenSettingsRequested;
    public event Action? CheckUpdateRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        (_icon, _hIcon) = LoadAppIconOrFallback();

        var menu = new WinForms.ContextMenuStrip();

        var showItem = new WinForms.ToolStripMenuItem("显示主窗口")
        {
            Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold)
        };
        showItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        var addItem = new WinForms.ToolStripMenuItem("新建下载...");
        addItem.Click += (_, _) => AddDownloadRequested?.Invoke();

        var resumeAllItem = new WinForms.ToolStripMenuItem("全部继续");
        resumeAllItem.Click += (_, _) => ResumeAllRequested?.Invoke();

        var pauseAllItem = new WinForms.ToolStripMenuItem("全部暂停");
        pauseAllItem.Click += (_, _) => PauseAllRequested?.Invoke();

        var settingsItem = new WinForms.ToolStripMenuItem("设置（代理 / 接管）");
        settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

        var updateItem = new WinForms.ToolStripMenuItem("检查更新");
        updateItem.Click += (_, _) => CheckUpdateRequested?.Invoke();

        var exitItem = new WinForms.ToolStripMenuItem("退出 FastDM");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(showItem);
        menu.Items.Add(addItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(resumeAllItem);
        menu.Items.Add(pauseAllItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(updateItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "FastDM 多线程下载器",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                ShowWindowRequested?.Invoke();
        };
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed) return;
        // WinForms NotifyIcon.Text 限制最大 63 字符
        var safe = text.Length > 63 ? text[..63] : text;
        if (_notifyIcon.Text != safe)
            _notifyIcon.Text = safe;
    }

    public void ShowBalloon(string title, string message, int timeoutMs = 2500)
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(timeoutMs, title, message, WinForms.ToolTipIcon.Info);
    }

    private static (Drawing.Icon Icon, IntPtr Handle) LoadAppIconOrFallback()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return (new Drawing.Icon(stream, 32, 32), IntPtr.Zero);
            }
        }
        catch
        {
            // 回退到代码绘制图标
        }
        return CreateTrayIcon();
    }

    private static (Drawing.Icon Icon, IntPtr Handle) CreateTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(25, 118, 210));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var pen = new Drawing.Pen(Drawing.Color.White, 3.2f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
                LineJoin = Drawing.Drawing2D.LineJoin.Round
            };
            // 向下箭头
            g.DrawLine(pen, 16, 7, 16, 20);
            g.DrawLine(pen, 10, 15, 16, 21);
            g.DrawLine(pen, 22, 15, 16, 21);
            // 底部横线
            g.DrawLine(pen, 9, 24, 23, 24);
        }

        IntPtr hIcon = bmp.GetHicon();
        var icon = (Drawing.Icon)Drawing.Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        return (icon, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _icon.Dispose();
        if (_hIcon != IntPtr.Zero)
            DestroyIcon(_hIcon);
    }
}
