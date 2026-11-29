using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.UI.ViewManagement;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        bool first;
        using (var instance = new Mutex(true, @"Local\MonitorVolume", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            using (var context = new VolumeDisplay()) Application.Run(context);
        }
    }
}

internal sealed class VolumeDisplay : ApplicationContext
{
    private const int HoldMilliseconds = 1500;
    private const int MouseHoldMilliseconds = 3000;
    private Guid volumeChangeContext = Guid.NewGuid();
    private PointF panelPosition = new PointF(0.01f, 0.015f);
    private VolumeBar dragBar;
    private bool draggingSlider;
    private Point dragOrigin;
    private PointF dragStartPosition;
    private int lastRequestedLevel;
    private readonly DeviceEnumerator devices = (DeviceEnumerator)new AudioDevices();
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 60 };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<string, VolumeBar> bars = new Dictionary<string, VolumeBar>();
    private readonly Icon trayIcon = VolumeBar.CreateTrayIcon();
    private readonly ContextMenuStrip menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
    private readonly ToolStripMenuItem startupItem = new ToolStripMenuItem("Start with Windows");
    private readonly ToolStripMenuItem hideWindowsItem = new ToolStripMenuItem("Hide Windows Volume Indicator");
    private readonly VolumeKeyOverride volumeKeys;
    private readonly NotifyIcon tray;
    private bool disposed;
    private EndpointVolume endpoint;
    private VolumeCallback callback;
    private string endpointId;
    private long nextDeviceCheck;
    private long hideAt;
    private long lastFrame;
    private long levelChangedAt;
    private int deviceState = -1;
    private int level;
    private bool muted;
    private float visibility;
    private float displayedLevel;
    private float startLevel;
    private VolumeColors colors = VolumeColors.Read();

    internal VolumeDisplay()
    {
        SyncScreens();
        menu.Items.Add("Show Volume", null, (sender, e) => Preview());
        startupItem.Click += (sender, e) => ToggleStartup();
        menu.Items.Add(startupItem);
        hideWindowsItem.Click += (sender, e) => ToggleWindowsIndicator();
        menu.Items.Add(hideWindowsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (sender, e) => ExitThread());
        menu.Opening += (sender, e) => UpdateTrayMenu();
        tray = new NotifyIcon
        {
            Icon = trayIcon,
            Text = "Monitor Volume",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseClick += (sender, e) => { if (e.Button == MouseButtons.Left) Preview(); };
        volumeKeys = new VolumeKeyOverride(HandleVolumeKey);
        try
        {
            if (VolumeKeyOverride.ReadPreference()) volumeKeys.Enable();
        }
        catch (Exception error)
        {
            if (!IsVolumeKeyError(error)) throw;
            ReportVolumeKeyError(error);
        }
        timer.Tick += Tick;
        timer.Start();
    }

    private void UpdateTrayMenu()
    {
        hideWindowsItem.Checked = volumeKeys.Enabled;
        var palette = VolumeColors.Read();
        if (SystemInformation.HighContrast)
        {
            menu.ForeColor = SystemColors.MenuText;
            menu.RenderMode = ToolStripRenderMode.System;
        }
        else
        {
            menu.ForeColor = palette.Text;
            menu.Renderer = new TrayMenuRenderer(palette);
        }

        try
        {
            startupItem.Checked = StartupShortcut.IsEnabled();
            startupItem.Enabled = true;
        }
        catch (Exception error)
        {
            if (!StartupShortcut.IsAccessError(error)) throw;
            startupItem.Checked = false;
            startupItem.Enabled = false;
            startupItem.ToolTipText = error.Message;
        }
    }

    private void ToggleStartup()
    {
        try
        {
            StartupShortcut.SetEnabled(!StartupShortcut.IsEnabled());
            startupItem.Checked = StartupShortcut.IsEnabled();
        }
        catch (Exception error)
        {
            if (!StartupShortcut.IsAccessError(error)) throw;
            tray.ShowBalloonTip(4000, "Monitor Volume", "Could not change startup. " + error.Message, ToolTipIcon.Error);
        }
    }

    private void ToggleWindowsIndicator()
    {
        bool enable = !volumeKeys.Enabled;
        try
        {
            if (enable)
            {
                volumeKeys.Enable();
                try { VolumeKeyOverride.WritePreference(true); }
                catch
                {
                    volumeKeys.Disable();
                    throw;
                }
            }
            else
            {
                VolumeKeyOverride.WritePreference(false);
                volumeKeys.Disable();
            }
        }
        catch (Exception error)
        {
            if (!IsVolumeKeyError(error)) throw;
            ReportVolumeKeyError(error);
        }

        hideWindowsItem.Checked = volumeKeys.Enabled;
    }

    private static bool IsVolumeKeyError(Exception error)
    {
        return error is Win32Exception || StartupShortcut.IsAccessError(error);
    }

    private void ReportVolumeKeyError(Exception error)
    {
        tray.ShowBalloonTip(4000, "Monitor Volume", "Could not change Windows indicator. " + error.Message, ToolTipIcon.Error);
    }

    private void HandleVolumeKey(Keys key)
    {
        BindDefaultDevice();
        if (endpoint == null) return;

        try
        {
            bool isMuted;
            endpoint.GetMute(out isMuted);
            if (key == Keys.VolumeMute)
            {
                endpoint.SetMute(!isMuted, ref volumeChangeContext);
                return;
            }

            float currentLevel;
            endpoint.GetMasterVolumeLevelScalar(out currentLevel);
            float step = key == Keys.VolumeUp ? 0.02f : -0.02f;
            float nextLevel = Math.Max(0f, Math.Min(1f, currentLevel + step));
            if (nextLevel != currentLevel)
                endpoint.SetMasterVolumeLevelScalar(nextLevel, ref volumeChangeContext);

            if (isMuted)
                endpoint.SetMute(false, ref volumeChangeContext);
            else if (nextLevel == currentLevel)
                Preview();
        }
        catch (COMException)
        {
            Unbind();
            nextDeviceCheck = 0;
        }
    }

    private void Preview()
    {
        if (deviceState >= 0) ShowState(deviceState, clock.ElapsedMilliseconds);
    }

    private void Tick(object sender, EventArgs e)
    {
        long now = clock.ElapsedMilliseconds;
        if (now >= nextDeviceCheck)
        {
            nextDeviceCheck = now + 1000;
            BindDefaultDevice();
            if (hideAt != 0)
            {
                colors = VolumeColors.Read();
                SyncScreens();
            }
        }

        int state = callback == null ? -1 : callback.TakeLatest();
        if (state >= 0 && state != deviceState)
        {
            ShowState(state, now);
            deviceState = state;
        }

        if (hideAt == 0) return;

        bool entering = dragBar != null || now < hideAt;
        long elapsed = now - lastFrame;
        lastFrame = now;
        visibility = entering ? Math.Min(1f, visibility + elapsed / 210f)
                              : Math.Max(0f, visibility - elapsed / 220f);
        displayedLevel = startLevel + (level - startLevel) * Ease(Math.Min(1f, (now - levelChangedAt) / 230f));

        if (!entering && visibility == 0)
        {
            foreach (var bar in bars.Values) bar.Hide();
            hideAt = 0;
            timer.Interval = 60;
            return;
        }

        float position = visibility * visibility * (3 - 2 * visibility);
        foreach (var bar in bars.Values) bar.Present(position, displayedLevel, level, muted, colors);
    }

    private void ShowState(int state, long now)
    {
        if (hideAt == 0)
        {
            colors = VolumeColors.Read();
            SyncScreens();
            displayedLevel = deviceState < 0 ? state & 127 : deviceState & 127;
            lastFrame = now - 15;
            timer.Interval = 15;
        }

        int nextLevel = state & 127;
        if (hideAt == 0 || level != nextLevel)
        {
            startLevel = displayedLevel;
            levelChangedAt = now;
            level = nextLevel;
        }

        muted = (state & 128) != 0;
        hideAt = Math.Max(hideAt, now + HoldMilliseconds);
    }

    private static float Ease(float progress)
    {
        float remaining = 1 - progress;
        return 1 - remaining * remaining * remaining;
    }

    private void SyncScreens()
    {
        var current = new HashSet<string>();
        foreach (var screen in Screen.AllScreens)
        {
            current.Add(screen.DeviceName);
            VolumeBar bar;
            if (!bars.TryGetValue(screen.DeviceName, out bar))
            {
                bar = new VolumeBar(this);
                bars.Add(screen.DeviceName, bar);
            }
            bar.Place(screen);
        }

        foreach (var name in new List<string>(bars.Keys))
        {
            if (current.Contains(name)) continue;
            bars[name].Dispose();
            bars.Remove(name);
        }

        MovePanels(panelPosition);
    }

    private void MovePanels(PointF position)
    {
        panelPosition = new PointF(Math.Max(0f, Math.Min(1f, position.X)),
                                   Math.Max(0f, Math.Min(1f, position.Y)));
        foreach (var bar in bars.Values) bar.SetPosition(panelPosition);
    }

    internal void ExtendHold()
    {
        if (hideAt != 0) hideAt = Math.Max(hideAt, clock.ElapsedMilliseconds + MouseHoldMilliseconds);
    }

    internal void BeginDrag(VolumeBar bar, Point screenPoint, PointF localPoint)
    {
        ExtendHold();
        dragBar = bar;
        draggingSlider = VolumeBar.HitsTrack(localPoint);
        dragOrigin = screenPoint;
        dragStartPosition = panelPosition;
        lastRequestedLevel = -1;
        ContinueDrag(bar, screenPoint, localPoint);
    }

    internal void ContinueDrag(VolumeBar bar, Point screenPoint, PointF localPoint)
    {
        if (dragBar != bar) return;

        if (draggingSlider)
        {
            int requested = VolumeBar.LevelAt(localPoint.X);
            if (requested == lastRequestedLevel || endpoint == null) return;
            try
            {
                endpoint.SetMasterVolumeLevelScalar(requested / 100f, ref volumeChangeContext);
                lastRequestedLevel = requested;
            }
            catch (COMException)
            {
                Unbind();
                nextDeviceCheck = 0;
            }
        }
        else
        {
            var travel = bar.AvailableTravel;
            float dx = travel.Width == 0 ? 0f : (float)(screenPoint.X - dragOrigin.X) / travel.Width;
            float dy = travel.Height == 0 ? 0f : (float)(screenPoint.Y - dragOrigin.Y) / travel.Height;
            MovePanels(new PointF(dragStartPosition.X + dx, dragStartPosition.Y + dy));
        }
    }

    internal void EndDrag(VolumeBar bar)
    {
        if (dragBar != bar) return;
        dragBar = null;
        ExtendHold();
    }

    private void BindDefaultDevice()
    {
        AudioDevice device = null;
        try
        {
            devices.GetDefaultAudioEndpoint(0, 0, out device);
            string id;
            device.GetId(out id);
            if (id == endpointId) return;

            Unbind();
            Guid iid = typeof(EndpointVolume).GUID;
            object volume;
            device.Activate(ref iid, 23, IntPtr.Zero, out volume);
            endpoint = (EndpointVolume)volume;
            callback = new VolumeCallback();
            endpoint.RegisterControlChangeNotify(callback);
            float current;
            bool isMuted;
            endpoint.GetMasterVolumeLevelScalar(out current);
            endpoint.GetMute(out isMuted);
            deviceState = VolumeCallback.Encode(current, isMuted);
            endpointId = id;
        }
        catch (COMException)
        {
            Unbind();
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
        }
    }

    private void Unbind()
    {
        if (endpoint != null)
        {
            try { endpoint.UnregisterControlChangeNotify(callback); }
            catch (COMException) { }
            Marshal.ReleaseComObject(endpoint);
        }
        endpoint = null;
        callback = null;
        endpointId = null;
        deviceState = -1;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            timer.Dispose();
            volumeKeys.Dispose();
            tray.Dispose();
            menu.Dispose();
            trayIcon.Dispose();
            foreach (var bar in bars.Values) bar.Dispose();
            Unbind();
            Marshal.ReleaseComObject(devices);
        }
        base.Dispose(disposing);
    }
}

internal sealed class VolumeKeyOverride : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x312;
    private const uint ModNoRepeat = 0x4000;
    private const string PreferenceKey = @"Software\MonitorVolume";
    private const string PreferenceName = "HideWindowsVolumeIndicator";
    private static readonly Keys[] VolumeKeys = { Keys.VolumeMute, Keys.VolumeDown, Keys.VolumeUp };
    private readonly Action<Keys> handleVolumeKey;

    internal bool Enabled { get; private set; }

    internal VolumeKeyOverride(Action<Keys> handleVolumeKey)
    {
        this.handleVolumeKey = handleVolumeKey;
    }

    internal void Enable()
    {
        if (Enabled) return;

        CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE
        int registered = 0;
        try
        {
            foreach (var key in VolumeKeys)
            {
                uint modifiers = key == Keys.VolumeMute ? ModNoRepeat : 0;
                if (!RegisterHotKey(Handle, (int)key, modifiers, (uint)key))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                registered++;
            }
            Enabled = true;
        }
        finally
        {
            if (!Enabled)
            {
                for (int i = 0; i < registered; i++) UnregisterHotKey(Handle, (int)VolumeKeys[i]);
                DestroyHandle();
            }
        }
    }

    internal void Disable()
    {
        if (!Enabled) return;

        Enabled = false;
        foreach (var key in VolumeKeys) UnregisterHotKey(Handle, (int)key);
        DestroyHandle();
    }

    internal static bool ReadPreference()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(PreferenceKey))
            return key != null && Equals(key.GetValue(PreferenceName), 1);
    }

    internal static void WritePreference(bool enabled)
    {
        if (enabled)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(PreferenceKey))
                key.SetValue(PreferenceName, 1, RegistryValueKind.DWord);
        }
        else
        {
            using (var key = Registry.CurrentUser.OpenSubKey(PreferenceKey, true))
                if (key != null) key.DeleteValue(PreferenceName, false);
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (Enabled && message.Msg == WmHotkey)
        {
            var key = (Keys)message.WParam.ToInt32();
            if (Array.IndexOf(VolumeKeys, key) >= 0) handleVolumeKey(key);
            return;
        }

        base.WndProc(ref message);
    }

    public void Dispose()
    {
        Disable();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}

internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly Color checkColor;

    internal TrayMenuRenderer(VolumeColors palette) : base(new TrayMenuColors(palette))
    {
        checkColor = palette.Accent;
        RoundedEdges = false;
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var bounds = e.ImageRectangle;
        using (var pen = new Pen(checkColor, Math.Max(1.5f, bounds.Height * 0.13f)))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            var previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(bounds.X + bounds.Width * 0.20f, bounds.Y + bounds.Height * 0.50f),
                new PointF(bounds.X + bounds.Width * 0.42f, bounds.Y + bounds.Height * 0.73f),
                new PointF(bounds.X + bounds.Width * 0.82f, bounds.Y + bounds.Height * 0.28f)
            });
            e.Graphics.SmoothingMode = previous;
        }
    }

    private sealed class TrayMenuColors : ProfessionalColorTable
    {
        private readonly VolumeColors palette;

        internal TrayMenuColors(VolumeColors palette)
        {
            this.palette = palette;
            UseSystemColors = false;
        }

        public override Color ToolStripDropDownBackground { get { return palette.Panel; } }
        public override Color ImageMarginGradientBegin { get { return palette.Panel; } }
        public override Color ImageMarginGradientMiddle { get { return palette.Panel; } }
        public override Color ImageMarginGradientEnd { get { return palette.Panel; } }
        public override Color MenuBorder { get { return palette.MenuBorder; } }
        public override Color MenuItemSelected { get { return palette.Track; } }
        public override Color MenuItemBorder { get { return palette.MenuBorder; } }
        public override Color SeparatorDark { get { return palette.MenuBorder; } }
        public override Color SeparatorLight { get { return palette.Panel; } }
    }
}

internal static class StartupShortcut
{
    private const string Name = "Volume on all monitors.lnk";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    private static string Location
    {
        get
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrEmpty(folder)) throw new IOException("The current user's Startup folder is unavailable.");
            return Path.Combine(folder, Name);
        }
    }

    internal static bool IsEnabled()
    {
        string location = Location;
        if (!CheckExistingLink(location)) return false;
        using (var approval = Registry.CurrentUser.OpenSubKey(ApprovalKey))
            return !IsBlocked(approval);
    }

    internal static void SetEnabled(bool enabled)
    {
        string location = Location;
        bool exists = CheckExistingLink(location);
        if (!enabled)
        {
            if (exists) File.Delete(location);
            return;
        }

        if (!exists)
        {
            string folder = Path.GetDirectoryName(location);
            string pending = Path.Combine(Path.GetDirectoryName(folder), Guid.NewGuid().ToString("N") + ".lnk");
            try
            {
                AccessLink(pending, true);
                File.Move(pending, location);
            }
            finally
            {
                File.Delete(pending);
            }
        }

        // Explorer can keep a per-link disabled flag even after the link was removed.
        using (var approval = Registry.CurrentUser.OpenSubKey(ApprovalKey, true))
            if (IsBlocked(approval)) approval.DeleteValue(Name, false);
    }

    private static bool IsBlocked(RegistryKey approval)
    {
        byte[] state = approval == null ? null : approval.GetValue(Name) as byte[];
        return state != null && state.Length != 0 && (state[0] == 3 || state[0] == 7);
    }

    private static bool CheckExistingLink(string location)
    {
        if (!File.Exists(location)) return false;
        if (!string.Equals(AccessLink(location, false), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The existing Startup shortcut points to a different program.");
        return true;
    }

    private static string AccessLink(string path, bool write)
    {
        object shell = null;
        object shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            shortcut = ((dynamic)shell).CreateShortcut(path);
            var link = (dynamic)shortcut;
            if (!write) return (string)link.TargetPath;

            var executable = Application.ExecutablePath;
            link.TargetPath = executable;
            link.WorkingDirectory = Path.GetDirectoryName(executable);
            link.Save();
            return executable;
        }
        finally
        {
            if (shortcut != null) Marshal.ReleaseComObject(shortcut);
            if (shell != null) Marshal.ReleaseComObject(shell);
        }
    }

    internal static bool IsAccessError(Exception error)
    {
        return error is IOException || error is UnauthorizedAccessException ||
            error is COMException || error is System.Security.SecurityException;
    }
}

internal struct VolumeColors : IEquatable<VolumeColors>
{
    private static readonly UISettings Settings = new UISettings();
    internal Color Panel, PanelBorder, MenuBorder, Track, Accent, Text;

    internal static VolumeColors Read()
    {
        if (SystemInformation.HighContrast)
        {
            return new VolumeColors
            {
                Panel = SystemColors.Window,
                PanelBorder = SystemColors.WindowText,
                MenuBorder = SystemColors.WindowText,
                Track = Mix(SystemColors.Window, SystemColors.WindowText, 0.45f),
                Text = SystemColors.WindowText,
                Accent = SystemColors.Highlight
            };
        }

        bool light = !Equals(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 1), 0);
        var systemAccent = Settings.GetColorValue(UIColorType.Accent);
        return FromAccent(light, Color.FromArgb(systemAccent.R, systemAccent.G, systemAccent.B));
    }

    internal static VolumeColors FromAccent(bool light, Color accent)
    {
        Color panel = Mix(light ? Color.FromArgb(250, 250, 250) : Color.FromArgb(27, 27, 29), accent, 0.07f);
        Color text = light ? Color.FromArgb(27, 27, 29) : Color.FromArgb(246, 246, 248);
        Color track = Mix(panel, text, light ? 0.17f : 0.22f);
        while (Contrast(accent, track) < 3f) accent = Mix(accent, text, 0.18f);
        return new VolumeColors
        {
            Panel = panel,
            PanelBorder = accent,
            MenuBorder = Mix(panel, text, light ? 0.13f : 0.17f),
            Track = track,
            Text = text,
            Accent = accent
        };
    }

    public bool Equals(VolumeColors other)
    {
        return Panel == other.Panel && PanelBorder == other.PanelBorder && MenuBorder == other.MenuBorder &&
            Track == other.Track && Accent == other.Accent && Text == other.Text;
    }

    private static Color Mix(Color from, Color to, float amount)
    {
        return Color.FromArgb(
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static double Linear(byte channel)
    {
        double value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private static double Luminance(Color color)
    {
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    private static double Contrast(Color a, Color b)
    {
        double first = Luminance(a) + 0.05;
        double second = Luminance(b) + 0.05;
        return Math.Max(first, second) / Math.Min(first, second);
    }
}

internal sealed class VolumeBar : NativeWindow, IDisposable
{
    private const int Width = 236, Height = 48;
    private const int RenderScale = 4;
    private const float TrackLeft = 40, TrackWidth = 146, TrackTop = 20, TrackHeight = 8;
    private const int WmMouseActivate = 0x21, WmSetCursor = 0x20, WmCancelMode = 0x1F;
    private const int WmMouseMove = 0x200, WmLeftDown = 0x201, WmLeftUp = 0x202;
    private const int WmRightDown = 0x204, WmMiddleDown = 0x207, WmCaptureChanged = 0x215;
    private const int MaNoActivate = 3, HtClient = 1, MkLeftButton = 1;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExTopmost = 0x8, WsExToolWindow = 0x80;
    private const int WsExLayered = 0x80000, WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopmost = new IntPtr(-1);
    private const uint SwpNoMove = 0x2, SwpNoSize = 0x1, SwpNoZOrder = 0x4, SwpNoActivate = 0x10;
    private const uint SwpShowWindow = 0x40, SwpHideWindow = 0x80;
    private const uint UlwAlpha = 2;
    private readonly Font font = new Font("Segoe UI Semibold", 14f, FontStyle.Regular, GraphicsUnit.Pixel);
    private readonly StringFormat numberFormat = new StringFormat
    {
        Alignment = StringAlignment.Far,
        LineAlignment = StringAlignment.Center
    };
    private readonly VolumeDisplay owner;
    private Rectangle workArea;
    private Point anchor;
    private Bitmap vectorSurface;
    private bool pointerCaptured;

    internal Size AvailableTravel
    {
        get
        {
            return new Size(Math.Max(0, workArea.Width - size.Width),
                            Math.Max(0, workArea.Height - size.Height));
        }
    }
    private Size size;
    private float scale;
    private IntPtr dc, dib;
    private Bitmap bitmap;
    private bool visible;
    private bool hasFrame;
    private float lastFill, lastPosition = -1;
    private int lastLevel;
    private bool lastMuted;
    private VolumeColors lastColors;

    internal VolumeBar(VolumeDisplay owner)
    {
        this.owner = owner;
        CreateHandle(new CreateParams
        {
            Caption = "Monitor Volume",
            Style = WsPopup,
            ExStyle = WsExTopmost | WsExToolWindow | WsExLayered | WsExNoActivate
        });
    }

    internal void Place(Screen screen)
    {
        Rectangle bounds = screen.Bounds;
        workArea = screen.WorkingArea;
        var monitor = MonitorFromPoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), 2);
        uint x, y;
        float nextScale = GetDpiForMonitor(monitor, 0, out x, out y) == 0 ? x / 96f : 1f;

        if (scale == nextScale) return;

        ReleaseSurface();
        scale = nextScale;
        size = new Size((int)Math.Round(Width * scale), (int)Math.Round(Height * scale));
        dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new Win32Exception();

        var header = new BitmapHeader
        {
            Size = (uint)Marshal.SizeOf(typeof(BitmapHeader)),
            Width = size.Width,
            Height = -size.Height,
            Planes = 1,
            BitCount = 32
        };
        IntPtr bits;
        dib = CreateDIBSection(dc, ref header, 0, out bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || SelectObject(dc, dib) == IntPtr.Zero) throw new Win32Exception();
        bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, bits);
        // Render the vector shapes at higher resolution to smooth thin strokes and fractional fill edges.
        vectorSurface = new Bitmap(size.Width * RenderScale, size.Height * RenderScale, PixelFormat.Format32bppPArgb);
        hasFrame = false;
    }

    internal void SetPosition(PointF position)
    {
        var travel = AvailableTravel;
        var next = new Point(workArea.Left + (int)Math.Round(position.X * travel.Width),
                             workArea.Top + (int)Math.Round(position.Y * travel.Height));
        if (next == anchor) return;
        anchor = next;
        lastPosition = -1;
    }

    internal static bool HitsTrack(PointF point)
    {
        return point.X >= TrackLeft && point.X <= TrackLeft + TrackWidth &&
            point.Y >= TrackTop - 7 && point.Y <= TrackTop + TrackHeight + 7;
    }

    internal static int LevelAt(float x)
    {
        return (int)Math.Round(Math.Max(0, Math.Min(100, 100 * (x - TrackLeft) / TrackWidth)));
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case WmMouseActivate:
                message.Result = new IntPtr(MaNoActivate);
                return;
            case WmSetCursor:
                if ((short)message.LParam.ToInt64() == HtClient)
                {
                    var cursor = Cursor.Position;
                    ScreenToClient(Handle, ref cursor);
                    var shape = HitsTrack(ToLogical(cursor)) ? Cursors.SizeWE : Cursors.SizeAll;
                    SetCursor(shape.Handle);
                    message.Result = new IntPtr(1);
                    return;
                }
                break;
            case WmLeftDown:
                SetCapture(Handle);
                pointerCaptured = GetCapture() == Handle;
                DispatchPointer(message.LParam, true);
                if (!pointerCaptured) owner.EndDrag(this);
                return;
            case WmMouseMove:
                if (pointerCaptured && (message.WParam.ToInt64() & MkLeftButton) != 0)
                    DispatchPointer(message.LParam, false);
                break;
            case WmLeftUp:
                if (pointerCaptured)
                {
                    DispatchPointer(message.LParam, false);
                    EndCapture();
                }
                return;
            case WmRightDown:
            case WmMiddleDown:
                owner.ExtendHold();
                return;
            case WmCaptureChanged:
            case WmCancelMode:
                EndCapture();
                break;
        }

        base.WndProc(ref message);
    }

    private PointF ToLogical(Point clientPoint)
    {
        return new PointF(clientPoint.X / scale, clientPoint.Y / scale);
    }

    private void DispatchPointer(IntPtr lParam, bool begin)
    {
        long packedPoint = lParam.ToInt64();
        var client = new Point((short)packedPoint, (short)(packedPoint >> 16));
        var screen = client;
        if (!ClientToScreen(Handle, ref screen)) return;

        if (begin) owner.BeginDrag(this, screen, ToLogical(client));
        else owner.ContinueDrag(this, screen, ToLogical(client));
    }

    private void EndCapture()
    {
        if (!pointerCaptured) return;
        pointerCaptured = false;
        owner.EndDrag(this);
        if (GetCapture() == Handle) ReleaseCapture();
    }

    internal void Present(float position, float fill, int level, bool muted, VolumeColors colors)
    {
        float drawnFill = muted ? 0 : (float)Math.Round(fill, 2);
        bool redraw = !hasFrame || lastFill != drawnFill || lastLevel != level || lastMuted != muted ||
            !lastColors.Equals(colors);
        if (redraw)
        {
            Draw(drawnFill, level, muted, colors);
            lastFill = drawnFill;
            lastLevel = level;
            lastMuted = muted;
            lastColors = colors;
            hasFrame = true;
        }

        if (!redraw && visible && position == lastPosition) return;

        var destination = new Point(anchor.X, anchor.Y - (int)Math.Round(26 * scale * (1 - position)));
        var source = Point.Empty;
        var blend = new Blend { Alpha = (byte)Math.Round(255 * position), Format = 1 };
        if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref destination, ref size, dc, ref source, 0, ref blend, UlwAlpha))
            throw new Win32Exception();

        lastPosition = position;
        if (!visible)
        {
            if (!SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow))
                throw new Win32Exception();
            visible = true;
        }
    }

    private void Draw(float fill, int level, bool muted, VolumeColors colors)
    {
        using (var graphics = Graphics.FromImage(vectorSurface))
        using (var panel = new SolidBrush(colors.Panel))
        using (var border = new Pen(colors.PanelBorder, 1f))
        using (var track = new SolidBrush(colors.Track))
        using (var accent = new SolidBrush(colors.Accent))
        using (var shape = Rounded(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 14))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.ScaleTransform((float)vectorSurface.Width / Width, (float)vectorSurface.Height / Height);
            graphics.FillPath(panel, shape);
            graphics.DrawPath(border, shape);
            DrawSpeaker(graphics, colors.Text, 12, 16, muted, fill);
            FillRounded(graphics, track, new RectangleF(TrackLeft, TrackTop, TrackWidth, TrackHeight));
            if (fill > 0)
                FillRounded(graphics, accent, new RectangleF(TrackLeft, TrackTop, TrackWidth * fill / 100, TrackHeight));
        }

        using (var graphics = Graphics.FromImage(bitmap))
        using (var text = new SolidBrush(colors.Text))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            using (var attributes = new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(vectorSurface, new Rectangle(Point.Empty, size), 0, 0,
                    vectorSurface.Width, vectorSurface.Height, GraphicsUnit.Pixel, attributes);
            }

            graphics.CompositingMode = CompositingMode.SourceOver;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            graphics.ScaleTransform(scale, scale);
            graphics.DrawString(muted ? "—" : level.ToString(), font, text, new RectangleF(193, 0, 29, Height), numberFormat);
            graphics.Flush(FlushIntention.Sync);
        }
    }

    private static void FillRounded(Graphics graphics, Brush brush, RectangleF bounds)
    {
        using (var shape = Rounded(bounds, Math.Min(bounds.Height, bounds.Width) / 2))
            graphics.FillPath(brush, shape);
    }

    private static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        float d = radius * 2;
        var shape = new GraphicsPath();
        shape.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        shape.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        shape.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        shape.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    private static void DrawSpeaker(Graphics graphics, Color color, int x, int y, bool muted, float volume)
    {
        using (var brush = new SolidBrush(color))
        using (var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            graphics.FillPolygon(brush, new[]
            {
                new Point(x, y + 5), new Point(x + 3, y + 5), new Point(x + 8, y + 1),
                new Point(x + 8, y + 15), new Point(x + 3, y + 11), new Point(x, y + 11)
            });
            if (muted)
            {
                graphics.DrawLine(pen, x + 11, y + 6, x + 16, y + 10);
                graphics.DrawLine(pen, x + 16, y + 6, x + 11, y + 10);
            }
            else
            {
                for (int wave = 0; wave < 3; wave++)
                {
                    float amount = Math.Max(0, Math.Min(1, (volume - wave * 33) / 15));
                    if (amount == 0) break;
                    float radius = 4 + wave * 3;
                    float sweep = 24 + amount * 30;
                    pen.Color = Color.FromArgb((int)Math.Round(amount * 255), color);
                    graphics.DrawArc(pen, x + 8 - radius, y + 8 - radius, 2 * radius, 2 * radius, -sweep, 2 * sweep);
                }
            }
        }
    }

    internal static Icon CreateTrayIcon()
    {
        using (var bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(Color.FromArgb(39, 41, 46)))
        using (var shape = Rounded(new RectangleF(1, 1, 30, 30), 8))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillPath(brush, shape);
            DrawSpeaker(graphics, Color.White, 6, 8, false, 100);
            IntPtr handle = bitmap.GetHicon();
            try
            {
                using (var icon = Icon.FromHandle(handle)) return (Icon)icon.Clone();
            }
            finally { DestroyIcon(handle); }
        }
    }

    internal void Hide()
    {
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow);
        visible = false;
    }

    private void ReleaseSurface()
    {
        if (vectorSurface != null) vectorSurface.Dispose();
        if (bitmap != null) bitmap.Dispose();
        if (dc != IntPtr.Zero) DeleteDC(dc);
        if (dib != IntPtr.Zero) DeleteObject(dib);
        vectorSurface = null;
        bitmap = null;
        dc = dib = IntPtr.Zero;
    }

    public void Dispose()
    {
        EndCapture();
        DestroyHandle();
        ReleaseSurface();
        font.Dispose();
        numberFormat.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitCount;
        internal uint Compression, SizeImage;
        internal int XPelsPerMeter, YPelsPerMeter;
        internal uint ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blend
    {
        internal byte Operation, Flags, Alpha, Format;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref Point point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr window, ref Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage, out IntPtr bits,
        IntPtr section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point destination, ref Size size,
        IntPtr sourceDC, ref Point source, uint key, ref Blend blend, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class AudioDevices { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface DeviceEnumerator
{
    void EnumAudioEndpoints(int flow, uint stateMask, out IntPtr devices);
    void GetDefaultAudioEndpoint(int flow, int role, out AudioDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface AudioDevice
{
    void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    void OpenPropertyStore(uint mode, out IntPtr properties);
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface EndpointVolume
{
    void RegisterControlChangeNotify(IVolumeCallback notify);
    void UnregisterControlChangeNotify(IVolumeCallback notify);
    void GetChannelCount(out uint channels);
    void SetMasterVolumeLevel(float db, ref Guid eventContext);
    void SetMasterVolumeLevelScalar(float value, ref Guid eventContext);
    void GetMasterVolumeLevel(out float db);
    void GetMasterVolumeLevelScalar(out float value);
    void SetChannelVolumeLevel(uint channel, float db, ref Guid eventContext);
    void SetChannelVolumeLevelScalar(uint channel, float value, ref Guid eventContext);
    void GetChannelVolumeLevel(uint channel, out float db);
    void GetChannelVolumeLevelScalar(uint channel, out float value);
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVolumeCallback
{
    [PreserveSig]
    int OnNotify(IntPtr notification);
}

[StructLayout(LayoutKind.Sequential)]
internal struct VolumeNotification
{
    internal Guid EventContext;
    [MarshalAs(UnmanagedType.Bool)]
    internal bool Muted;
    internal float Volume;
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class VolumeCallback : IVolumeCallback
{
    private int latest = -1;

    public int OnNotify(IntPtr notification)
    {
        var data = (VolumeNotification)Marshal.PtrToStructure(notification, typeof(VolumeNotification));
        Interlocked.Exchange(ref latest, Encode(data.Volume, data.Muted));
        return 0;
    }

    internal static int Encode(float volume, bool muted)
    {
        return (int)Math.Round(volume * 100) | (muted ? 128 : 0);
    }

    internal int TakeLatest()
    {
        return Interlocked.Exchange(ref latest, -1);
    }
}
