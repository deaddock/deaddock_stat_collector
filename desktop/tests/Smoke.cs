using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class Smoke
{
    private const string MissingSalts = "{\"error\":\"Match salts not found in Clickhouse and Steam fallback is disabled\"}";
    private const string MissingMatch = "{\"error\":\"No matches found\"}";

    private sealed class Requests : HttpMessageHandler
    {
        internal readonly Queue<HttpResponseMessage> Replies = new Queue<HttpResponseMessage>();
        internal readonly List<string> Actions = new List<string>();
        internal string Payload;
        internal string UserAgent;
        internal Action<int> OnRequest;

        internal Requests Add(int status, string body)
        {
            Replies.Enqueue(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
            if (status == 206) Replies.Last().Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0,3,100);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Actions.Add(request.Method + " " + request.RequestUri.PathAndQuery);
            if (OnRequest != null) OnRequest(Actions.Count);
            UserAgent = request.Headers.UserAgent.ToString();
            if (request.Content != null) Payload = await request.Content.ReadAsStringAsync();
            return Replies.Dequeue();
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static MatchResult Run(Requests fixture, MatchCandidate candidate, bool active = true)
    {
        using (var api = new DeadlockApi(fixture))
        {
            var result = api.Process(candidate, () => active, CancellationToken.None).GetAwaiter().GetResult();
            Require(fixture.Replies.Count == 0, "Unhandled fixture response");
            return result;
        }
    }

    private static byte[] HistoryFrame(bool request, byte job, byte[] body)
    {
        return new byte[] { (byte)(request ? 0x98 : 0x99),0x23,0,0x80,9,0,0,0,
            (byte)(request ? 81 : 89),job,0,0,0,0,0,0,0 }.Concat(body).ToArray();
    }

    private static void CheckGamePage()
    {
        var decoder = new PageHistory();
        byte[] row = {8,123,16,15,32,128,164,167,218,6,40,0,48,0,152,1,1,160,1,4};
        var reply = HistoryFrame(false,7,new byte[]{8,1,26,(byte)row.Length}.Concat(row).ToArray());
        var other = HistoryFrame(true,7,new byte[]{8,44});
        var own = HistoryFrame(true,7,new byte[]{8,42});
        decoder.Begin(42,11);
        decoder.Extract(reply,reply.Length);
        decoder.Extract(other,other.Length);
        Require(decoder.OwnPageRequests == 0, "Ignore page activity for another account");
        Require(decoder.Found.Count==0,"Another profile must never supply candidates");
        decoder.Extract(own,own.Length);
        decoder.Extract(own,own.Length);
        Require(decoder.OwnPageRequests == 1, "Repeated reads of the same request do not extend fast scanning");
        Require(decoder.Found.Count==1 && decoder.Found[123].Outcome=="승리" && decoder.Found[123].Mode=="Street Brawl","Discover unindexed match from a correlated history page");
        decoder.Begin(42,12);
        decoder.Extract(reply,reply.Length);
        Require(decoder.Found.Count==0,"Never reuse a request from an earlier game session");
        var payload=new List<byte> {8,1};
        for(byte id=10;id<=12;id++)
        {
            row[1]=id;
            payload.Add(26); payload.Add((byte)row.Length); payload.AddRange(row);
        }
        var anchors=new Dictionary<long,PageMatch>();
        long start=128L*36 + 128L*128*39 + 128L*128*128*90 + 128L*128*128*128*6;
        anchors[10]=new PageMatch { Hero=15, Start=start };
        anchors[11]=new PageMatch { Hero=16, Start=start };
        decoder.Known=anchors;
        decoder.Extract(payload.ToArray(),payload.Count);
        Require(decoder.Found.Count==0,"Do not claim another player's unframed history");
        anchors[11].Hero=15;
        decoder.Extract(payload.ToArray(),payload.Count);
        Require(decoder.Found.ContainsKey(12),"Find a previously unknown match on an attributed page");
        for(int n=0;n<=reply.Length;n++) decoder.Extract(reply,n);
    }

    private static void VerifyMatchEnd()
    {
        string log = Path.GetTempFileName();
        try
        {
            var tail = new MatchEndLog();
            var now = new DateTime(2026,12,9,0,41,11);
            File.WriteAllText(log,"12/09 00:08:21 [SteamNetSockets] Received Steam datagram ticket for server steamid:123 vport -1. match_id=150847555\n");
            Require(tail.Poll(log,now).Count==0,"A server ticket alone cannot signal match end");
            File.AppendAllText(log,"12/09 00:41:11 [GCClient] Recv msg 9113 (k_EMsgClientToGCGetMatchHistoryResponse), 3405 bytes\n");
            Require(tail.Poll(log,now).Count==0 && tail.LastHistoryResponse==now,"History response activates fast scanning without reporting a match end");
            File.AppendAllText(log,"12/09 00:41:11 OnGameStateChanged: Post");
            Require(tail.Poll(log,now).Count==0,"Wait for the entire log line");
            File.AppendAllText(log,"Game (8)\n12/09 00:41:12 OnGameStateChanged: PostGame (8)\n");
            Require(tail.Poll(log,now).SequenceEqual(new long[]{150847555}),"Report the completed match only once");
            Require(new MatchEndLog().Poll(log,now.AddHours(1)).Count==0,"Ignore historical completions at launch");
        }
        finally { File.Delete(log); }
    }

    private static void VerifyMemorySwitch(string folder)
    {
        string settings = Path.Combine(folder, "memory-settings");
        Require(Statcollector.LoadMemorySetting(settings), "New installation starts enabled");
        File.WriteAllText(Path.Combine(settings, "live-replay.setting"), "0");
        Require(!Statcollector.LoadMemorySetting(settings), "Explicit OFF survives restart");
        File.Delete(Path.Combine(settings, "live-replay.setting"));
        Require(!Statcollector.LoadMemorySetting(settings), "Legacy absent marker preserves OFF");
        File.Delete(Path.Combine(settings, "live-replay.setting"));
        File.WriteAllText(Path.Combine(settings, "live-replay.enabled"), "1");
        Require(Statcollector.LoadMemorySetting(settings), "Legacy enabled setting migrates");
        File.Delete(Path.Combine(settings, "live-replay.enabled"));
        File.Delete(Path.Combine(settings, "live-replay.setting"));
        Directory.Delete(settings);

        var access = new LiveMemoryAccess();
        access.SetEnabled(true);
        object first = access.Session;
        using (var started = new ManualResetEventSlim())
        using (var closed = new ManualResetEventSlim())
        {
            var scan = Task.Run(() => access.Scan(first, () => true, active => {
                started.Set();
                Require(SpinWait.SpinUntil(() => !active(), 5000), "Running scan receives OFF");
                closed.Set();
                return new List<MatchCandidate>();
            }));
            Require(started.Wait(5000), "Enabled scan started");
            var reader = new LiveReplay();
            var empty = reader.ScanKeysAsync(access, first, new string[0], new HashSet<long>(),
                () => { throw new Exception("Empty key scan reached memory access"); }, CancellationToken.None);
            Require(empty.IsCompleted && empty.Result.Count == 0 && !scan.IsCompleted &&
                reader.Status == "조회 키가 필요한 경기 대기", "No key targets must return while the other scan holds the lock");
            Console.WriteLine("Empty key scan completed synchronously while the page scan lock was held.");
            access.SetEnabled(false);
            Require(closed.IsSet, "OFF waits for the reader to exit");
            scan.GetAwaiter().GetResult();
        }
        Func<Func<bool>,List<MatchCandidate>> unexpected = active => { throw new Exception("Disabled scan reached reader"); };
        access.Scan(access.Session, () => true, unexpected);
        access.SetEnabled(true);
        access.Scan(first, () => true, unexpected);
        Console.WriteLine("Memory switch: new/legacy settings, in-flight stop and stale scan rejection passed.");
    }

    private static void VerifyDailyUpdates()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dd-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var start = new DateTime(2026,12,10,23,55,0,DateTimeKind.Utc);
        Func<string,string> release = tag => "[{\"tag_name\":\"" + tag + "\",\"draft\":false,\"prerelease\":false}]";
        var first = new Requests().Add(200,release("v0.1.9"));
        first.Replies.Peek().Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"first\"");
        try
        {
            var betaFeed = new Requests().Add(200, "[" + release("v0.1.0-beta.1").Trim('[',']').Replace("prerelease\":false","prerelease\":true") + "," + release("v2026.12.10").Trim('[',']') + "]")
                .Add(200,release("v0.1.0"));
            using (var updates = new ReleaseUpdates(directory,betaFeed))
            {
                Require(!updates.CheckAsync(start.AddDays(-2),CancellationToken.None).Result && updates.Confirmed && updates.Available==null,"First beta ignores old date releases");
                Require(updates.CheckAsync(start.AddDays(-1),CancellationToken.None).Result && updates.Available=="v0.1.0","Stable release supersedes its beta");
            }
            File.Delete(Path.Combine(directory, "release-check-beta-semver.txt"));
            var publicBetas = new Requests().Add(200, release("v0.1.0-beta.10")).Add(200, release("v0.1.0-beta.2"));
            using (var updates = new ReleaseUpdates(directory, publicBetas))
            {
                Require(updates.CheckAsync(start.AddHours(-4), CancellationToken.None, true).Result && updates.Available == "v0.1.0-beta.10", "Manual check inside daily window finds later numeric beta");
                Require(!updates.CheckAsync(start.AddHours(-3), CancellationToken.None, true).Result && updates.Available == null, "Older beta hidden");
            }
            File.Delete(Path.Combine(directory, "release-check-beta-semver.txt"));
            using (var updates = new ReleaseUpdates(directory, first))
                Require(updates.CheckAsync(start,CancellationToken.None).Result && first.Actions.Count == 1,
                    "First stable newer version announced");
            var next = new Requests().Add(304,"").Add(200,release("v0.1.9"))
                .Add(200,release("v0.1.10")).Add(503,"").Add(200,release("v9999.1.1").Replace("prerelease\":false","prerelease\":true"))
                .Add(200,release("v9999.1.1").Replace("draft\":false","draft\":true")).Add(200,release(ReleaseUpdates.CurrentTag))
                .Add(200,release("v0.0.9"));
            using (var updates = new ReleaseUpdates(directory,next))
            {
                Func<DateTime,bool> check = now => updates.CheckAsync(now,CancellationToken.None).Result;
                Require(!check(start.AddMinutes(10)) && !check(start.AddHours(24).AddSeconds(-1)) &&
                    next.Actions.Count == 0 && updates.Available == "v0.1.9","Restart and midnight reuse cached update");
                Require(!check(start.AddDays(1)) && updates.Confirmed && !check(start.AddDays(2)), "304 and repeated tag are silent");
                Require(check(start.AddDays(3)) && updates.Available=="v0.1.10","Numeric revision increases");
                Require(!check(start.AddDays(4)) && !updates.Confirmed && !check(start.AddDays(4).AddHours(2)) && next.Actions.Count==4,"Failed check consumes daily budget");
                Require(!check(start.AddDays(5)) && !check(start.AddDays(6)) && updates.Available==null,"Skip prereleases and drafts");
                Require(!check(start.AddDays(7)) && !check(start.AddDays(8)) && updates.Available==null && next.Replies.Count==0,"Installed and older releases hidden");
            }
            Console.WriteLine("Daily release checks: restart, 24-hour limit, 304, repeated tags, offline, stable-only and numeric revisions passed.");
        }
        finally { File.Delete(Path.Combine(directory,"release-check-beta-semver.txt")); Directory.Delete(directory); }
    }

    private static void CheckGameLaunch()
    {
        const string steam = @"C:\Program Files (x86)\Steam\steam.exe";
        var request = SteamLaunchOptions.Request(steam);
        Require(request.FileName == steam && !request.UseShellExecute, "Launch through the installed Steam executable");
        Require(request.Arguments == "steam://run/1422450//-condebug", "Pass only the per-launch Deadlock flag");
    }

    private static void CheckListTraffic()
    {
        var now = new DateTime(2026,12,12,0,0,0,DateTimeKind.Utc);
        var start = now;
        var requests = new Requests();
        for (int i=0;i<720;i++) requests.Add(200,"{\"listed\":[]}");
        string path = Path.GetTempFileName();
        try {
            // Restart every hour: both the next request and per-match retry must survive.
            for (int hour=0;hour<24;hour++) {
                using (var site = new SiteRecords(requests,()=>now)) {
                    site.OpenCache(path);
                    for (int tick=0;tick<240;tick++,now=now.AddSeconds(15))
                        site.CheckList(42,new long[]{1,2,3},CancellationToken.None).Wait();
                    Require(site.Flush(),"Persist list retry schedule");
                }
            }
            Require(requests.Actions.Count==52,"24-hour list traffic with hourly restart: 720 -> 52");
            Require(requests.UserAgent=="deaddockStatcollector/"+ReleaseUpdates.CurrentTag.TrimStart('v'),"Versioned collector User-Agent");
            Console.WriteLine("24h, 3 unresolved matches, hourly restart: old=720 requests, new="+requests.Actions.Count+" (92.78% reduction).");
            now=now.AddMinutes(2);
            using (var stale = new SiteRecords(new Requests().Add(502,"{}"),()=>now)) {
                stale.OpenCache(path); stale.CurrentAccount=()=>42;
                Require(!stale.AllowsUpload(1,CancellationToken.None).Result,"Expired list absence must not authorize an upload");
            }
            var fresh = new Requests().Add(200,"{\"listed\":[]}").Add(200,"{\"listed\":[]}").Add(200,"{\"listed\":[\"4\"]}");
            now=now.AddMinutes(2);
            using (var site = new SiteRecords(fresh,()=>now)) {
                site.OpenCache(path);
                site.CurrentAccount=()=>42;
                site.RecentMatch=id=>id==4;
                site.Prioritize(4);
                site.CheckList(42,new long[]{1,2,3,4},CancellationToken.None).Wait();
                Require(fresh.Actions.Count==1 && fresh.Actions[0].EndsWith("matches=4"),"New match bypasses old retries");
                now=now.AddMinutes(2);
                site.CheckList(42,new long[]{4},CancellationToken.None).Wait();
                now=now.AddMinutes(2);
                site.CheckList(42,new long[]{4},CancellationToken.None).Wait();
                Require(site.WasListed(42,4),"Recent matches retain two-minute list checks");
            }
            foreach (int status in new[]{429,503}) {
                now=start;
                var limited=new Requests().Add(status,"{}").Add(200,"{\"listed\":[\"1\"]}");
                limited.Replies.Peek().Headers.RetryAfter=status==429
                    ? new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10))
                    : new System.Net.Http.Headers.RetryConditionHeaderValue(new DateTimeOffset(now.AddMinutes(10)));
                File.WriteAllText(path,"");
                using(var site=new SiteRecords(limited,()=>now)) {
                    site.OpenCache(path);
                    site.CheckList(42,new long[]{1},CancellationToken.None).Wait();
                }
                now=now.AddMinutes(3);
                using(var site=new SiteRecords(limited,()=>now)) {
                    site.OpenCache(path); site.RecentMatch=id=>true;
                    site.CheckList(42,new long[]{1},CancellationToken.None,true).Wait();
                    site.Check(1,CancellationToken.None).Wait();
                    Require(limited.Actions.Count==1,"Persist Retry-After across list/detail/manual/restart");
                    now=now.AddMinutes(7);
                    site.CheckList(42,new long[]{1},CancellationToken.None).Wait();
                    Require(site.WasListed(42,1),"Retry-After expires");
                }
            }
        } finally {File.Delete(path);}
    }

    private static void CheckMatchBackoff()
    {
        var start = new DateTime(2026,12,18,0,0,0,DateTimeKind.Utc);
        var now = start;
        var token = CancellationToken.None;
        var limited = new Requests().Add(429,"{}").Add(429,"{}")
            .Add(200,"{\"id\":\"3\",\"players\":[{}]}").Add(200,"{\"id\":\"4\",\"players\":[{}]}")
            .Add(200,"{\"listed\":[\"4\",\"3\"]}");
        limited.Replies.First().Headers.RetryAfter =
            new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(71));
        limited.Replies.ElementAt(1).Headers.RetryAfter =
            new System.Net.Http.Headers.RetryConditionHeaderValue(new DateTimeOffset(start.AddMinutes(10)));
        string path = Path.GetTempFileName();
        try {
            using (var site = new SiteRecords(limited,()=>now)) {
                site.OpenCache(path);
                site.CurrentAccount=()=>42;
                site.RecentMatch=id=>id==4;
                Require(site.Check(1,token).Result=="확인 보류" && site.Check(2,token).Result=="확인 보류",
                    "Two independent detail limits");
                site.Prioritize(2);
                site.Check(2,token,true,true).Wait();
                site.CheckList(42,new long[]{1,2},token,true).Wait();
                Require(!site.AllowsUpload(1,token).Result && limited.Actions.Count==2,
                    "Manual, urgent and pre-upload checks cannot bypass a limit or consume a list slot");
                site.Prioritize(4);
                Require(site.Due(3) && site.Due(4) && site.Check(3,token).Result=="반영됨" &&
                    site.Check(4,token,urgent:true).Result=="반영됨","Normal and just-ended details stay available");
                site.CheckList(42,new long[]{1,2,3,4},token,true).Wait();
                Require(limited.Actions.Count==5 && limited.Actions.Last().EndsWith("matches=4,3") &&
                    site.WasListed(42,3) && site.WasListed(42,4),"List excludes limited IDs and prioritizes a just-ended match");
                Require(site.Flush(),"Save match deadlines");
            }
            now=start.AddSeconds(70);
            var resumed = new Requests().Add(200,"{\"id\":\"1\",\"players\":[{}]}").Add(200,"{\"listed\":[\"2\"]}");
            using (var site = new SiteRecords(resumed,()=>now)) {
                site.OpenCache(path);
                Require(!site.Due(1) && !site.Due(2) && site.Due(5),"Per-match deadlines survive restart");
                now=start.AddSeconds(71);
                Require(site.Due(1) && !site.Due(2) && site.Check(1,token).Result=="반영됨",
                    "Server delay overrides normal two-minute retry");
                now=start.AddMinutes(10);
                site.CheckList(42,new long[]{2},token).Wait();
                Require(site.WasListed(42,2) && resumed.Actions.Count==2,"HTTP date expires independently");
            }
            Require(!File.ReadAllLines(path).Any(s=>s.StartsWith("match-backoff\t")),"Drop expired deadlines");
        } finally { File.Delete(path); }
        var cached = new Requests().Add(200,"{\"listed\":[]}").Add(429,"{}");
        using (var site = new SiteRecords(cached,()=>now)) {
            site.CurrentAccount=()=>42;
            site.CheckList(42,new long[]{1},token).Wait();
            Require(site.AllowsUpload(1,token).Result && !site.Due(1) && site.Due(2) && cached.Actions.Count==2,
                "A fresh list miss satisfies only the site gate during a detail limit");
            now=now.AddMinutes(2);
            Require(site.Due(1),"Missing Retry-After uses a bounded fallback");
        }
        var down = new Requests().Add(503,"{}");
        using (var site = new SiteRecords(down,()=>now)) {
            site.Check(1,token).Wait();
            site.CheckList(42,new long[]{2},token,true).Wait();
            Require(!site.Due(2) && down.Actions.Count==1,"Service downtime still protects all site endpoints");
        }
        Console.WriteLine("Detail 429: isolated deadlines, urgent match, list batching, restart and recovery passed.");
    }

    private static void CheckLimitedUploads()
    {
        var token = CancellationToken.None;
        var start = new DateTime(2026,12,18,0,0,0,DateTimeKind.Utc);
        var match = new MatchCandidate { Id=1234, Cluster=404, Metadata=4567 };
        foreach (string scenario in new[]{"missing","salts","stats","unknown","wrong-account","expired","expires-during-api","listed","bad-list","api-429"}) {
            var now = start;
            uint account = 42;
            var web = new Requests().Add(200,scenario=="listed" ? "{\"listed\":[\"1234\"]}" :
                scenario=="bad-list" ? "{}" : "{\"listed\":[]}").Add(429,"{}");
            var api = new Requests();
            if (scenario=="salts") api.Add(200,"{\"match_id\":1234}");
            else if (scenario=="api-429") api.Add(429,"{}");
            else {
                api.Add(404,MissingSalts);
                if (scenario=="stats") api.Add(200,"[{\"match_id\":1234}]");
                else if (scenario=="unknown") api.Add(503,"{}");
                else api.Add(200,"[]").Add(200,"");
            }
            using (var site = new SiteRecords(web,()=>now))
            using (var service = new DeadlockApi(api)) {
                site.CurrentAccount=()=>account;
                service.Site=site;
                site.CheckList(account,new long[]{match.Id},token).Wait();
                if (scenario=="wrong-account") account=43;
                if (scenario=="expired") now=start.AddSeconds(120);
                if (scenario=="expires-during-api") {
                    now=start.AddSeconds(119);
                    api.OnRequest=n=>{ if(n==2) now=start.AddSeconds(120); };
                }
                var result=service.Process(match,()=>true,token).Result;
                bool send=scenario=="missing";
                Require(api.Actions.Count(x=>x.StartsWith("POST"))==(send?1:0) &&
                    result==(send ? MatchResult.Sent : scenario=="salts" || scenario=="stats" ? MatchResult.Registered : MatchResult.Waiting),
                    "Limited detail, fresh account evidence and API revalidation: "+scenario);
                if (send) Require(api.Actions.Count==3 && api.Actions[0].Contains("/salts?disable_steam=true") &&
                    api.Actions[1].Contains("/metadata?match_ids=1234&") && api.Actions[2]=="POST /v1/matches/salts" &&
                    web.Actions.Count==2,"A limited detail never substitutes for either API read");
            }
        }
        foreach (bool registered in new[]{true,false}) {
            var now=start;
            var web=new Requests().Add(429,"{}").Add(404,"{\"error\":\"공개된 Deadlock 정보를 찾을 수 없습니다.\"}");
            web.Replies.Peek().Headers.RetryAfter=new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(71));
            var api=new Requests().Add(404,MissingSalts).Add(200,"[]");
            if (registered) api.Add(200,"{\"match_id\":1234}");
            else api.Add(404,MissingSalts).Add(200,"[]").Add(200,"");
            using (var site=new SiteRecords(web,()=>now))
            using (var service=new DeadlockApi(api)) {
                site.CurrentAccount=()=>42;
                service.Site=site;
                for(int i=0;i<71;i+=15) {
                    now=start.AddSeconds(i);
                    site.Prioritize(match.Id);
                    Require(service.Process(match,()=>true,token).Result==MatchResult.Waiting,"Unverified site must wait");
                }
                Require(api.Actions.Count==2 && web.Actions.Count==1 && api.Payload==null,"No API polling after confirmed miss");
                now=start.AddSeconds(71);
                Require(service.Process(match,()=>true,token).Result==(registered?MatchResult.Registered:MatchResult.Sent) &&
                    web.Actions.Count==2 && api.Actions.Count==(registered?3:5) && (api.Payload==null)==registered,
                    "After cooldown, use new API results only");
            }
        }
        Console.WriteLine("429: fresh list evidence, expiration, API revalidation and no duplicate polls passed.");
    }

    private static void Main()
    {
        try { RunAll(); }
        catch (Exception error) {
            while (error.InnerException != null) error=error.InnerException;
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            Environment.ExitCode=1;
        }
    }

    private static void RunAll()
    {
        CheckListTraffic();
        CheckMatchBackoff();
        CheckLimitedUploads();

        CheckGameLaunch();
        VerifyDailyUpdates();
        VerifyMatchEnd();
        CheckGamePage();
        string steam = Path.Combine(Path.GetTempPath(), "deaddock-cache-test-" + Guid.NewGuid().ToString("N"));
        string appcache = Path.Combine(steam, "appcache");
        string httpcache = Path.Combine(appcache, "httpcache");
        string fixturePath = Path.Combine(httpcache, "test-cache");
        Directory.CreateDirectory(httpcache);
        try
        {
            string previousData = Path.Combine(steam, "deaddock", "Companion");
            string newData = Path.Combine(steam, "deaddockStatcollector");
            Statcollector.MigrateLocalData(steam, newData);
            Require(!Directory.Exists(newData), "Fresh install does not create legacy data");
            Directory.CreateDirectory(previousData);
            File.WriteAllText(Path.Combine(previousData, "live-replay.setting"), "0");
            File.WriteAllText(Path.Combine(previousData, "matches.tsv"), "saved history");
            Statcollector.MigrateLocalData(steam, newData);
            Statcollector.MigrateLocalData(steam, newData);
            Require(!Statcollector.LoadMemorySetting(newData), "Migration preserves explicit OFF");
            Require(File.ReadAllText(Path.Combine(newData, "matches.tsv")) == "saved history",
                "Migration preserves saved matches on restart");
            File.Delete(Path.Combine(newData, "matches.tsv"));
            File.Delete(Path.Combine(newData, "live-replay.setting"));
            Directory.Delete(newData);
            Directory.Delete(Path.GetDirectoryName(previousData));
            VerifyMemorySwitch(steam);
            Require(SteamCache.ResolveFolder(steam) == null && SteamCache.ResolveFolder(appcache) == null
                && SteamCache.ResolveFolder(httpcache) == httpcache, "Only the exact HTTP cache can be selected");
            Require(SteamCache.ResolveFolder(Path.Combine(steam, "missing")) == null, "Unrelated location rejected");
            File.WriteAllText(fixturePath, new string('\0', 780) +
                "replay404.valve.net\0/1422450/1234_4567.meta.bz2\0", Encoding.ASCII);
            using (var cache = new SteamCache())
            {
            var diskMatches = cache.Scan(httpcache, CancellationToken.None).ToArray();
            Require(diskMatches.Length == 1 && diskMatches[0].Id == 1234 && diskMatches[0].Cluster == 404
                && diskMatches[0].Metadata == 4567, "Find a split cache reference beyond the old 512-byte limit");
            File.WriteAllText(Path.Combine(httpcache,"extra"),"replay404.valve.net/1422450/9999_98.meta.bz2 ",Encoding.ASCII);
            Require(SpinWait.SpinUntil(()=>cache.Scan(httpcache,CancellationToken.None).Any(m=>m.Id==9999),3000),
                "Directory changes invalidate cached scan results");
            File.Delete(Path.Combine(httpcache,"extra"));
            Require(!cache.Scan(httpcache,CancellationToken.None,true).Any(m=>m.Id==9999),"Manual scan reconciles deleted files");
            }
        }
        finally
        {
            File.Delete(fixturePath);
            Directory.Delete(httpcache);
            Directory.Delete(appcache);
            Directory.Delete(steam);
        }
        var candidates = SteamCache.Parse("\0http://replay404.valve.net/1422450/1234_4567.meta.bz2\0" +
            "https://replay404.valve.net/1422450/1234_8901.dem.bz2\0" +
            "http://replay404.valve.net/999999/1234_4567.meta.bz2\0", DateTime.Now).ToArray();
        Require(candidates.Length == 2 && candidates[0].Id == 1234 && candidates[0].Cluster == 404
            && candidates[0].Metadata == 4567 && candidates[1].Replay == 8901, "Cache reference parsing");
        var match = candidates[0];
        const string siteMissing = "{\"error\":\"공개된 Deadlock 정보를 찾을 수 없습니다.\"}";
        var clock = DateTime.UtcNow;
        var historyRequests = new Requests();
        var listRequests = new Requests().Add(200,"{\"listed\":[\"1\"]}");
        using (var site = new SiteRecords(listRequests, () => clock))
        {
            site.CheckList(42,new long[]{1,2},CancellationToken.None).GetAwaiter().GetResult();
            site.CheckList(42,new long[]{1,2},CancellationToken.None).GetAwaiter().GetResult();
            Require(site.ListState(42,1)=="반영됨" && site.ListState(42,2)=="목록 미반영"
                && site.ListState(43,1)=="목록 미확인" && listRequests.Actions.Count==1,"Account list membership, batching and cooldown");
        }
        string queueFile = Path.GetTempFileName();
        try
        {
            using (var records = new SiteRecords(new Requests().Add(200,"{\"listed\":[\"8\"]}"), () => clock))
            {
                records.OpenCache(queueFile);
                records.Track(42,8);
                records.Track(42,9);
                records.CheckList(42,records.Tracked(42),CancellationToken.None).GetAwaiter().GetResult();
            }
            var noRequests = new Requests();
            using (var records = new SiteRecords(noRequests, () => clock.AddDays(3)))
            {
                records.OpenCache(queueFile);
                records.CurrentAccount = () => 42;
                records.Track(42,8);
                Require(records.Tracked(42).SequenceEqual(new long[]{9}) && !records.Tracked(43).Any()
                    && records.ListChecked(42,8).HasValue && records.ListState(42,8)=="반영됨",
                    "Restore only unresolved work; historical listing proof survives expiry");
                records.CheckList(42,new long[]{8},CancellationToken.None).GetAwaiter().GetResult();
                Require(!records.AllowsUpload(8,CancellationToken.None).Result && noRequests.Actions.Count==0,
                    "Confirmed account listing blocks automatic rechecks and uploads");
            }
        }
        finally { File.Delete(queueFile); }
        for (int id = 1; id <= 20; id++) historyRequests.Add(200, "{\"id\":" + id + ",\"players\":[{}]}");
        string snapshot = Path.GetTempFileName();
        try
        {
            using (var records = new SiteRecords(historyRequests, () => clock))
            {
                records.OpenCache(snapshot);
                records.RememberApi(2);
                for (int tick = 0; tick < 480; tick++, clock = clock.AddSeconds(15))
                    foreach (int id in Enumerable.Range(1, 20).Where(id => records.Due(id)).Take(3))
                        records.Check(id, CancellationToken.None).GetAwaiter().GetResult();
                Require(historyRequests.Actions.Count == 20, "Two hours of ticks must fetch each published record only once");
            }
            var restarted = new Requests();
            using (var records = new SiteRecords(restarted, () => clock))
            {
                records.OpenCache(snapshot);
                foreach(int id in Enumerable.Range(1,20)) Require(records.Check(id,CancellationToken.None).Result=="반영됨","Restore published state");
                Require(restarted.Actions.Count==0 && records.ConfirmedApi.SetEquals(new long[]{2}),"Restart must reuse site and independent API results");
            }
            var withMissing = new Requests().Add(404,siteMissing);
            using (var records = new SiteRecords(withMissing, () => clock))
            {
                records.OpenCache(snapshot);
                records.Check(21,CancellationToken.None).Wait();
            }
            var freshCheck = new Requests().Add(200,"{\"id\":21,\"players\":[{}]}");
            using (var records = new SiteRecords(freshCheck, () => clock))
            {
                records.OpenCache(snapshot);
                Require(!records.Due(21) && !records.AllowsUpload(21,CancellationToken.None).Result && freshCheck.Actions.Count==1,
                    "Restore retry time but verify missing state before submitting");
            }
            Console.WriteLine("Restart: 20 published matches restored, 0 site requests. Pre-upload negative cache revalidated.");
        }
        finally { File.Delete(snapshot); }
        var delayed = new Requests().Add(404, siteMissing).Add(404, siteMissing).Add(200, "{\"id\":1,\"players\":[{}]}");
        using (var records = new SiteRecords(delayed, () => clock))
        {
            records.Check(1, CancellationToken.None).GetAwaiter().GetResult();
            clock = clock.AddMinutes(2);
            records.Check(1, CancellationToken.None).GetAwaiter().GetResult();
            clock = clock.AddMinutes(2);
            Require(!records.Due(1) && !records.AllowsUpload(1, CancellationToken.None).Result,
                "Repeated missing records back off, but pre-upload checks catch a newly published record");
        }
        foreach (var response in new[] {
            new Requests().Add(200, "{\"id\":\"1234\",\"players\":[{}]}"),
            new Requests().Add(200, "{\"id\":\"9999\",\"players\":[{}]}"),
            new Requests().Add(404, "{}"), new Requests().Add(503, "{}") })
        using (var records = new SiteRecords(response))
        {
            var requests = new Requests().Add(404, MissingSalts).Add(200, "[]");
            using (var service = new DeadlockApi(requests))
            {
                service.Site = records;
                Require(service.Process(match, () => true, CancellationToken.None).Result == MatchResult.Waiting
                    && requests.Payload == null && response.Payload == null, "Published and uncertain site results block POST");
            }
        }
        foreach (bool registeredDuringCheck in new[] { false, true })
        using (var records = new SiteRecords(new Requests().Add(404, siteMissing)))
        {
            var requests = new Requests();
            if (registeredDuringCheck) requests.Add(200, "{\"match_id\":1234}");
            else requests.Add(404, MissingSalts).Add(200, "[]").Add(200, "");
            using (var service = new DeadlockApi(requests))
            {
                service.Site = records;
                Require(service.Process(match, () => true, CancellationToken.None).Result ==
                    (registeredDuringCheck ? MatchResult.Registered : MatchResult.Sent) &&
                    requests.Actions.Count(a => a.StartsWith("POST")) == (registeredDuringCheck ? 0 : 1),
                    "Recheck API after site lookup and post only if both missing");
            }
        }
        var live = new List<MatchCandidate>();
        var replyBytes = new byte[48];
        uint start = 1790000000;
        uint[] words = { 64, 0x7fff, 0, 0, 63, 0, 1, 10, 123, start+21*86400, 118, start+1800+1200 };
        Buffer.BlockCopy(words,0,replyBytes,0,48);
        var pendingByStart = new Dictionary<long,KeyValuePair<long,int>> { { start, new KeyValuePair<long,int>(1234,1800) } };
        var metadata = new List<MatchCandidate>();
        LiveReplay.ExtractMetadataReplies(replyBytes,48,pendingByStart,metadata);
        Require(metadata.Count==1 && metadata[0].Id==1234 && metadata[0].Metadata==123 && !metadata[0].Replay.HasValue,
            "Pending account history correlates metadata without a replay download");
        metadata.Clear();
        LiveReplay.ExtractMetadataReplies(replyBytes,48,new Dictionary<long,KeyValuePair<long,int>>(),metadata);
        var logged = new Dictionary<long,long> { {1234,start+100} };
        LiveReplay.ExtractMetadataReplies(replyBytes,48,null,metadata,logged);
        Require(metadata.Count == 1 && metadata[0].Id == 1234 && metadata[0].Metadata == 123, "Log-only pending match yields a candidate for mandatory CDN verification");
        metadata.Clear();
        logged[2345] = start+200;
        LiveReplay.ExtractMetadataReplies(replyBytes,48,null,metadata,logged);
        Require(metadata.Count == 0, "Ambiguous nearby tickets do not select a match");
        logged.Clear(); logged[1234] = start+301;
        LiveReplay.ExtractMetadataReplies(replyBytes,48,null,metadata,logged);
        Require(metadata.Count == 0, "Unrelated log times do not select a match");
        logged[1234] = start+100;
        replyBytes[24]=0;
        LiveReplay.ExtractMetadataReplies(replyBytes,48,pendingByStart,metadata);
        LiveReplay.ExtractMetadataReplies(replyBytes,48,null,metadata,logged);
        Require(metadata.Count==0,"Ignore unrelated history and unsuccessful metadata replies");
        using (var verifier = new DeadlockApi(new Requests().Add(206,"BZh9").Add(200,"html").Add(404,"")))
        {
            var m = new MatchCandidate { Id=1234, Cluster=118, Metadata=123 };
            Require(verifier.VerifyMetadata(m,CancellationToken.None).Result && !verifier.VerifyMetadata(m,CancellationToken.None).Result
                && !verifier.VerifyMetadata(m,CancellationToken.None).Result,"Verify the exact public metadata file before sending");
        }
        byte[] memory = Encoding.ASCII.GetBytes("https://replay404.valve.net/1422450/1234_45.meta.bz2\0" +
            "https://replay404.valve.net/1422450/777_87.dem.bz2\0");
        LiveReplay.Extract(memory, memory.Length, new HashSet<long> { 1234 }, live);
        Require(live.Count == 1 && live[0].Id == 1234 && live[0].Metadata == 45, "Live references scoped to pending IDs");
        var game = Path.Combine(Path.GetTempPath(), "deaddock-game-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(game, "replays"));
        try
        {
            File.WriteAllText(Path.Combine(game, "replays", "11.dem"), "");
            string log = Path.Combine(game, "console.log");
            const string ticket = "12/09 00:08:21 [SteamNetSockets] Received Steam datagram ticket for server steamid:10 vport -1. match_id=";
            File.WriteAllLines(log, new[] { ticket + "12", ticket + "11", "[Chat] " + ticket + "13" });
            var scanner = new GameFiles();
            Require(scanner.Scan(game, CancellationToken.None).Select(m => m.Id).OrderBy(id => id).SequenceEqual(new long[] { 11, 12 }),
                "Replay and ticket IDs merge without reading chat as a source");
            File.AppendAllText(log, ticket + "14" + Environment.NewLine);
            Require(scanner.Scan(game, CancellationToken.None).Any(m => m.Id == 14), "Appended ticket detected");
        }
        finally { Directory.Delete(game, true); }
        var idOnly = new MatchCandidate { Id = 1234 };
        const string salts = "{\"match_id\":1234,\"cluster_id\":4,\"metadata_salt\":567}";
        var resolved = new Requests().Add(404, MissingSalts).Add(200, "[]").Add(200, salts)
            .Add(404, MissingSalts).Add(200, "[]").Add(200, "");
        Require(Run(resolved, idOnly) == MatchResult.Sent && resolved.Actions.Count(a => a.StartsWith("POST")) == 1 &&
            resolved.Actions[2].EndsWith("disable_steam=false"), "ID-only recovery rechecks and sends once");
        var nowKnown = new Requests().Add(404, MissingSalts).Add(200, "[]").Add(200, salts).Add(200, salts);
        Require(Run(nowKnown, idOnly) == MatchResult.Registered && nowKnown.Payload == null, "Lookup already indexed");
        var noSalt = new Requests().Add(404, MissingSalts).Add(200, "[]").Add(404, "{}");
        Require(Run(noSalt, idOnly) == MatchResult.NeedReference && noSalt.Payload == null, "ID alone cannot be uploaded");
        Require(Statcollector.AccountQuery("76561197960266962") == "1234", "SteamID64 conversion");
        Require(Statcollector.AccountQuery("https://steamcommunity.com/profiles/76561197960266962") == "1234", "Steam URL conversion");
        Require(Statcollector.AccountQuery("https://steamcommunity.com/id/example-app-test") ==
            "https://steamcommunity.com/id/example-app-test/", "Steam vanity URL");
        Require(Statcollector.AccountQuery("https://steamcommunity.com.example/id/test") == null, "Invalid profile domain");

        var knownSalt = new Requests().Add(200, "{\"match_id\":1234}");
        Require(Run(knownSalt, match) == MatchResult.Registered && knownSalt.Actions.Count == 1, "Already registered salt");
        var knownRecord = new Requests().Add(404, MissingSalts).Add(200, "[{\"match_id\":1234}]");
        Require(Run(knownRecord, match) == MatchResult.Registered && knownRecord.Payload == null, "Already registered stats");
        var error = new Requests().Add(404, MissingSalts).Add(503, "{}");
        Require(Run(error, match) == MatchResult.Waiting && error.Payload == null, "Unavailable registration check must not send");
        var generic404 = new Requests().Add(404, "{}");
        Require(Run(generic404, match) == MatchResult.Waiting && generic404.Payload == null, "Generic 404 must not send");
        var wrongId = new Requests().Add(404, MissingSalts).Add(200, "[{\"match_id\":555}]");
        Require(Run(wrongId, match) == MatchResult.Waiting && wrongId.Payload == null, "Mismatched match must not send");
        var paused = new Requests().Add(404, MissingSalts).Add(404, MissingMatch);
        Require(Run(paused, match, false) == MatchResult.Waiting && paused.Payload == null, "Paused before submission");
        var missing = new Requests().Add(404, MissingSalts).Add(404, MissingMatch).Add(200, "");
        Require(Run(missing, match) == MatchResult.Sent && missing.Actions.Last() == "POST /v1/matches/salts"
            && missing.Payload == "[{\"match_id\":1234,\"cluster_id\":404,\"metadata_salt\":4567}]", "Missing-only payload");
        var empty = new Requests().Add(404, MissingSalts).Add(200, "[]").Add(200, "");
        Require(Run(empty, match) == MatchResult.Sent, "An empty exact match result is missing");
        var rateLimit = new Requests().Add(429, "{}");
        rateLimit.Replies.Peek().Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
        using (var api = new DeadlockApi(rateLimit))
        {
            Require(api.Process(match, () => true, CancellationToken.None).GetAwaiter().GetResult() == MatchResult.Waiting
                && api.RetryAt > DateTime.UtcNow.AddMinutes(4), "Respect Retry-After");
        }
        var history = new Requests().Add(200,
            "[{\"match_id\":1234,\"start_time\":1790000000},{\"match_id\":7890,\"start_time\":1790000030}]");
        using (var api = new DeadlockApi(history))
        {
            var matches = api.PlayerHistory(42, CancellationToken.None).GetAwaiter().GetResult();
            var local = new Dictionary<long, Statcollector.Entry>
            {
                { 1234, new Statcollector.Entry { Time = DateTime.Now, Result = MatchResult.Sent } }
            };
            var combined = Statcollector.MergeHistory(local, matches.ToDictionary(p=>p.Key,p=>DateTimeOffset.FromUnixTimeSeconds(p.Value.Start).LocalDateTime));
            Require(combined[1234].Result == MatchResult.Sent && combined[7890].Result == MatchResult.Registered
                && local.Count == 1, "Registered history is visible without a cache discovery and preserves submissions");
            Require(history.Actions.SequenceEqual(new[] { "GET /v1/players/42/match-history?force_refetch=false" })
                && history.Payload == null, "History must be a read-only request");
        }
        string cacheDir = Path.Combine(Path.GetTempPath(), "deaddock-history-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cacheDir);
        try
        {
            var savedAt = DateTime.UtcNow.AddMinutes(-10);
            var saved = new Dictionary<long,PageMatch> { { 100, new PageMatch { Start=1790000000, Hero=4, Mode="Street Brawl", Outcome="승리" } } };
            Dictionary<long,PageMatch> loaded;
            DateTime fetched;
            Require(HistorySnapshot.Write(cacheDir,42,savedAt,saved) && HistorySnapshot.Read(cacheDir,42,out fetched,out loaded)
                && fetched == savedAt && loaded[100].Outcome == "승리" && loaded[100].Hero == 4,"History survives restart");
            Require(!HistorySnapshot.Read(cacheDir,43,out fetched,out loaded) && loaded.Count==0,"Account history is isolated");
            Require(HistorySnapshot.SavedAccount(cacheDir) == 42, "Adopt one legacy account for display");
            Require(HistorySnapshot.Write(cacheDir,43,savedAt,saved) && HistorySnapshot.SavedAccount(cacheDir) == 0,
                "Never guess between multiple saved accounts");
            HistorySnapshot.RememberAccount(cacheDir,42);
            HistorySnapshot.RememberAccount(cacheDir,0);
            Require(HistorySnapshot.SavedAccount(cacheDir) == 42, "Logout preserves last confirmed account");
            HistorySnapshot.RememberAccount(cacheDir,43);
            Require(HistorySnapshot.SavedAccount(cacheDir) == 43, "Account switch updates saved display account");
            File.WriteAllText(Path.Combine(cacheDir,"last-account.txt"), "invalid");
            Require(HistorySnapshot.SavedAccount(cacheDir) == 0, "Corrupt account selection fails closed");
            File.AppendAllText(HistorySnapshot.PathFor(cacheDir,42),"incomplete");
            Require(!HistorySnapshot.Read(cacheDir,42,out fetched,out loaded) && loaded.Count==0,"Never use partial history");
            saved.Clear();
            Require(HistorySnapshot.Write(cacheDir,42,savedAt,saved) && HistorySnapshot.Read(cacheDir,42,out fetched,out loaded)
                && loaded.Count==0 && fetched==savedAt,"An empty synchronized account has a valid timestamp");
        }
        finally { Directory.Delete(cacheDir,true); }
        Console.WriteLine("Passed cache parsing, restart history, account routing, privacy, and missing-only submission checks.");
    }
}
