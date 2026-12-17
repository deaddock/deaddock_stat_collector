using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class SiteRecords : IDisposable
{
    private readonly HttpClient client;
    private readonly Dictionary<long, string> states = new Dictionary<long, string>();
    private readonly Dictionary<long, DateTime> next = new Dictionary<long, DateTime>();
    private readonly Dictionary<long, int> delays = new Dictionary<long, int>();
    private readonly Func<DateTime> utcNow;
    private DateTime backoff;
    // Unlike the normal retry schedule, a server deadline survives Prioritize and pre-upload checks.
    private readonly Dictionary<long, DateTime> matchBackoff = new Dictionary<long, DateTime>();
    private string cachePath;
    private bool dirty;
    internal readonly HashSet<long> ConfirmedApi = new HashSet<long>();
    private readonly Dictionary<Tuple<uint,long>,Tuple<bool,DateTime>> listed = new Dictionary<Tuple<uint,long>,Tuple<bool,DateTime>>();
    private DateTime nextListRequest;
    // Scheduling is separate from the two-minute evidence used to authorize uploads.
    private readonly Dictionary<Tuple<uint,long>,Tuple<int,DateTime>> listRetries = new Dictionary<Tuple<uint,long>,Tuple<int,DateTime>>();
    private readonly HashSet<Tuple<uint,long>> tracking = new HashSet<Tuple<uint,long>>();
    internal bool WasListed(uint account, long id)
    {
        Tuple<bool,DateTime> evidence;
        return listed.TryGetValue(Tuple.Create(account,id),out evidence) && evidence.Item1;
    }
    internal void Track(uint account, long id)
    {
        if (account != 0 && !WasListed(account,id) && tracking.Add(Tuple.Create(account,id))) dirty = true;
    }
    internal long? ListChecked(uint account, long id)
    {
        Tuple<bool,DateTime> e;
        if (!listed.TryGetValue(Tuple.Create(account,id),out e) || !e.Item1 || e.Item2.Ticks < TimeSpan.TicksPerDay) return null;
        return new DateTimeOffset(e.Item2.AddDays(-1)).ToUnixTimeSeconds();
    }
    internal IEnumerable<long> Tracked(uint account)
    {
        return tracking.Where(key => key.Item1 == account).Select(key => key.Item2);
    }

    internal string ListState(uint account, long id)
    {
        Tuple<bool,DateTime> evidence;
        if (listed.TryGetValue(Tuple.Create(account,id), out evidence) && (evidence.Item1 || evidence.Item2 > utcNow()))
            return evidence.Item1 ? "반영됨" : "목록 미반영";
        return State(id) == "반영됨" ? "상세 확인 · 목록 미확인" : "목록 미확인";
    }

    internal async Task CheckList(uint account, IEnumerable<long> candidates, CancellationToken token, bool manual = false)
    {
        if (account == 0 || utcNow() < nextListRequest || utcNow() < backoff) return;
        var ids = candidates.Distinct().Where(id => {
            if (MatchLimited(id)) return false;
            Tuple<bool,DateTime> e;
            Tuple<int,DateTime> retry;
            var key = Tuple.Create(account,id);
            if (listed.TryGetValue(key,out e) && (e.Item1 || e.Item2 > utcNow())) return false;
            return manual || (RecentMatch != null && RecentMatch(id)) ||
                !listRetries.TryGetValue(key,out retry) || retry.Item2 <= utcNow();
        }).OrderByDescending(id => RecentMatch != null && RecentMatch(id)).ThenBy(id => {
            Tuple<bool,DateTime> e;
            return listed.TryGetValue(Tuple.Create(account,id),out e) ? e.Item2 : DateTime.MinValue;
        }).Take(20).ToArray();
        if (ids.Length == 0) return;
        nextListRequest = utcNow().AddMinutes(2);
        foreach (long id in ids) {
            var key = Tuple.Create(account,id);
            Tuple<int,DateTime> previous;
            int delay = !listRetries.TryGetValue(key,out previous) || (RecentMatch != null && RecentMatch(id))
                ? 2 : previous.Item1 < 8 ? previous.Item1 * 2 : previous.Item1 == 8 ? 15 : 30;
            listRetries[key] = Tuple.Create(delay,utcNow().AddMinutes(delay));
        }
        dirty = true;
        try {
            using (var response = await client.GetAsync("players/" + account + "/history?matches=" + String.Join(",", ids), token)) {
                ApplySiteBackoff(response);
                if (!response.IsSuccessStatusCode) return;
                var obj = new JavaScriptSerializer().DeserializeObject(await response.Content.ReadAsStringAsync()) as Dictionary<string,object>;
                object raw;
                if (obj == null || !obj.TryGetValue("listed",out raw) || !(raw is IList)) return;
                var found = new HashSet<long>();
                foreach (object value in (IList)raw) {
                    long id;
                    if (!(value is string) || !long.TryParse((string)value,out id) || !ids.Contains(id)) return;
                    found.Add(id);
                }
                foreach (long id in ids) {
                    bool visible = found.Contains(id);
                    if (visible) {
                        tracking.Remove(Tuple.Create(account,id));
                        listRetries.Remove(Tuple.Create(account,id));
                    }
                    listed[Tuple.Create(account,id)] = Tuple.Create(visible,visible ? utcNow().AddDays(1) : utcNow().AddMinutes(2));
                }
                dirty = true;
            }
        } catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        catch (HttpRequestException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    internal void RememberApi(long id)
    {
        if (ConfirmedApi.Add(id)) dirty = true;
    }

    internal void OpenCache(string path)
    {
        cachePath = path;
        if (!File.Exists(path)) return;
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                string[] f = line.Split('\t');
                long id, ticks, start;
                int delay, hero;
                uint account;
                if (f.Length == 3 && f[0] == "match-backoff" && long.TryParse(f[1],out id) && id > 0 &&
                    long.TryParse(f[2],out ticks) && ValidTicks(ticks) && ticks > utcNow().Ticks) {
                    matchBackoff[id] = new DateTime(ticks,DateTimeKind.Utc);
                    continue;
                }
                if (f.Length == 2 && f[0] == "list-request" && long.TryParse(f[1],out ticks) && ValidTicks(ticks)) {
                    nextListRequest = new DateTime(ticks,DateTimeKind.Utc); continue;
                }
                if (f.Length == 5 && f[0] == "list-retry" && uint.TryParse(f[1],out account) && account > 0 &&
                    long.TryParse(f[2],out id) && id > 0 && int.TryParse(f[3],out delay) &&
                    (delay == 2 || delay == 4 || delay == 8 || delay == 15 || delay == 30) &&
                    long.TryParse(f[4],out ticks) && ValidTicks(ticks)) {
                    listRetries[Tuple.Create(account,id)] = Tuple.Create(delay,new DateTime(ticks,DateTimeKind.Utc)); continue;
                }
                if (f.Length == 3 && f[0] == "track" && uint.TryParse(f[1],out account) && account > 0 &&
                    long.TryParse(f[2],out id) && id > 0) { tracking.Add(Tuple.Create(account,id)); continue; }
                if (f.Length == 5 && f[0] == "list" && uint.TryParse(f[1],out account) && account > 0 &&
                    long.TryParse(f[2],out id) && id > 0 && (f[3]=="1" || f[3]=="0") &&
                    long.TryParse(f[4],out ticks) && ValidTicks(ticks) && (f[3]=="1" || ticks > utcNow().Ticks)) {
                    listed[Tuple.Create(account,id)] = Tuple.Create(f[3]=="1",new DateTime(ticks,DateTimeKind.Utc));
                    continue;
                }
                if (f.Length == 2 && f[0] == "backoff" && long.TryParse(f[1], out ticks) && ValidTicks(ticks))
                {
                    backoff = new DateTime(ticks, DateTimeKind.Utc);
                    continue;
                }
                if (f.Length != 8 || !long.TryParse(f[0], out id) || id <= 0) continue;
                if (f[7] == "1") ConfirmedApi.Add(id);
                string state = f[1];
                if (state != "반영됨" && state != "미반영" && state != "확인 보류") continue;
                if (!long.TryParse(f[2], out ticks) || !ValidTicks(ticks) || !int.TryParse(f[3], out delay) || delay < 2 || delay > 30) continue;
                states[id] = state;
                delays[id] = delay;
                next[id] = state == "반영됨" ? DateTime.MaxValue : new DateTime(ticks, DateTimeKind.Utc);
                if (long.TryParse(f[4],out start) && start > 0 && start < 253402214399L) Starts[id] = start;
                if (uint.TryParse(f[5],out account) && account != 0 && int.TryParse(f[6],out hero) && hero > 0)
                    heroes[id] = Tuple.Create(account,hero);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool ValidTicks(long ticks) { return ticks >= 0 && ticks <= DateTime.MaxValue.Ticks; }

    internal bool Flush()
    {
        if (!dirty || cachePath == null) return true;
        string temp = cachePath + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temp, false))
            {
                writer.WriteLine("backoff\t" + backoff.Ticks);
                foreach (var p in matchBackoff.Where(p => p.Value > utcNow()))
                    writer.WriteLine(String.Join("\t","match-backoff",p.Key,p.Value.Ticks));
                writer.WriteLine("list-request\t" + nextListRequest.Ticks);
                foreach (var p in listRetries)
                    writer.WriteLine(String.Join("\t","list-retry",p.Key.Item1,p.Key.Item2,p.Value.Item1,p.Value.Item2.Ticks));
                foreach (var p in tracking) writer.WriteLine(String.Join("\t","track",p.Item1,p.Item2));
                foreach (var p in listed.Where(p => p.Value.Item1 || p.Value.Item2 > utcNow()))
                    writer.WriteLine(String.Join("\t","list",p.Key.Item1,p.Key.Item2,p.Value.Item1 ? 1 : 0,p.Value.Item2.Ticks));
                foreach (long id in states.Keys.Union(ConfirmedApi))
                {
                    DateTime due; int delay; long start; Tuple<uint,int> hero;
                    next.TryGetValue(id,out due); delays.TryGetValue(id,out delay);
                    Starts.TryGetValue(id,out start); heroes.TryGetValue(id,out hero);
                    writer.WriteLine(String.Join("\t", id,State(id),due.Ticks,delay,start,
                        hero == null ? 0u : hero.Item1,hero == null ? 0 : hero.Item2,ConfirmedApi.Contains(id) ? 1 : 0));
                }
            }
            if (File.Exists(cachePath)) File.Replace(temp,cachePath,null);
            else File.Move(temp,cachePath);
            dirty = false;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    internal Func<uint> CurrentAccount;
    internal Func<long,bool> RecentMatch;
    internal readonly Dictionary<long, long> Starts = new Dictionary<long, long>();
    private readonly Dictionary<long, Tuple<uint, int>> heroes = new Dictionary<long, Tuple<uint, int>>();
    internal int? Hero(long id, uint account)
    {
        Tuple<uint, int> hero;
        return heroes.TryGetValue(id, out hero) && hero.Item1 == account ? (int?)hero.Item2 : null;
    }

    internal SiteRecords(HttpMessageHandler handler, Func<DateTime> clock = null)
    {
        utcNow = clock ?? (() => DateTime.UtcNow);
        client = new HttpClient(handler) { BaseAddress = new Uri("https://deaddock.com/api/deadlock/"), Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("deaddockStatcollector/" + ReleaseUpdates.CurrentTag.TrimStart('v'));
    }
    // The standalone .NET Framework host otherwise negotiates SSL3/TLS 1.0 on older defaults.
    internal SiteRecords() : this(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        SslProtocols = SslProtocols.Tls12 }) { }
    internal string State(long id) { return states.ContainsKey(id) ? states[id] : "미확인"; }
    internal void Prioritize(long id) {
        if (State(id) != "반영됨") next.Remove(id);
        foreach (var key in listRetries.Keys.Where(key => key.Item2 == id).ToArray()) listRetries.Remove(key);
        dirty = true;
    }
    private DateTime RetryUntil(HttpResponseMessage response)
    {
        var now = utcNow();
        var retry = response.Headers.RetryAfter;
        DateTime until = retry != null && retry.Date.HasValue ? retry.Date.Value.UtcDateTime :
            now.Add(retry != null && retry.Delta.HasValue ? retry.Delta.Value : TimeSpan.FromMinutes(2));
        return until > now ? until : now.AddMinutes(2);
    }
    private void ApplySiteBackoff(HttpResponseMessage response)
    {
        if ((int)response.StatusCode != 429 && (int)response.StatusCode != 503) return;
        DateTime until = RetryUntil(response);
        if (until > backoff) backoff = until;
        dirty = true;
    }
    internal bool MatchLimited(long id)
    {
        DateTime until;
        if (!matchBackoff.TryGetValue(id,out until)) return false;
        if (utcNow() < until) return true;
        matchBackoff.Remove(id);
        return false;
    }
    internal bool Due(long id, bool beforeSend = false)
    {
        if (utcNow() < backoff || MatchLimited(id)) return false;
        DateTime due;
        return !next.TryGetValue(id, out due) || utcNow() >= due || (beforeSend && State(id) == "미반영");
    }

    internal async Task<string> Check(long id, CancellationToken token, bool beforeSend = false, bool urgent = false)
    {
        if (!Due(id, beforeSend)) return State(id);
        string state = "확인 보류";
        try
        {
            using (var response = await client.GetAsync("matches/" + id.ToString(CultureInfo.InvariantCulture) + "/record?view=status", token))
            {
                if ((int)response.StatusCode == 429)
                {
                    matchBackoff[id] = RetryUntil(response);
                }
                else if ((int)response.StatusCode == 503)
                {
                    ApplySiteBackoff(response);
                }
                else if (response.IsSuccessStatusCode || (int)response.StatusCode == 404)
                {
                    var row = new JavaScriptSerializer().DeserializeObject(await response.Content.ReadAsStringAsync()) as Dictionary<string, object>;
                    object value, players;
                    if (row != null && response.IsSuccessStatusCode && row.TryGetValue("id", out value) &&
                        Convert.ToString(value, CultureInfo.InvariantCulture) == id.ToString(CultureInfo.InvariantCulture) &&
                        row.TryGetValue("players", out players) && players is IList && ((IList)players).Count > 0)
                    {
                        state = "반영됨";
                        long start;
                        if (row.TryGetValue("start_time", out value) && Int64.TryParse(Convert.ToString(value), out start)
                            && start > 0 && start < 253402214399L) Starts[id] = start;
                        uint account = CurrentAccount == null ? 0 : CurrentAccount();
                        foreach (var item in (IList)players)
                        {
                            var player = item as Dictionary<string, object>;
                            int hero;
                            if (account != 0 && player != null && player.TryGetValue("account_id", out value) &&
                                Convert.ToString(value, CultureInfo.InvariantCulture) == account.ToString(CultureInfo.InvariantCulture) &&
                                player.TryGetValue("hero_id", out value) && Int32.TryParse(Convert.ToString(value), out hero) && hero > 0)
                                heroes[id] = Tuple.Create(account, hero);
                        }
                    }
                    else if (row != null && (int)response.StatusCode == 404 &&
                        (row.TryGetValue("error", out value) || row.TryGetValue("detail", out value)) &&
                        value as string == "공개된 Deadlock 정보를 찾을 수 없습니다.") state = "미반영";
                }
            }
        }
        catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        catch (HttpRequestException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        int previous;
        int delay = State(id) == state && delays.TryGetValue(id, out previous) ? Math.Min(previous * 2, 30) : 2;
        dirty = true;
        delays[id] = delay;
        states[id] = state;
        DateTime deadline;
        next[id] = matchBackoff.TryGetValue(id, out deadline) ? deadline :
            state == "반영됨" ? DateTime.MaxValue : (urgent || (RecentMatch != null && RecentMatch(id))) ? utcNow().AddSeconds(15) : utcNow().AddMinutes(delay);
        return state;
    }
    internal bool Visible(long id)
    {
        return State(id)=="반영됨" || (CurrentAccount!=null && WasListed(CurrentAccount(),id));
    }

    internal bool FreshListMiss(long id)
    {
        uint account = CurrentAccount == null ? 0 : CurrentAccount();
        Tuple<bool,DateTime> entry;
        var now = utcNow();
        return account!=0 && listed.TryGetValue(Tuple.Create(account,id),out entry) &&
            !entry.Item1 && entry.Item2>now && entry.Item2<=now.AddMinutes(2);
    }

    internal async Task<bool> AllowsUpload(long id, CancellationToken token)
    {
        uint account = CurrentAccount == null ? 0 : CurrentAccount();
        if (WasListed(account,id) || State(id)=="반영됨") return false;
        if (!MatchLimited(id) && utcNow() >= backoff && await Check(id,token,true)=="미반영") return true;
        if (account==0 || State(id)=="반영됨" || CurrentAccount()!=account) return false;
        // A detail 429 permits no new site requests. Only a successful, unexpired
        // list response for this account and match can satisfy the site check.
        if (!MatchLimited(id)) await CheckList(account,new[]{id},token);
        return CurrentAccount()==account && FreshListMiss(id);
    }
    public void Dispose() { Flush(); client.Dispose(); }
}
