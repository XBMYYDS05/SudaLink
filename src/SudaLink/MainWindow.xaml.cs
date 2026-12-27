using LiquidGlass;
using LiquidGlass.Wpf;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using MessageBox = System.Windows.MessageBox;
using Forms = System.Windows.Forms;

namespace SudaLink;

public partial class MainWindow : Window
{
    // 深色底上的语义色：比浅色主题提亮一档，才能在玻璃上"发光"
    private static readonly Color OnlineColor = Color.FromRgb(0x2F, 0xE3, 0x9A);
    private static readonly Color WarnColor = Color.FromRgb(0xFF, 0xA5, 0x3D);
    private static readonly Color BusyColor = Color.FromRgb(0x6E, 0x9B, 0xFF);
    private static readonly Color ErrorColor = Color.FromRgb(0xFF, 0x5F, 0x73);
    private static readonly Color IdleColor = Color.FromRgb(0x6C, 0x7A, 0x93);

    private static readonly Brush OnlineBrush = Freeze(OnlineColor);
    private static readonly Brush OfflineBrush = Freeze(WarnColor);
    private static readonly Brush BusyBrush = Freeze(BusyColor);
    private static readonly Brush ErrorBrush = Freeze(ErrorColor);
    private static readonly Brush IdleBrush = Freeze(IdleColor);

    private readonly AppConfig _config;
    private readonly ConfigStore _store;
    private readonly NetworkMonitor _monitor;
    private readonly ObservableCollection<LogEntry> _logs = [];
    private TrayIconHost? _tray;
    private readonly string? _startupWarning;
    private Account? _editingAccount;
    private bool _exitRequested;
    private bool _cleanedUp;
    private bool _runtimeStarted;
    private bool _hotspotBusy;
    private bool _loadingSettings;
    private bool _hotspotOn;
    
    private bool _trayHintShown;
    
    private bool _wasOnline;
    private bool _everOnline;
    private string? _localIp;
    private int _metricsTick;
    private System.Windows.Threading.DispatcherTimer? _metricsTimer;

    private const int HotKeyId = 0x53;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public bool StartInTray { get; init; }

    /// <summary>托盘图标是否真的建起来了。没建起来时不允许"启动了却没有入口"。</summary>
    public bool HasTray => _tray is not null;

    public MainWindow(AppConfig config, ConfigStore store, string? startupWarning)
    {
        InitializeComponent();
        WindowFx.Attach(this);
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 24, MinHeight, Height);
        // 窗口壳：尺寸变化时重裁圆角（壁纸在四角永远是圆的）
        SizeChanged += (_,_) => SizeArt();
        Loaded += (_,_) => SizeArt();

        // 在 Win32 层拦截关闭，避免 WPF Closing/Closed 链路里任何一处抢先 Shutdown
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
            {
                source.AddHook(WndProc);
                // 全局唤回热键：Ctrl+Alt+S（托盘不可见时的兜底入口）
                RegisterHotKey(source.Handle, HotKeyId, ModControl | ModAlt, 0x53);
            }
        };
        // 系统关机/注销时允许窗口正常关闭，否则会被"缩到后台"逻辑挡住
        Application.Current.SessionEnding += (_, _) => _exitRequested = true;
        _config = config;
        _store = store;
        _startupWarning = startupWarning;
        _monitor = new NetworkMonitor(_config, new PortalAuthenticator());
        _monitor.StatusChanged += OnNetworkStatus;
        _monitor.LogReceived += AddLog;
        InitCampusSelectors();
        Ground.SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) UpdateGroundVeil();
        };
        StartTray();
        // Windows 11 默认把新托盘图标藏在「^」里，这里主动固定到通知区
        _ = TrayIconPromoter.PromoteAsync(Environment.ProcessPath, () => { });
        HotspotService.StateChanged += OnHotspotStateChanged;
        LogsList.ItemsSource = _logs;
        Loaded += OnLoaded;
        LoadSettings();
        _opacityFrame.Tick += (_, _) => FinishOpacityPreview();
        _opacitySaveTimer.Tick += (_, _) => FlushPanelOpacity();
        OpacitySlider.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
            new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, _) => FinishOpacityPreview()), true);
        RefreshAccounts();
        var requested = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase))?[7..];
        SetPage(requested switch
        {
            "logs" => "Logs",
            "accounts" => "Accounts",
            "settings" => "Settings",
            _ => "Overview"
        });
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        InitializeRuntime();

    }

    /// <summary>后台启动：只创建窗口句柄（热键、托盘、消息钩子都用得上），但不显示窗口。</summary>
    public void StartHidden()
    {
        ShowInTaskbar = false;
        _ = new WindowInteropHelper(this).EnsureHandle();
        InitializeRuntime();
    }

    /// <summary>
    /// 托盘用不了时的后台启动：直接以最小化姿态出现在任务栏上。
    /// 既不会在开机时弹一个窗口出来，也不会变成一个找不到入口的幽灵进程。
    /// </summary>
    public void StartMinimized()
    {
        ShowInTaskbar = true;
        WindowState = WindowState.Minimized;
        Show();
        InitializeRuntime();
    }

    /// <summary>
    /// 后台服务与界面初值只跑一次。前台启动走 Loaded，后台启动走 StartHidden，
    /// 两条路径都要能独立完成初始化 —— 以前这些活全塞在 Loaded 里，隐藏启动就一条都没执行。
    /// </summary>
    private void InitializeRuntime()
    {
        if (_runtimeStarted)
            return;
        _runtimeStarted = true;

        AddLog(new LogEntry(DateTime.Now, "信息", "SudaLink 已启动"));
        if (!string.IsNullOrWhiteSpace(_startupWarning))
            AddLog(new LogEntry(DateTime.Now, "警告", _startupWarning));
        ApplyBackdrop();
        UpdatePauseButton();
        UpdateLogFooter();
        _ = RefreshHotspotAsync();
        _monitor.Start();
        _metricsTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _metricsTimer.Tick += (_, _) => UpdateMetrics();
        _metricsTimer.Start();
        UpdateReconnectTodayText();
    }

    private void StartTray()
    {
        if (!TrayCapability.CanRegister(out var reason))
        {
            AppLog.Write($"托盘不可用：{reason}");
            AddLog(new LogEntry(DateTime.Now, "警告",
                "系统不允许本程序注册托盘图标，最小化将缩到任务栏"));
            return;
        }

        _tray = TrayIconHost.TryCreate(
            show: () => Dispatcher.Invoke(ShowFromTray),
            connectNow: () => Dispatcher.Invoke(() =>
            {
                _monitor.ConnectNow();
                AddLog(new LogEntry(DateTime.Now, "信息", "手动检测网络"));
            }),
            toggleHotspot: () => Dispatcher.InvokeAsync(StartHotspotAsync),
            togglePause: () => Dispatcher.Invoke(() =>
            {
                _monitor.SetPaused(!_monitor.IsPaused);
                UpdatePauseButton();
            }),
            openLog: () => OpenPage("Logs"),
            settings: () => OpenPage("Settings"),
            state: () => new TrayState(_monitor.IsPaused, _config.Settings.AutoReconnect,
                _hotspotOn, _hotspotBusy, ThemeService.Current == ThemeService.Dark, _campus.Accent),
            exit: () => Dispatcher.Invoke(ExitApplication));

        if (_tray is null)
        {
            AddLog(new LogEntry(DateTime.Now, "警告", "托盘图标没有注册成功，最小化时将退回到任务栏"));
            AppLog.Write("托盘不可用，收起到后台会退化为缩到任务栏");
        }
    }

    private void OpenPage(string page)
    {
        SetPage(page);
        ShowFromTray();
    }

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        // 窗口可能是在隐藏状态下完成布局的，唤回时补一次绘制，避免停在黑底
        InvalidateVisual();
    }

    private void OnNetworkStatus(NetworkSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (snapshot.NextCheckSeconds is int seconds and > 0)
            {
                StatusMeta.Text = $"上次检测 {snapshot.Timestamp:HH:mm:ss} · {seconds} 秒后复查";
                return;
            }

            var (title, shortText, brush, glow) = snapshot.Status switch
            {
                ConnectionStatus.AwaitingInternet => ("等待放行","等待放行",OfflineBrush,WarnColor),
                ConnectionStatus.Verifying => ("正在确认认证","确认中",BusyBrush,BusyColor),
                ConnectionStatus.Online => ("已连接", "已连接", OnlineBrush, OnlineColor),
                ConnectionStatus.Offline => ("未连接", "未联网", OfflineBrush, WarnColor),
                ConnectionStatus.NoCampusNetwork => ("未接入校园网", "网关不可达", OfflineBrush, WarnColor),
                ConnectionStatus.Authenticating => ("正在认证", "认证中", BusyBrush, BusyColor),
                ConnectionStatus.Failed => ("连接需要处理", "认证失败", ErrorBrush, ErrorColor),
                ConnectionStatus.Paused => ("已暂停", "已暂停", IdleBrush, IdleColor),
                _ => ("正在检测网络", "检测中", BusyBrush, BusyColor)
            };

            SoftChange(StatusMessage, snapshot.Message);
            SoftChange(StatusTitle, title);
            StatusDot.Fill = brush;
            AnimateGlow(glow);
            _tray?.SetText($"SudaLink · {shortText}");

            SetPulse(snapshot.Status is ConnectionStatus.Checking or ConnectionStatus.Authenticating, brush);

            StatusMeta.Text = $"上次检测 {snapshot.Timestamp:HH:mm:ss}";

            ConnectButton.Content = snapshot.Status switch {
                ConnectionStatus.Online=>"检测网络", ConnectionStatus.Paused=>"恢复检测",
                ConnectionStatus.AwaitingInternet or ConnectionStatus.Verifying=>"再次检测",
                ConnectionStatus.NoCampusNetwork=>"重新检测", _=>"立即连接"};
            AccountTitle.Text = snapshot.AccountName is null ? "首选账号" : snapshot.Status==ConnectionStatus.Online ? "会话账号" : "本轮账号";
            UpdateCurrentAccountLabel(snapshot.AccountName);

            TrackConnectionTransition(snapshot.Status);
            UpdatePauseButton();
        });
    }

    /// <summary>今日重连/断线通知都挂在状态跃迁上，不动守护判定逻辑。</summary>
    private void TrackConnectionTransition(ConnectionStatus status)
    {
        if (status is ConnectionStatus.Checking or ConnectionStatus.Paused or ConnectionStatus.Authenticating or ConnectionStatus.AwaitingInternet or ConnectionStatus.Verifying) return;
        var online = status == ConnectionStatus.Online;
        if (online && !_wasOnline)
        {
            if (_everOnline)
            {
                var today = DateTime.Now.ToString("yyyy-MM-dd");
                if (_config.Settings.StatsDate != today)
                {
                    _config.Settings.StatsDate = today;
                    _config.Settings.ReconnectToday = 0;
                }
                _config.Settings.ReconnectToday++;
                SaveConfig();
                UpdateReconnectTodayText();
                if (_config.Settings.NotifyOnDisconnect)
                    _tray?.ShowHint("SudaLink", "校园网已重新连接");
            }
            _everOnline = true;
        }
        else if (!online && _wasOnline)
        {
            if (_config.Settings.NotifyOnDisconnect &&
                status is ConnectionStatus.Offline or ConnectionStatus.Failed or ConnectionStatus.NoCampusNetwork)
                _tray?.ShowHint("SudaLink", "校园网已断开，正在尝试重连");
        }
        _wasOnline = online;
    }

    private void UpdateReconnectTodayText()
    {
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var count = _config.Settings.StatsDate == today ? _config.Settings.ReconnectToday : 0;
        ReconnectTodayText.Text = $"{count} 次";
    }

    /// <summary>连接质量小面板：本机 IP / 网关延迟，拿不到显示「—」。</summary>
    private void UpdateMetrics()
    {
        if (!IsVisible || WindowState==WindowState.Minimized || !DashboardPage.IsVisible || ++_metricsTick % 5 != 1)
            return;
        _ = RefreshNetworkMetricsAsync();
    }

    private async Task RefreshNetworkMetricsAsync()
    {
        var gateway = _config.Settings.Gateway;
        string? ip = null;
        long? pingMs = null;
        try
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Connect(gateway, 801);
            ip = ((IPEndPoint)socket.Client.LocalEndPoint!).Address.ToString();
            if (ip.StartsWith("169.254.", StringComparison.Ordinal))
                ip = null;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
        }
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(gateway, 1000);
            if (reply.Status == IPStatus.Success)
                pingMs = reply.RoundtripTime;
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException)
        {
        }
        await Dispatcher.InvokeAsync(() =>
        {
            _localIp = ip;
            LocalIpText.Text = ip ?? "—";
            GatewayPingText.Text = pingMs is { } ms ? $"{ms} ms" : "—";
        });
    }

    private void CopyLocalIp(object sender, RoutedEventArgs e)
    {
        if (_localIp is { Length: > 0 } ip)
        {
            try { Clipboard.SetText(ip); }
            catch (System.Runtime.InteropServices.COMException)
            {
                AddLog(new LogEntry(DateTime.Now, "警告", "剪贴板被占用，请稍后再试"));
                return;
            }
            AddLog(new LogEntry(DateTime.Now, "信息", "已复制本机 IP"));
        }
    }

    private void OpenSelfService(object sender, RoutedEventArgs e) =>
        OpenUrl("http://10.20.8.3:8080/Self");

    private void OpenRecharge(object sender, RoutedEventArgs e) =>
        OpenUrl("https://zzfw.suda.edu.cn/webpay/homepage?sysid=13");

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void ToggleNotify(object sender, RoutedEventArgs e)
    {
        _config.Settings.NotifyOnDisconnect = NotifySwitch.IsChecked == true;
        SaveConfig();
    }

    private void UpdatePauseButton()
    {
        PauseIndicator.IsChecked = _config.Settings.AutoReconnect && !_monitor.IsPaused;
        PauseTitle.Text = !_config.Settings.AutoReconnect ? "自动重连已关闭" : _monitor.IsPaused ? "重连已暂停" : "自动重连";
        PauseButton.ToolTip = !_config.Settings.AutoReconnect ? "前往设置开启自动重连" : "暂停或恢复自动重连";
    }

    private void OnHotspotStateChanged(bool on) =>
        Dispatcher.InvokeAsync(() => ApplyHotspotState(on));

    private void ApplyHotspotState(bool on)
    {
        _hotspotOn=on;
        HotspotButton.Content = on ? "关闭" : "开启";
    }

    private async Task RefreshHotspotAsync() =>
        ApplyHotspotState(await HotspotService.IsOnAsync());

    private void AddLog(LogEntry entry)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _logs.Insert(0, entry);
            while (_logs.Count > 120)
                _logs.RemoveAt(_logs.Count - 1);
            UpdateLogFooter();
        });
    }

    private void NavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || NavBar == null || NavBar.SelectedIndex < 0) return;
        SetPage(NavBar.SelectedIndex switch {1=>"Accounts",2=>"Settings",3=>"Logs",_=>"Overview"});
    }
    private void GoAccounts(object sender,RoutedEventArgs e) => SetPage("Accounts");
    private void SetPage(string page)
    {
        DashboardPage.Visibility = page == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        AccountsPage.Visibility = page == "Accounts" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = page == "Logs" ? Visibility.Visible : Visibility.Collapsed;
        NavBar.SelectedIndex = page switch {"Accounts"=>1,"Settings"=>2,"Logs"=>3,_=>0};
        if(page=="Overview") _metricsTick=0;
    }

    /// <summary>开发期截图：把四个页面各渲染一张 PNG（供 <c>--render=</c> 使用）。</summary>
    public async Task RenderSnapshotsAsync(string directory, double waitSeconds = 0.9)
    {
        Scene.SetValue(GlassScene.RenderModeProperty, GlassRenderMode.Fallback);
        Directory.CreateDirectory(directory);
        var suffix = ThemeService.Current == ThemeService.Light ? "light" : "dark";
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(waitSeconds, 0.2)));
        foreach (var (page, name) in new[]
                 {
                     ("Overview", "overview"), ("Accounts", "accounts"), ("Settings", "settings"), ("Logs", "logs")
                 })
        {
            SetPage(page);
            await Task.Delay(520);
            SaveSnapshot(Path.Combine(directory, $"{suffix}-{name}.png"));
        }
    }

    private void SaveSnapshot(string path)
    {
        var root = ShellBody;
        if (root.ActualWidth < 1 || root.ActualHeight < 1)
            return;

        const double scale = 2.0;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * scale),
            (int)Math.Ceiling(root.ActualHeight * scale),
            RTB_DPI * scale, RTB_DPI * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);

        // 真机窗口使用 WindowChrome 圆角，截图也裁出同样的圆角
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, bitmap.Width, bitmap.Height);
            dc.PushClip(new RectangleGeometry(rect, WindowCornerRadius * scale, WindowCornerRadius * scale));
            dc.DrawImage(bitmap, rect);
            dc.Pop();
        }

        var rounded = new RenderTargetBitmap(
            bitmap.PixelWidth, bitmap.PixelHeight,
            RTB_DPI * scale, RTB_DPI * scale, PixelFormats.Pbgra32);
        rounded.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rounded));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private const double RTB_DPI = 96;

    /// <summary>截图与 WindowChrome 圆角保持一致。</summary>
    private const double WindowCornerRadius = 34.0;

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (MaxGlyph is null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaxGlyph.Text = maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = maximized ? "还原" : "最大化";
        ShellBody.Margin = maximized ? new Thickness(8) : new Thickness(0);
        SizeArt();
    }

    private static readonly LinearGradientBrush WideMask = CreateWideMask();
    private static LinearGradientBrush CreateWideMask()
    {
        var mask = new LinearGradientBrush(Colors.Transparent, Colors.Transparent, 0d);
        mask.GradientStops.Add(new GradientStop(Colors.White, .105));
        mask.GradientStops.Add(new GradientStop(Colors.White, .895));
        mask.Freeze();
        return mask;
    }

    private void SizeArt()
    {
        if (Scenery is null || Header is null || ActualWidth < 1) return;
        // Leave room for the dashboard on small screens, and cap the banner on wide displays.
        double w = ActualWidth - ShellBody.Margin.Left - ShellBody.Margin.Right;
        double h = Math.Round(Math.Clamp(Math.Min(w/2, ActualHeight-451), 170, 332));
        Scenery.Height = Header.Height = h;
        // 预留 1 DIP 消除不同缩放比例下两层边界的舍入误差。
        Ground.Margin = new Thickness(0, -Math.Ceiling(h * .11) - 1, 0, 0);
        BackdropImage.Width = Math.Max(1, Math.Min(w, Math.Round(h * 2.16)));
        BackdropImage.OpacityMask = w > BackdropImage.Width + 1 ? WideMask : null;
    }

    private static void SoftChange(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    /// <summary>状态光晕改为静态：常驻呼吸动画会让整窗持续重绘。
    /// 只在状态变化时改一次颜色/透明度，空闲时零渲染。</summary>
    private void SetPulse(bool active, Brush brush)
    {
        StatusHalo.Fill = brush;
        StatusHalo.Opacity = active ? 0.45 : 0.28;
        
    }

    // ---------- 账号 ----------

    private void RefreshAccounts(string? selectId = null)
    {
        foreach (var account in _config.Accounts)
            account.IsCurrent = account.Id == _config.CurrentAccountId;
        AccountsList.ItemsSource = null;
        AccountsList.ItemsSource = _config.Accounts;
        AccountsList.SelectedItem = _config.Accounts.FirstOrDefault(a => a.Id == (selectId ?? _config.CurrentAccountId));
        var current = _config.CurrentAccount;
        UpdateCurrentAccountLabel(current?.Username);
    }

    private void UpdateCurrentAccountLabel(string? username)
    {
        var account = _config.Accounts.FirstOrDefault(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase))
            ?? _config.CurrentAccount;
        if (account is null)
        {
            CurrentNumber.Text = "添加账号";
            CurrentCarrierTag.Visibility = Visibility.Collapsed;
            return;
        }
        CurrentNumber.Text = account.Number.Length>5 ? account.Number[..2]+"••••"+account.Number[^2..] : "••••";
        CurrentCarrier.Text = account.CarrierName;
        CurrentCarrierTag.Visibility = Visibility.Visible;
    }

    private void NewAccount(object sender, RoutedEventArgs e)
    {
        _editingAccount = null;
        AccountsList.SelectedItem = null;
        AccountNumberInput.Text = string.Empty;
        PasswordInput.Password = string.Empty;
        PasswordVisible.Text = string.Empty;
        AccountEnabled.IsChecked = true;
        ShowPassword.IsChecked = false;
        ShowPassword.Content = "显示密码";
        PasswordVisible.Visibility = Visibility.Collapsed;
        PasswordInput.Visibility = Visibility.Visible;
        CarrierCampus.IsChecked = true;
        EditorTitle.Text = "添加账号";
        EditorHint.Text = "填入校园网账号和密码";
        AccountNumberInput.Focus();
    }

    private void AccountSelected(object sender, SelectionChangedEventArgs e)
    {
        if (AccountsList.SelectedItem is not Account account)
            return;
        _editingAccount = account;
        AccountNumberInput.Text = account.Number;
        PasswordInput.Password = account.Password;
        PasswordVisible.Clear();
        AccountEnabled.IsChecked = account.Enabled;
        SetCarrier(account.CarrierName);
        ShowPassword.IsChecked = false;
        ShowPassword.Content = "显示密码";
        PasswordVisible.Visibility = Visibility.Collapsed;
        PasswordInput.Visibility = Visibility.Visible;
        EditorTitle.Text = "编辑账号";
        EditorHint.Text = account.IsCurrent ? "首选账号" : "修改学号、运营商或密码";
    }

    private void SaveAccount(object sender, RoutedEventArgs e)
    {
        var number = AccountNumberInput.Text.Trim();
        if(number.Contains('@')) {MessageBox.Show("请只填写学号，运营商在下方选择。");return;}
        var password = ShowPassword.IsChecked == true ? PasswordVisible.Text : PasswordInput.Password;
        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrEmpty(password))
        {
            MessageBox.Show("请填写学号和密码。", "账号", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var carrier = SelectedCarrier();
        var username = number + Carriers.SuffixByName(carrier);
        if (_config.Accounts.Any(a => a.Id != _editingAccount?.Id
                && string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("该学号与运营商的组合已存在。", "账号", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _editingAccount ??= new Account();
        _editingAccount.SetLogin(number, carrier);
        _editingAccount.Password = password;
        _editingAccount.Enabled = AccountEnabled.IsChecked == true;
        if (!_config.Accounts.Contains(_editingAccount))
            _config.Accounts.Add(_editingAccount);
        _config.CurrentAccountId = string.IsNullOrEmpty(_config.CurrentAccountId)
            ? _editingAccount.Id
            : _config.CurrentAccountId;

        if (SaveConfig())
        {
            RefreshAccounts(_editingAccount.Id);
            AddLog(new LogEntry(DateTime.Now, "信息", $"已保存{carrier}账号"));
        }
    }

    private void SetCurrentAccount(object sender, RoutedEventArgs e)
    {
        if (_editingAccount is null || !_config.Accounts.Contains(_editingAccount))
        {
            MessageBox.Show("请先保存账号，再设为当前账号。", "账号", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _config.CurrentAccountId = _editingAccount.Id;
        _editingAccount.Enabled = true;
        AccountEnabled.IsChecked = true;
        if (SaveConfig())
        {
            RefreshAccounts(_editingAccount.Id);
            AddLog(new LogEntry(DateTime.Now, "信息", "当前优先账号已更新"));
        }
    }

    private void DeleteAccount(object sender, RoutedEventArgs e)
    {
        if (_editingAccount is null || !_config.Accounts.Contains(_editingAccount))
            return;
        var result = MessageBox.Show($"确定删除 {_editingAccount.Number}（{_editingAccount.CarrierName}）吗？", "删除账号",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes)
            return;

        var id = _editingAccount.Id;
        _config.Accounts.Remove(_editingAccount);
        if (_config.CurrentAccountId == id)
            _config.CurrentAccountId = _config.Accounts.FirstOrDefault()?.Id ?? string.Empty;
        if (SaveConfig())
        {
            NewAccount(sender, e);
            RefreshAccounts();
            AddLog(new LogEntry(DateTime.Now, "信息", "账号已删除"));
        }
    }

    private void TogglePasswordVisibility(object sender, RoutedEventArgs e)
    {
        var visible = ShowPassword.IsChecked == true;
        ShowPassword.Content = visible ? "隐藏密码" : "显示密码";
        if (visible)
        {
            PasswordVisible.Text = PasswordInput.Password;
            PasswordVisible.Visibility = Visibility.Visible;
            PasswordInput.Visibility = Visibility.Collapsed;
        }
        else
        {
            PasswordInput.Password = PasswordVisible.Text;
            PasswordInput.Visibility = Visibility.Visible;
            PasswordVisible.Visibility = Visibility.Collapsed;
        }
    }

    private string SelectedCarrier() =>
        CarrierMobile.IsChecked == true ? "移动"
        : CarrierUnicom.IsChecked == true ? "联通"
        : CarrierTelecom.IsChecked == true ? "电信"
        : "校园网";

    private void SetCarrier(string carrier)
    {
        CarrierCampus.IsChecked = carrier == "校园网";
        CarrierMobile.IsChecked = carrier == "移动";
        CarrierUnicom.IsChecked = carrier == "联通";
        CarrierTelecom.IsChecked = carrier == "电信";
    }

    // ---------- 设置 ----------

    private void LoadSettings()
    {
        AutoReconnectSwitch.IsChecked = _config.Settings.AutoReconnect;
        AutoHotspotSwitch.IsChecked = _config.Settings.AutoHotspot;
        AutoStartSwitch.IsChecked = _config.Settings.AutoStart;
        NotifySwitch.IsChecked = _config.Settings.NotifyOnDisconnect;
        GatewayInput.Text = _config.Settings.Gateway;
        SelectInterval(_config.Settings.IntervalSeconds);
        _loadingSettings = true;
        ThemeLight.IsChecked = ThemeService.Current == ThemeService.Light;
        ThemeDark.IsChecked = ThemeService.Current == ThemeService.Dark;
        OpacitySlider.Maximum = AppSettings.MaxPanelOpacity;
        OpacitySlider.Minimum = AppSettings.MinPanelOpacity;
        OpacitySlider.Value = _config.Settings.PanelOpacity;
        _loadingSettings = false;
        ApplyPanelOpacity(_config.Settings.PanelOpacity);
    }

    // ---------- 界面透明度 ----------
    private readonly System.Windows.Threading.DispatcherTimer _opacityFrame = new()
    {
        Interval = TimeSpan.FromMilliseconds(33)
    };
    private readonly System.Windows.Threading.DispatcherTimer _opacitySaveTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(400)
    };
    private bool _opacityPending;

    private void ApplyPanelOpacity(int percent)
    {
        _opacityFrame.Stop();
        // 只替换各页共用的一支画刷，不重建透镜，不改变文字或状态色。
        var color = ThemeService.Current == ThemeService.Light
            ? Colors.White : Color.FromRgb(0x0A, 0x18, 0x2A);
        color.A = (byte)Math.Round(percent * 255d / 100);
        Application.Current.Resources["CardFill"] = Freeze(color);
        OpacityValue.Text = $"{percent}%";
    }

    private void PanelOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || !IsLoaded) return;
        int percent = (int)Math.Round(e.NewValue);
        if (percent == _config.Settings.PanelOpacity) return;

        _config.Settings.PanelOpacity = percent;
        _opacityPending = true;
        if (!_opacityFrame.IsEnabled) _opacityFrame.Start();
        _opacitySaveTimer.Stop();
        _opacitySaveTimer.Start();
    }

    private void FinishOpacityPreview()
    {
        if (_opacityFrame.IsEnabled) ApplyPanelOpacity(_config.Settings.PanelOpacity);
    }

    private bool FlushPanelOpacity()
    {
        _opacitySaveTimer.Stop();
        FinishOpacityPreview();
        return !_opacityPending || SaveConfig();
    }

    private void ThemeChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
            return;

        var theme = ThemeLight.IsChecked == true ? ThemeService.Light : ThemeService.Dark;
        if (_config.Settings.Theme == theme)
            return;

        _config.Settings.Theme = theme;
        ThemeService.Apply(theme);
        ApplyBackdrop();
        // 调色板换了，卡片填充的底色也要按新主题重算 alpha
        ApplyPanelOpacity(_config.Settings.PanelOpacity);
        SaveConfig();
        AddLog(new LogEntry(DateTime.Now, "信息",
            $"外观已切换为{(theme == ThemeService.Light ? "浅色" : "深色")}"));
    }

    /// <summary>按当前主题装载壁纸。用 OnLoad 同步解码，玻璃才不会取到上一张图。</summary>
    private readonly CampusTheme[] _campuses = CampusTheme.Load();
    private CampusTheme _campus = null!;

    private void InitCampusSelectors()
    {
        _campus = _campuses.FirstOrDefault(c => c.Key == _config.Settings.Campus) ?? _campuses[0];
        foreach (var theme in _campuses)
        {
            void Add(Panel parent, string style)
            {
                var item = new RadioButton {
                    Style = (Style)FindResource(style), GroupName = style, Tag = theme.Name,
                    ToolTip = $"{theme.Name}校区 · {theme.Landmark}", IsChecked = theme == _campus
                };
                System.Windows.Automation.AutomationProperties.SetName(item, theme.Name + "校区");
                if (style == "ScenicTile")
                {
                    var preview = new ImageBrush(theme.Art) { Stretch = Stretch.UniformToFill };
                    preview.Freeze();
                    item.Background = preview;
                }
                item.Checked += (_, _) =>
                {
                    if (_campus == theme) return;
                    _campus = theme;
                    _config.Settings.Campus = theme.Key;
                    ApplyBackdrop();
                    SaveConfig();
                };
                parent.Children.Add(item);
            }
            Add(CampusDots, "Dot");
            Add(CampusTiles, "ScenicTile");
        }
        if (HotspotService.IsElevated)
        {
            AdminButton.Content = "已授权";
            AdminButton.IsEnabled = false;
        }
    }

    private void ApplyBackdrop()
    {
        bool light = ThemeService.Current == ThemeService.Light;
        GlassScene.SetAppearance(Scene, light ? GlassAppearance.Light : GlassAppearance.Dark);
        int i = Array.IndexOf(_campuses, _campus);
        ((RadioButton)CampusDots.Children[i]).IsChecked = true;
        ((RadioButton)CampusTiles.Children[i]).IsChecked = true;
        CampusName.Text = _campus.Name + "校区";
        Landmark.Text = _campus.Landmark;
        var background = CampusTheme.Parse(light ? _campus.Day : _campus.Night);
        var accent = CampusTheme.Parse(_campus.Accent);
        var resources = Application.Current.Resources;
        resources["WindowBase"] = Freeze(background);
        resources["CampusInk"] = Freeze(light ? accent : CampusTheme.Parse(_campus.Day));
        resources["PrimaryA"] = accent;
        resources["PrimaryB"] = Color.FromRgb((byte)(accent.R*.81), (byte)(accent.G*.81), (byte)(accent.B*.81));
        ConnectButton.Tint = accent;
        OpacitySlider.Tint = accent;
        NightShade.Opacity = light ? 0 : .29;
        BackdropImage.Source = _campus.Art;
        GroundImage.Source = _campus.Foreground;
        UpdateGroundVeil();

        // 宽窗左右补色。正常和窄窗口下仍显示完整原图。
        var art = _campus.Art;
        var sky = new TransformedBitmap(art, new ScaleTransform(18d/art.PixelWidth, 9d/art.PixelHeight));
        sky.Freeze();
        resources["CampusSky"] = new ImageBrush(sky) { Stretch = Stretch.Fill };
        SizeArt();
    }

    private void UpdateGroundVeil()
    {
        // 过渡区随标注和导航栏的实际高度布局，避免高窗的亮斑伸到正文下方。
        bool light = ThemeService.Current == ThemeService.Light;
        var background = CampusTheme.Parse(light ? _campus.Day : _campus.Night);
        double h = Math.Max(350, Ground.ActualHeight);
        var veil = new LinearGradientBrush { StartPoint = new Point(0,0), EndPoint = new Point(0,1) };
        void Tone(double position, double opacity)
        {
            var color = background;
            color.A = (byte)Math.Round(255 * opacity);
            veil.GradientStops.Add(new GradientStop(color, position));
        }
        Tone(0, light ? .05 : .29);
        Tone(48 / h, light ? .62 : .70);
        Tone(155 / h, light ? .50 : .67);
        Tone(1 - 82 / h, light ? .49 : .67);
        Tone(1, light ? .09 : .25);
        veil.Freeze();
        GroundVeil.Background = veil;
    }

    private void SelectInterval(int seconds)
    {
        Interval5.IsChecked = seconds <= 5;
        Interval10.IsChecked = seconds > 5 && seconds <= 10;
        Interval30.IsChecked = seconds > 10 && seconds <= 30;
        Interval60.IsChecked = seconds > 30;
    }

    private int SelectedInterval() =>
        Interval5.IsChecked == true ? 5
        : Interval10.IsChecked == true ? 10
        : Interval30.IsChecked == true ? 30
        : 60;

    private void ToggleAutoReconnect(object sender, RoutedEventArgs e)
    {
        _config.Settings.AutoReconnect = AutoReconnectSwitch.IsChecked == true;
        if (_monitor.IsPaused) _monitor.SetPaused(false);
        UpdatePauseButton();
        SaveConfig();
    }

    private void ToggleAutoHotspot(object sender, RoutedEventArgs e)
    {
        _config.Settings.AutoHotspot = AutoHotspotSwitch.IsChecked == true;
        if (SaveConfig() && _config.Settings.AutoHotspot)
            AddLog(new LogEntry(DateTime.Now, "信息", "已开启自动热点：认证成功后将自动共享网络"));
    }

    private void ToggleAutoStart(object sender, RoutedEventArgs e)
    {
        var enabled = AutoStartSwitch.IsChecked == true;
        var result = AutoStartService.Apply(enabled);
        if (!result.Success)
        {
            AutoStartSwitch.IsChecked = !enabled;
            MessageBox.Show($"开机启动设置失败：{result.Error}", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _config.Settings.AutoStart = enabled;
        SaveConfig();
    }

    private void IntervalChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        _config.Settings.IntervalSeconds = SelectedInterval();
        UpdateLogFooter();
        if (SaveConfig())
            AddLog(new LogEntry(DateTime.Now, "信息", $"检测间隔已改为 {SelectedInterval()} 秒"));
    }

    private void ApplyGateway(object sender, RoutedEventArgs e)
    {
        var gateway = GatewayInput.Text.Trim();
        try
        {
            PortalAuthenticator.ValidateGateway(gateway);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(ex.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _config.Settings.Gateway = gateway;
        UpdateLogFooter();
        if (SaveConfig())
            AddLog(new LogEntry(DateTime.Now, "信息", $"认证网关已设为 {gateway}"));
    }

    private bool SaveConfig()
    {
        try
        {
            _store.Save(_config);
            _opacitySaveTimer.Stop();
            _opacityPending = false;
            _monitor.UpdateConfig(_config);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            MessageBox.Show($"保存失败：{ex.Message}", "SudaLink", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    // ---------- 动作 ----------

    private void ConnectNow(object sender, RoutedEventArgs e)
    {
        _monitor.ConnectNow();
        UpdatePauseButton();
        AddLog(new LogEntry(DateTime.Now, "信息", "手动检测网络"));
    }

    private void TogglePause(object sender, RoutedEventArgs e)
    {
        if (!_config.Settings.AutoReconnect) {SetPage("Settings");return;}
        _monitor.SetPaused(!_monitor.IsPaused);
        UpdatePauseButton();
        AddLog(new LogEntry(DateTime.Now, "信息", _monitor.IsPaused ? "自动重连已暂停" : "自动重连已恢复"));
    }

    private void StartHotspot(object sender, RoutedEventArgs e) => _ = StartHotspotAsync();

    private async Task StartHotspotAsync()
    {
        if (_hotspotBusy)
            return;
        _hotspotBusy = true;
        HotspotButton.IsEnabled = false;
        HotspotStatus.Visibility = Visibility.Visible;
        HotspotStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x6C, 0x7A, 0x93));
        HotspotStatus.Text = _hotspotOn ? "正在关闭热点…" : "正在开启热点…";
        try
        {
            var result = _hotspotOn
                ? await HotspotService.TurnOffAsync(allowElevation: true)
                : await HotspotService.EnsureOnAsync(allowElevation: true);
            HotspotStatus.SetResourceReference(TextBlock.ForegroundProperty, result.Success ? "SuccessText" : "DangerText");
            HotspotStatus.Text = result.Message;
            AddLog(new LogEntry(DateTime.Now, result.Success ? "信息" : "警告", result.Message));
        }
        finally
        {
            _hotspotBusy = false;
            HotspotButton.IsEnabled = true;
            await RefreshHotspotAsync();
        }
    }

    private void RelaunchElevated(object sender, RoutedEventArgs e)
    {
        if (HotspotService.IsElevated)
        {
            AddLog(new LogEntry(DateTime.Now, "信息", "当前已是管理员权限，无需重启"));
            return;
        }

        if (!FlushPanelOpacity()) return;
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            AddLog(new LogEntry(DateTime.Now, "警告", "无法确定程序路径，请手动以管理员身份运行"));
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            AddLog(new LogEntry(DateTime.Now, "信息", "正在以管理员身份重启…"));
            ExitApplication();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            AddLog(new LogEntry(DateTime.Now, "信息", "已取消管理员授权"));
        }
        catch (Exception ex)
        {
            AddLog(new LogEntry(DateTime.Now, "警告", $"无法以管理员身份重启：{ex.Message}"));
        }
    }

    private void OpenHotspotSettings(object sender, RoutedEventArgs e) => HotspotService.OpenSystemSettings();

    private void CopyLogs(object sender, RoutedEventArgs e)
    {
        if (_logs.Count == 0)
            return;
        Clipboard.SetText(string.Join(Environment.NewLine, _logs.Reverse().Select(x => x.Display)));
    }

    private void OpenLogFolder(object sender, RoutedEventArgs e) => AppLog.OpenFolder();

    private void ClearLogs(object sender, RoutedEventArgs e) { _logs.Clear(); UpdateLogFooter(); }

    // ---------- 窗口 ----------

    private void MinimizeWindow(object sender, RoutedEventArgs e) => CollapseToBackground();

    private void MaximizeWindow(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>点叉就是退出。想留在后台请用最小化（或托盘菜单）。</summary>
    private void CloseWindow(object sender, RoutedEventArgs e) => ExitApplication();

    /// <summary>
    /// 收起到托盘。托盘图标是唯一入口，图标没建起来时必须退化为缩到任务栏，
    /// 否则用户既看不到窗口也看不到图标。
    /// </summary>
    private void CollapseToBackground()
    {
        if (_tray is not null)
        {
            Hide();
            ShowInTaskbar = false;
            ShowTrayHintOnce();
        }
        else
        {
            WindowState = WindowState.Minimized;
            ShowInTaskbar = true;
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested)
            return;

        // 正常关闭：交给 WPF 走完 Closed，Cleanup 在 OnWindowClosed 里做
        _exitRequested = true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        const int WM_RESPAWN_SHELL = 0x8000 + 7;

        if (msg == WM_HOTKEY && wParam.ToInt32() == HotKeyId)
        {
            ShowFromTray();
            handled = true;
            return IntPtr.Zero;
        }

        // 维护用：由本进程（普通权限）拉起 explorer，修复高权限 Explorer 导致托盘注册失败
        if (msg == WM_RESPAWN_SHELL)
        {
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
            }

            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void ShowTrayHintOnce()
    {
        if (_trayHintShown)
            return;
        _trayHintShown = true;
        _tray?.ShowHint("SudaLink 仍在后台运行",
            "单击图标打开窗口，右键可暂停重连或退出。");
    }

    private void ExitApplication()
    {
        _exitRequested = true;
        Cleanup();
        Application.Current.Shutdown();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_exitRequested)
            Cleanup();
        else
            Application.Current.Shutdown();
    }

    private void Cleanup()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
                UnregisterHotKey(handle, HotKeyId);
        }
        catch (InvalidOperationException)
        {
        }
        if (_cleanedUp)
            return;
        _cleanedUp = true;
        FlushPanelOpacity();
        HotspotService.StateChanged -= OnHotspotStateChanged;
        _metricsTimer?.Stop();
        _monitor.Dispose();
        _tray?.Dispose();
        _tray = null;
    }

    private void UpdateLogFooter() =>
        LogsFooter.Text = $"网关 {_config.Settings.Gateway} · 每 {_config.Settings.IntervalSeconds} 秒检测 · 共 {_logs.Count} 条记录";

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>状态色由状态点+光晕表达；玻璃卡片本身不染色，保持 Regular 材质可读性。</summary>
    private void AnimateGlow(Color target)
    {
        StatusHalo.Fill = Freeze(target);
    }
}