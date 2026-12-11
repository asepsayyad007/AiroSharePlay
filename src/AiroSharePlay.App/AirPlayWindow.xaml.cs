using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AiroSharePlay.Core;
using Microsoft.Win32;

namespace AiroSharePlay.App;

public partial class AirPlayWindow : Window
{
    readonly Action? _onUserClose;
    IntPtr _hwnd;
    IntPtr _webviewModule;
    ICoreWebView2Controller? _controller;
    ICoreWebView2? _webview;
    bool _initializing;
    bool _disposed;
    bool _closedBySession;
    bool _fullscreen;
    (WindowStyle Style, ResizeMode Resize, Rect Bounds) _restoreState;
    string? _pendingUrl;
    string? _loadedUrl;
    (int W, int H) _lastVideoSize;

    public AirPlayWindow(Action? onUserClose = null)
    {
        _onUserClose = onUserClose;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => SyncBounds();
        LocationChanged += (_, _) => SyncPosition();
        StateChanged += (_, _) => SyncBounds();
        KeyDown += OnWindowKeyDown;
        Closed += OnWindowClosed;
    }

    public void LoadUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _pendingUrl = url;
        if (_webview is null || string.Equals(_loadedUrl, url, StringComparison.Ordinal)) return;
        _loadedUrl = url;
        if (_webview.Navigate(url) == 0)
            FallbackPanel.Visibility = Visibility.Collapsed;
    }

    public void SetSession(string? deviceName, bool mirroring)
    {
        Title = string.IsNullOrWhiteSpace(deviceName) ? "AirPlay" : $"AirPlay · {deviceName}";
        if (!mirroring) _lastVideoSize = default;
    }

    public void CloseOnSessionEnd()
    {
        if (_disposed) return;
        _closedBySession = true;
        Close();
    }

    public void FitVideoSize(int videoW, int videoH)
    {
        if (videoW <= 0 || videoH <= 0 || _fullscreen || WindowState == WindowState.Maximized) return;
        if (_lastVideoSize == (videoW, videoH)) return;
        _lastVideoSize = (videoW, videoH);

        var area = SystemParameters.WorkArea;
        double maxW = Math.Max(360, area.Width * 0.9);
        double maxH = Math.Max(320, area.Height * 0.9);
        double chromeW = Math.Max(0, ActualWidth - RootHost.ActualWidth);
        double chromeH = Math.Max(0, ActualHeight - RootHost.ActualHeight);
        if (chromeW <= 0 && chromeH <= 0) { chromeW = 16; chromeH = 39; }

        double availW = Math.Max(280, maxW - chromeW);
        double availH = Math.Max(240, maxH - chromeH);
        double curW = Math.Max(320, RootHost.ActualWidth > 0 ? RootHost.ActualWidth : 440);
        double curH = Math.Max(240, RootHost.ActualHeight > 0 ? RootHost.ActualHeight : 780);
        double curArea = Math.Max(420 * 420, curW * curH);

        double ratio = (double)videoW / videoH;
        double targetW = Math.Sqrt(curArea * ratio);
        double targetH = targetW / ratio;
        double fitScale = Math.Min(1.0, Math.Min(availW / targetW, availH / targetH));
        targetW *= fitScale;
        targetH *= fitScale;

        double winW = Math.Clamp(Math.Round(targetW + chromeW), MinWidth, maxW);
        double winH = Math.Clamp(Math.Round(targetH + chromeH), MinHeight, maxH);

        double cx = Left + ActualWidth / 2;
        double cy = Top + ActualHeight / 2;
        Width = winW;
        Height = winH;
        Left = Math.Clamp(Math.Round(cx - winW / 2), area.Left, Math.Max(area.Left, area.Right - winW));
        Top = Math.Clamp(Math.Round(cy - winH / 2), area.Top, Math.Max(area.Top, area.Bottom - winH));
        SyncBounds();
    }

    public void HandleFullscreen(string mode)
    {
        bool want = mode switch { "enter" => true, "exit" => false, _ => !_fullscreen };
        if (want == _fullscreen) return;
        _fullscreen = want;
        if (want)
        {
            _restoreState = (WindowStyle, ResizeMode, new Rect(Left, Top, Width, Height));
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = _restoreState.Style == WindowStyle.None ? WindowStyle.SingleBorderWindow : _restoreState.Style;
            ResizeMode = _restoreState.Resize == ResizeMode.NoResize ? ResizeMode.CanResize : _restoreState.Resize;
            if (_restoreState.Bounds.Width > 0 && _restoreState.Bounds.Height > 0)
            {
                Left = _restoreState.Bounds.Left;
                Top = _restoreState.Bounds.Top;
                Width = _restoreState.Bounds.Width;
                Height = _restoreState.Bounds.Height;
            }
            NativeBackdrop.ApplyWindowChrome(this, true);
        }
        SyncBounds();
    }

    void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F11) { HandleFullscreen("toggle"); e.Handled = true; }
        else if (e.Key == Key.Escape && _fullscreen) { HandleFullscreen("exit"); e.Handled = true; }
    }

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeBackdrop.ApplyWindowChrome(this, true);
        InitWebView2();
    }

    void InitWebView2()
    {
        if (_initializing || _disposed || _hwnd == IntPtr.Zero) return;
        _initializing = true;

        var dll = FindWebView2Loader();
        if (dll is null)
        {
            FallbackTitle.Text = "Microsoft Edge WebView2 Runtime not found";
            FallbackHint.Text = "Install or repair Microsoft Edge WebView2 Runtime to display AirPlay video.";
            return;
        }

        try
        {
            _webviewModule = LoadLibraryW(dll);
            if (_webviewModule == IntPtr.Zero) throw new InvalidOperationException("LoadLibrary failed");
            var proc = GetProcAddress(_webviewModule, "CreateWebViewEnvironmentWithOptionsInternal");
            if (proc == IntPtr.Zero) throw new EntryPointNotFoundException("CreateWebViewEnvironmentWithOptionsInternal");

            var requiredFlags = new[]
            {
                "--autoplay-policy=no-user-gesture-required",
                "--disable-background-timer-throttling",
                "--disable-renderer-backgrounding",
                "--disable-backgrounding-occluded-windows",
                "--proxy-bypass-list=<-loopback>;localhost;127.0.0.1",
            };
            var existingArgs = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS") ?? "";
            var missing = requiredFlags.Where(f => !existingArgs.Contains(f.Split('=')[0], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (missing.Length > 0)
            {
                var merged = string.IsNullOrWhiteSpace(existingArgs)
                    ? string.Join(" ", missing)
                    : existingArgs + " " + string.Join(" ", missing);
                Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", merged);
            }

            var userData = Path.Combine(AppLogger.DataDir, "webview2");
            Directory.CreateDirectory(userData);
            var createEnv = Marshal.GetDelegateForFunctionPointer<CreateWebViewEnvDelegate>(proc);
            int hr = createEnv(true, 0, userData, IntPtr.Zero, new EnvCallback(this));
            if (hr != 0) throw new COMException("CreateWebViewEnvironment failed", hr);
        }
        catch (Exception ex)
        {
            FallbackTitle.Text = "AirPlay Window Error";
            FallbackHint.Text = ex.Message;
        }
    }

    internal void OnEnvironmentCreated(int result, ICoreWebView2Environment? env)
    {
        if (_disposed || result != 0 || env is null || _hwnd == IntPtr.Zero) return;
        env.CreateCoreWebView2Controller(_hwnd, new ControllerCallback(this));
    }

    internal void OnControllerCreated(int result, ICoreWebView2Controller? controller)
    {
        if (_disposed || result != 0 || controller is null) return;
        _controller = controller;
        _controller.get_CoreWebView2(out _webview);
        if (_webview is not null && _webview.get_Settings(out var settings) == 0 && settings is not null)
        {
            settings.put_IsStatusBarEnabled(0);
            settings.put_AreDefaultContextMenusEnabled(0);
        }
        SyncBounds();
        _controller.put_IsVisible(1);
        if (!string.IsNullOrWhiteSpace(_pendingUrl)) LoadUrl(_pendingUrl);
    }

    void SyncBounds()
    {
        if (_controller is null || _hwnd == IntPtr.Zero) return;
        if (GetClientRect(_hwnd, out var rect)) _controller.put_Bounds(rect);
    }

    void SyncPosition() => _controller?.NotifyParentWindowPositionChanged();

    void OnWindowClosed(object? sender, EventArgs e)
    {
        _disposed = true;
        try { _controller?.Close(); } catch (Exception) { }
        _controller = null;
        _webview = null;
        if (_webviewModule != IntPtr.Zero)
        {
            try { FreeLibrary(_webviewModule); } catch (Exception) { }
            _webviewModule = IntPtr.Zero;
        }
        if (!_closedBySession) _onUserClose?.Invoke();
    }

    static string? FindWebView2Loader()
    {
        var archFolder = Environment.Is64BitProcess ? "x64" : "x86";
        var candidates = new List<(Version Ver, string Path)>();
        void AddRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!Version.TryParse(Path.GetFileName(dir), out var ver)) continue;
                var dll = Path.Combine(dir, "EBWebView", archFolder, "EmbeddedBrowserWebView.dll");
                if (File.Exists(dll)) candidates.Add((ver, dll));
            }
        }

        foreach (var rootKey in new[]
        {
            RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32),
            RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32),
        })
        {
            try
            {
                using var sub = rootKey.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}");
                var pv = sub?.GetValue("pv") as string;
                if (!string.IsNullOrWhiteSpace(pv))
                {
                    var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                    var dll = Path.Combine(pf86, "Microsoft", "EdgeWebView", "Application", pv, "EBWebView", archFolder, "EmbeddedBrowserWebView.dll");
                    if (File.Exists(dll)) return dll;
                }
            }
            catch (Exception) { }
        }

        var prog86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        AddRoot(Path.Combine(prog86, "Microsoft", "EdgeWebView", "Application"));
        AddRoot(Path.Combine(prog86, "Microsoft", "EdgeCore"));
        AddRoot(Path.Combine(prog, "Microsoft", "EdgeWebView", "Application"));
        AddRoot(Path.Combine(prog, "Microsoft", "EdgeCore"));
        return candidates.OrderByDescending(c => c.Ver).Select(c => c.Path).FirstOrDefault();
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT lpRect);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryW(string lpLibFileName);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr hLibModule);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CreateWebViewEnvDelegate([MarshalAs(UnmanagedType.Bool)] bool a, int b, [MarshalAs(UnmanagedType.LPWStr)] string c, IntPtr d, ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler e);

    [StructLayout(LayoutKind.Sequential)] internal struct RECT { public int left, top, right, bottom; }

    sealed class EnvCallback(AirPlayWindow o) : ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler
    {
        public int Invoke(int err, ICoreWebView2Environment? env) { o.OnEnvironmentCreated(err, env); return 0; }
    }
    sealed class ControllerCallback(AirPlayWindow o) : ICoreWebView2CreateCoreWebView2ControllerCompletedHandler
    {
        public int Invoke(int err, ICoreWebView2Controller? c) { o.OnControllerCreated(err, c); return 0; }
    }

    [ComImport, Guid("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler
    { [PreserveSig] int Invoke(int errorCode, [MarshalAs(UnmanagedType.Interface)] ICoreWebView2Environment? createdEnvironment); }

    [ComImport, Guid("b96d755e-0319-4e92-a296-23436f46a1fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2Environment
    { [PreserveSig] int CreateCoreWebView2Controller(IntPtr parentWindow, ICoreWebView2CreateCoreWebView2ControllerCompletedHandler handler); }

    [ComImport, Guid("6c4819f3-c9b7-4260-8127-c9f5bde7f68c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2CreateCoreWebView2ControllerCompletedHandler
    { [PreserveSig] int Invoke(int errorCode, [MarshalAs(UnmanagedType.Interface)] ICoreWebView2Controller? createdController); }

    [ComImport, Guid("4d00c0d1-9434-4eb6-8078-8697a560334f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2Controller
    {
        [PreserveSig] int get_IsVisible(out int isVisible);
        [PreserveSig] int put_IsVisible(int isVisible);
        [PreserveSig] int get_Bounds(out RECT bounds);
        [PreserveSig] int put_Bounds(RECT bounds);
        [PreserveSig] int get_ZoomFactor(out double zoomFactor);
        [PreserveSig] int put_ZoomFactor(double zoomFactor);
        [PreserveSig] int add_ZoomFactorChanged(IntPtr handler, out long token);
        [PreserveSig] int remove_ZoomFactorChanged(long token);
        [PreserveSig] int SetBoundsAndZoomFactor(RECT bounds, double zoomFactor);
        [PreserveSig] int MoveFocus(int reason);
        [PreserveSig] int add_MoveFocusRequested(IntPtr handler, out long token);
        [PreserveSig] int remove_MoveFocusRequested(long token);
        [PreserveSig] int add_GotFocus(IntPtr handler, out long token);
        [PreserveSig] int remove_GotFocus(long token);
        [PreserveSig] int add_LostFocus(IntPtr handler, out long token);
        [PreserveSig] int remove_LostFocus(long token);
        [PreserveSig] int add_AcceleratorKeyPressed(IntPtr handler, out long token);
        [PreserveSig] int remove_AcceleratorKeyPressed(long token);
        [PreserveSig] int get_ParentWindow(out IntPtr parentWindow);
        [PreserveSig] int put_ParentWindow(IntPtr parentWindow);
        [PreserveSig] int NotifyParentWindowPositionChanged();
        [PreserveSig] int Close();
        [PreserveSig] int get_CoreWebView2([MarshalAs(UnmanagedType.Interface)] out ICoreWebView2? coreWebView2);
    }

    [ComImport, Guid("76eceacb-0462-4d94-ac83-423a6793775e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2
    {
        [PreserveSig] int get_Settings([MarshalAs(UnmanagedType.Interface)] out ICoreWebView2Settings? settings);
        [PreserveSig] int get_Source([MarshalAs(UnmanagedType.LPWStr)] out string uri);
        [PreserveSig] int Navigate([MarshalAs(UnmanagedType.LPWStr)] string uri);
        [PreserveSig] int NavigateToString([MarshalAs(UnmanagedType.LPWStr)] string htmlContent);
    }

    [ComImport, Guid("e562e4f0-d7fa-43ac-8d71-c05150499f00"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICoreWebView2Settings
    {
        [PreserveSig] int get_IsScriptEnabled(out int value);
        [PreserveSig] int put_IsScriptEnabled(int value);
        [PreserveSig] int get_IsWebMessageEnabled(out int value);
        [PreserveSig] int put_IsWebMessageEnabled(int value);
        [PreserveSig] int get_AreDefaultScriptDialogsEnabled(out int value);
        [PreserveSig] int put_AreDefaultScriptDialogsEnabled(int value);
        [PreserveSig] int get_IsStatusBarEnabled(out int value);
        [PreserveSig] int put_IsStatusBarEnabled(int value);
        [PreserveSig] int get_AreDevToolsEnabled(out int value);
        [PreserveSig] int put_AreDevToolsEnabled(int value);
        [PreserveSig] int get_AreDefaultContextMenusEnabled(out int value);
        [PreserveSig] int put_AreDefaultContextMenusEnabled(int value);
    }
}
