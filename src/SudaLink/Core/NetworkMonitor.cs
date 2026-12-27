namespace SudaLink;

public sealed class NetworkMonitor : IDisposable
{
    private readonly PortalAuthenticator _authenticator;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _configLock = new(1, 1);
    private AppConfig _config;
    private Task? _worker;
    private int _forceLogin;
    private string? _pending, _session, _gateway;
    private bool _confirmed;
    private int _signedOut;
    private string? _retrySame;
    private static AppConfig Snapshot(AppConfig c) => new() { Accounts=c.Accounts.Select(x=>x.Clone()).ToList(),CurrentAccountId=c.CurrentAccountId, Settings=c.Settings.Clone() };

    private bool _paused;
    private int _failureCount;
    private ConnectionStatus? _lastStatus;
    private bool _wasOnline;
    private string? _lastHotspotNote;

    public NetworkMonitor(AppConfig config, PortalAuthenticator authenticator)
    {
        _config = Snapshot(config);
        _authenticator = authenticator;
    }

    public event Action<NetworkSnapshot>? StatusChanged;
    public event Action<LogEntry>? LogReceived;
    public bool IsPaused => _paused;

    public void Start()
    {
        if (_worker is not null)
            return;
        _worker = Task.Run(RunAsync);
        Log("网络守护已启动");
    }

    public void UpdateConfig(AppConfig config)
    {
        var old=_config.Settings;
        var changed=old.IntervalSeconds!=config.Settings.IntervalSeconds || old.Gateway!=config.Settings.Gateway || old.AutoReconnect!=config.Settings.AutoReconnect;
        _configLock.Wait();
        try { _config = Snapshot(config); }
        finally { _configLock.Release(); }
        if(changed) Wake();
    }

    public void ConnectNow()
    {
        Interlocked.Exchange(ref _forceLogin,1);
        _paused = false;
        Wake();
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        Wake();
    }

    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RunAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            var delay = 10;
            try
            {
                var config = await GetConfigAsync();
                var force = Interlocked.Exchange(ref _forceLogin,0)==1;
                if(_gateway!=config.Settings.Gateway){_pending=_session=_retrySame=null;_gateway=config.Settings.Gateway;}

                if (_paused)
                {
                    Publish(new NetworkSnapshot(ConnectionStatus.Paused,
                        "已停止自动检测，点击「立即连接」可手动重试", DateTime.Now));
                    delay = config.Settings.IntervalSeconds;
                }
                else
                {
                    // 已联网时不必反复提示“检测中”，避免状态文案闪烁
                    if (_pending is null && _lastStatus != ConnectionStatus.Online)
                        Publish(new NetworkSnapshot(ConnectionStatus.Checking, "正在检测网络连接", DateTime.Now));
                    var online = await _authenticator.CheckInternetAsync(_cancellation.Token);
                    if (online)
                    {
                        if (_pending!=null) _session=_pending;
                        _pending=_retrySame=null;
                        _failureCount = 0;
                        Publish(new NetworkSnapshot(ConnectionStatus.Online, "网络连接正常", DateTime.Now,
                            _session));
                        if (!_wasOnline && config.Settings.AutoHotspot)
                        {
                            Log("网络已恢复，正在开启移动热点");
                            var hotspot = await HotspotService.EnsureOnAsync(_cancellation.Token);
                            LogHotspot(hotspot);
                        }
                        _wasOnline = true;
                        delay = config.Settings.IntervalSeconds;
                    }
                    else
                    {
                        _wasOnline = false;
                        if (_pending!=null)
                        {
                            var evidence=await _authenticator.ReadSessionAsync(config.Settings.Gateway,_cancellation.Token);
                            if(evidence==true)_confirmed=true;
                            _signedOut=evidence==false?_signedOut+1:0;
                            if(_signedOut>=2){
                                _retrySame=_pending;
                                _pending=_session=null;
                                Publish(new NetworkSnapshot(ConnectionStatus.Offline,"已复核网关登录页，等待下轮重连",DateTime.Now));
                                delay=config.Settings.IntervalSeconds;
                            }else delay=ShowPending();
                        }
                        else if (!config.Settings.AutoReconnect && !force)
                        {
                            Publish(new NetworkSnapshot(ConnectionStatus.Offline, "当前未联网，自动重连已关闭", DateTime.Now));
                            delay = config.Settings.IntervalSeconds;
                        }
                        else
                        {
                            delay = await TryLoginAsync(config);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (ArgumentException ex)
            {
                _failureCount++;
                Publish(new NetworkSnapshot(ConnectionStatus.Failed, ex.Message, DateTime.Now));
                Log(ex.Message, "错误");
                delay = Backoff(10);
            }
            catch (Exception ex)
            {
                _failureCount++;
                Publish(new NetworkSnapshot(ConnectionStatus.Failed, "网络检测出现异常，将自动恢复", DateTime.Now));
                Log($"检测异常：{ex.GetType().Name}，将稍后重试", "错误");
                delay = Backoff(10);
            }

            Publish(new NetworkSnapshot(_lastStatus ?? ConnectionStatus.Checking,
                "等待下次检测", DateTime.Now, NextCheckSeconds: delay));
            await WaitAsync(delay);
        }
    }

    private int ShowPending(){
        Publish(new NetworkSnapshot(_confirmed ? ConnectionStatus.AwaitingInternet : ConnectionStatus.Verifying,
            _confirmed?"网关已认证，等待运营商放行。不会重复登录或换号。":"正在复核网关状态，本轮暂不换号。",DateTime.Now,_pending));
        return 15;
    }
    private int Hold(string name,bool confirmed){
        _pending=name; _confirmed=confirmed; _signedOut=0; _failureCount=0;
        Log(confirmed?"网关已认证，等待放行":"网关响应待确认，暂不更换账号");
        return ShowPending();
    }

    private async Task<int> TryLoginAsync(AppConfig config)
    {
        bool reachable;
        try
        {
            reachable = await _authenticator.IsGatewayReachableAsync(config.Settings.Gateway, _cancellation.Token);
        }
        catch (ArgumentException)
        {
            throw;
        }

        if (!reachable)
        {
            Publish(new NetworkSnapshot(ConnectionStatus.NoCampusNetwork,
                "未检测到苏大认证网关，请连接 SUDA_WIFI 或有线校园网", DateTime.Now));
            LogOnce(ConnectionStatus.NoCampusNetwork, "校园网网关不可达");
            return Math.Max(config.Settings.IntervalSeconds, 15);
        }

        var accounts = config.OrderedEnabledAccounts().Select(a => a.Clone()).ToList();
        if(_retrySame!=null) accounts=accounts.OrderByDescending(a=>a.Username==_retrySame).ToList();
        _retrySame=null;
        if (accounts.Count == 0)
        {
            Publish(new NetworkSnapshot(ConnectionStatus.Failed, "没有可用账号，请先添加并启用账号", DateTime.Now));
            LogOnce(ConnectionStatus.Failed, "没有已启用的账号");
            return Math.Max(config.Settings.IntervalSeconds, 30);
        }

        Publish(new NetworkSnapshot(ConnectionStatus.Authenticating, "正在认证校园网", DateTime.Now));
        var reasons = new List<string>();
        foreach (var account in accounts)
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            Publish(new NetworkSnapshot(ConnectionStatus.Authenticating,
                $"正在尝试 {MaskAccount(account.Username)}", DateTime.Now, account.Username));
            Log($"正在使用 {account.OperatorName} 账号 {MaskAccount(account.Username)} 登录");
            var result = await _authenticator.LoginAsync(config.Settings.Gateway, account, _cancellation.Token);
            if(result.GatewayAccepted || result.Pending) return Hold(account.Username,result.GatewayAccepted);
            if (result.Success)
            {
                await Task.Delay(800, _cancellation.Token);
                if (await _authenticator.CheckInternetAsync(_cancellation.Token))
                {
                    _failureCount = 0;
                    _session=account.Username;
                    _wasOnline = true;
                    Publish(new NetworkSnapshot(ConnectionStatus.Online, "认证成功，网络已连接", DateTime.Now,
                        account.Username));
                    Log($"认证成功：{MaskAccount(account.Username)}");
                    if (config.Settings.AutoHotspot)
                    {
                        var hotspot = await HotspotService.EnsureOnAsync(_cancellation.Token);
                        LogHotspot(hotspot);
                    }
                    return config.Settings.IntervalSeconds;
                }
                return Hold(account.Username,true);
            }
            else
            {
                reasons.Add(result.Message);
                Log($"账号 {MaskAccount(account.Username)} 登录失败：{result.Message}", "警告");
            }
        }

        _failureCount++;
        var reason = reasons.LastOrDefault() ?? "全部账号尝试失败";
        Publish(new NetworkSnapshot(ConnectionStatus.Failed, reason, DateTime.Now));
        return Backoff(config.Settings.IntervalSeconds);
    }

    private async Task<AppConfig> GetConfigAsync()
    {
        await _configLock.WaitAsync(_cancellation.Token);
        try { return _config; }
        finally { _configLock.Release(); }
    }

    private int Backoff(int baseSeconds)
    {
        var exponent = Math.Min(Math.Max(_failureCount - 1, 0), 4);
        return Math.Min(120, Math.Max(baseSeconds, 5) * (int)Math.Pow(2, exponent));
    }

    private async Task WaitAsync(int seconds)
    {
        await _wake.WaitAsync(TimeSpan.FromSeconds(seconds),_cancellation.Token);
    }

    private void Publish(NetworkSnapshot snapshot)
    {
        _lastStatus = snapshot.Status;
        StatusChanged?.Invoke(snapshot);
    }

    private void LogOnce(ConnectionStatus status, string message)
    {
        if (_lastStatus != status)
            Log(message, "警告");
    }

    private void Log(string message, string level = "信息") =>
        LogReceived?.Invoke(new LogEntry(DateTime.Now, level, message));

    /// <summary>同一条热点提示只记一次，避免每次轮询都刷屏。</summary>
    private void LogHotspot(HotspotResult result)
    {
        if (string.Equals(result.Message, _lastHotspotNote, StringComparison.Ordinal))
            return;
        _lastHotspotNote = result.Message;
        Log(result.Message, result.Success ? "信息" : "警告");
    }

    private static string MaskAccount(string username)
    {
        var at = username.IndexOf('@');
        var suffix = at >= 0 ? username[at..] : string.Empty;
        var name = at >= 0 ? username[..at] : username;
        if (name.Length <= 4)
            return new string('*', name.Length) + suffix;
        return name[..2] + new string('*', name.Length - 4) + name[^2..] + suffix;
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        Wake();
        _authenticator.Dispose();
        _wake.Dispose();
        _configLock.Dispose();
        _cancellation.Dispose();
    }
}
