using System.Net;
using System.Reflection;
using SudaLink;
internal sealed class WaitingChecks(bool redirect) : HttpMessageHandler
{
    int posts;
    bool released;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if(req.Method==HttpMethod.Post)
        {
            posts++;
            var result=new HttpResponseMessage(redirect? HttpStatusCode.Found:HttpStatusCode.OK)
                {Content=new StringContent(redirect?"":"登录成功")};
            if(redirect)result.Headers.Location=new Uri("/3.htm?RetCode=2",UriKind.Relative);
            return Task.FromResult(result);
        }
        bool portal=req.RequestUri!.Host=="10.9.1.3";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(portal?
        (posts==0?"DDDDD upass":"注销页"):released?"Microsoft Connect Test":"blocked")});
    }
    public static void Run(bool redirect)
    {
        var fake=new WaitingChecks(redirect);
        var auth=new PortalAuthenticator();
        foreach(var field in new[]{"_portalClient","_internetClient"}){
            var info=typeof(PortalAuthenticator).GetField(field,BindingFlags.Instance|BindingFlags.NonPublic)!;
            ((HttpClient)info.GetValue(auth)!).Dispose();
            info.SetValue(auth,new HttpClient(fake,false));
        }
        var config=new AppConfig();
        var a=new Account{Username="test-a@cucc"};
        var b=new Account{Username="test-b"};
        config.Accounts=[a,b];config.CurrentAccountId=a.Id;
        using var monitor=new NetworkMonitor(config,auth);
        using var signal=new AutoResetEvent(false);
        int waiting=0;
        bool ok=false;
        monitor.StatusChanged+=s=>{
            if(s.NextCheckSeconds!=null)return;
            if(s.Status==ConnectionStatus.AwaitingInternet){
                waiting++;
                if(waiting==1){config.CurrentAccountId=b.Id;monitor.UpdateConfig(config);}
                if(waiting==2)fake.released=true;
                monitor.ConnectNow();
            }
            if(s.Status==ConnectionStatus.Online){
                ok=s.AccountName==a.Username && fake.posts==1 && waiting==2;
                signal.Set();
            }
        };
        monitor.Start();
        if(!signal.WaitOne(TimeSpan.FromSeconds(22))||!ok)throw new Exception($"posts={fake.posts}, waiting={waiting}");
    }
}
