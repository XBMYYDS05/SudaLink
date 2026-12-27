using SudaLink;

var tests = new (string Name, Action Run)[]
{
    ("校区主题、旧版默认值与配置备份", TestCampusThemes),
    ("面板不透明度边界、旧值和保存回读", TestPanelOpacity),
    ("成功正文慢放行", () => WaitingChecks.Run(false)),
    ("302 注销页慢放行", () => WaitingChecks.Run(true)),
    ("旧配置迁移与密码加密", TestLegacyMigration),
    ("网关成功响应解析", TestSuccessResponses),
    ("网关失败响应解析", TestFailureResponses),
    ("网关 302 跳转判定", TestRedirectEvaluation),
    ("当前账号优先顺序", TestAccountOrdering),
    ("私有网关地址校验", TestGatewayValidation),
    ("运营商后缀与显示", TestCarriers)
};

var failed = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} tests passed");
return failed == 0 ? 0 : 1;

static void TestLegacyMigration()
{
    var directory = Path.Combine(Path.GetTempPath(), "SudaLink.Tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        File.WriteAllLines(Path.Combine(directory, "accounts.txt"), ["2330000001@zgyd|secret-one", "2330000002|secret-two"]);
        File.WriteAllText(Path.Combine(directory, "current.txt"), "2330000002");
        File.WriteAllLines(Path.Combine(directory, "settings.txt"),
            ["AutoReconnect=True", "AutoHotspot=True", "AutoStart=False", "Interval=10", "Gateway=10.9.1.3"]);
        var store = new ConfigStore(directory);
        var loaded = store.Load();
        Assert(loaded.Migrated, "未识别旧配置");
        Assert(loaded.Config.Accounts.Count == 2, "账号数量错误");
        Assert(loaded.Config.CurrentAccount?.Username == "2330000002", "当前账号迁移错误");
        Assert(loaded.Config.Settings.IntervalSeconds == 10 && loaded.Config.Settings.AutoHotspot, "设置迁移错误");
        store.Save(loaded.Config);
        Assert(Path.GetFileName(store.ConfigPath) == "sudalink.json", "配置文件未改名");
        var json = File.ReadAllText(store.ConfigPath);
        Assert(!json.Contains("secret-one") && !json.Contains("secret-two"), "新配置仍包含明文密码");
        var reloaded = new ConfigStore(directory).Load().Config;
        Assert(reloaded.Accounts[0].Password == "secret-one" && reloaded.Accounts[1].Password == "secret-two", "加密密码无法正确还原");
    }
    finally
    {
        Directory.Delete(directory, true);
    }
}

static void TestSuccessResponses()
{
    Assert(PortalAuthenticator.ParseLoginResponse("dr1003({\"result\":1,\"msg\":\"success\"})").Success, "JSONP 成功响应未识别");
    Assert(PortalAuthenticator.ParseLoginResponse("<script>Dr.COMWebLoginID_3=1;</script>").Success, "Dr.COM 成功响应未识别");
    Assert(PortalAuthenticator.ParseLoginResponse("您已经成功登录。").Success, "中文成功响应未识别");
}

static void TestFailureResponses()
{
    Assert(!PortalAuthenticator.ParseLoginResponse("password error").Success, "密码错误未识别");
    Assert(PortalAuthenticator.ParseLoginResponse("password error").Message.Contains("密码"), "密码错误提示不准确");
    Assert(PortalAuthenticator.ParseLoginResponse("dr1003({\"result\":0,\"msg\":\"账号欠费\"})").Message.Contains("欠费"), "欠费提示不准确");
    Assert(PortalAuthenticator.ParseLoginResponse("Dr.COMWebLoginID_3=0;Msg=05;").Message.Contains("密码"), "Msg 错误码未映射");
    Assert(!PortalAuthenticator.ParseLoginResponse(string.Empty).Success, "空响应不应成功");
}

static void TestRedirectEvaluation()
{
    // Dr.COM 认证通过（或本机已在线）时会 302 到结果页，正文为空 —— 这不能算失败
    Assert(PortalAuthenticator.EvaluateLoginResponse(302, string.Empty, internetReachable: true).Success,
        "302 + 能上网 应判定成功");

    var offline = PortalAuthenticator.EvaluateLoginResponse(302, string.Empty, internetReachable: false);
    Assert(!offline.Success && offline.Message.Contains("跳转"), "302 + 不能上网 应明确提示跳转后未放行");

    Assert(PortalAuthenticator.EvaluateLoginResponse(200, "dr1003({\"result\":1})", false).Success,
        "成功正文即使未联网也应判定成功");

    var serverError = PortalAuthenticator.EvaluateLoginResponse(500, string.Empty, false);
    Assert(!serverError.Success && serverError.Message.Contains("500"), "5xx 应提示具体状态码");

    var wrongPassword = PortalAuthenticator.EvaluateLoginResponse(200, "password error", false);
    Assert(!wrongPassword.Success && wrongPassword.Message.Contains("密码"), "普通失败应保留具体原因");

    // 网关用 RetCode=2 表达"本机已在线"，但若实际仍上不了网，提示要说得更准
    var alreadyOnline = PortalAuthenticator.EvaluateLoginResponse(302, string.Empty, false, retCode: 2);
    Assert(!alreadyOnline.Success && alreadyOnline.Message.Contains("已在线"), "RetCode=2 应提示本机已在线");

    // 302 的跳转地址要进提示，方便定位网关到底把人跳去了哪
    var withLocation = PortalAuthenticator.EvaluateLoginResponse(302, string.Empty, false,
        location: new Uri("http://10.9.1.3/3.htm?RetCode=2"));
    Assert(withLocation.Message.Contains("/3.htm"), "302 提示应带跳转路径");

    // 已认证等放行是独立状态：不是成功，也不是普通失败，守护循环据此不换账号
    var accepted = AuthResult.AcceptedButOffline("等待放行");
    Assert(!accepted.Success && accepted.GatewayAccepted, "AcceptedButOffline 应标记 GatewayAccepted");
    Assert(!AuthResult.Fail("x").GatewayAccepted, "普通失败不应标记 GatewayAccepted");
}

static void TestAccountOrdering()
{
    var first = new Account { Username = "first", Enabled = true };
    var second = new Account { Username = "second", Enabled = true };
    var disabled = new Account { Username = "disabled", Enabled = false };
    var config = new AppConfig { Accounts = [first, second, disabled], CurrentAccountId = second.Id };
    var ordered = config.OrderedEnabledAccounts().ToArray();
    Assert(ordered.Length == 2 && ordered[0] == second && ordered[1] == first, "账号尝试顺序错误");
}

static void TestGatewayValidation()
{
    PortalAuthenticator.ValidateGateway("10.9.1.3");
    PortalAuthenticator.ValidateGateway("192.168.1.1");
    Assert(Throws(() => PortalAuthenticator.ValidateGateway("8.8.8.8")), "公网网关不应通过校验");
    Assert(Throws(() => PortalAuthenticator.ValidateGateway("example.com")), "域名网关不应通过校验");
    Assert(Throws(() => PortalAuthenticator.ValidateGateway("not-an-ip")), "非法地址不应通过校验");
}

static void TestCarriers()
{
    var account = new Account();
    account.SetLogin("2330000001", "移动");
    Assert(account.Username == "2330000001@zgyd", "移动后缀错误");
    Assert(account.Number == "2330000001" && account.CarrierName == "移动", "学号或运营商显示错误");

    account.SetLogin("2330000002", "校园网");
    Assert(account.Username == "2330000002", "校园网不应带后缀");

    account.SetLogin("2330000003", "电信");
    Assert(account.CarrierName == "电信", "电信后缀解析错误");

    Assert(new Account { Username = "2330000004@cucc" }.CarrierName == "联通", "联通后缀解析错误");
    Assert(new Account { Username = "2330000005@unknown" }.CarrierName == "校园网", "未知后缀应回落到校园网");
}

static bool Throws(Action action)
{
    try { action(); return false; }
    catch (ArgumentException) { return true; }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
static void TestCampusThemes()
{
    string directory = Directory.CreateTempSubdirectory("SudaLink-Theme-").FullName;
    try
    {
        var store = new ConfigStore(directory);
        File.WriteAllText(store.ConfigPath, """{"Settings":{"Theme":"Dark","PanelOpacity":92,"AutoReconnect":false,"IntervalSeconds":30}}""");
        var config = store.Load().Config;
        Assert(config.Settings.Campus=="Dushu","升级时默认校区错误");
        foreach (var campus in new[] {"Dushu","Tianci","Yangcheng","Future"})
        {
            config.Settings.Campus = campus;
            store.Save(config);
            var saved = new ConfigStore(directory).Load().Config.Settings;
            Assert(saved.Campus == campus && saved.Clone().Campus == campus,"主题保存失败");
            Assert(!saved.AutoReconnect && saved.IntervalSeconds==30 && saved.PanelOpacity==92 && saved.Theme=="Dark","切换主题影响了其他设置");
        }
        Assert(File.ReadAllText(store.ConfigPath + ".bak").Contains("Yangcheng"),"未保留上一份配置");
        File.WriteAllText(store.ConfigPath, """{"Settings":{"Campus":"unknown","PanelOpacity":30}}""");
        var old = store.Load().Config.Settings;
        Assert(old.Campus=="Dushu" && old.PanelOpacity==30, "未知主题回退或透明度范围错误");
    }
    finally { Directory.Delete(directory,true); }
}

static void TestPanelOpacity()
{
    string directory = Directory.CreateTempSubdirectory("SudaLink-Opacity-").FullName;
    try
    {
        var store = new ConfigStore(directory);
        Assert(store.Load().Config.Settings.PanelOpacity == 68, "新配置默认值错误");
        foreach (var (input, expected) in new[] { (-1,20), (20,20), (46,46), (78,78), (88,88), (100,100), (101,100) })
        {
            File.WriteAllText(store.ConfigPath, $$"""{"Settings":{"PanelOpacity":{{input}}, "Theme":"Dark","Campus":"Future"} }""");
            var config = store.Load().Config;
            Assert(config.Settings.PanelOpacity == expected, $"读取 {input} 后范围不正确");
            config.Settings.PanelOpacity = input;
            store.Save(config);
            var saved = new ConfigStore(directory).Load().Config.Settings;
            Assert(saved.PanelOpacity == expected && saved.Campus == "Future" && saved.Theme == "Dark",
                $"保存 {input} 后外观设置异常");
        }
    }
    finally { Directory.Delete(directory, true); }
}
