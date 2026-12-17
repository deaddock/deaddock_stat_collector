using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal enum MatchResult { Registered, Sent, Waiting, Failed, NeedReference }

internal sealed class DeadlockApi : IDisposable
{
    private static readonly Uri BaseAddress = new Uri("https://api.deadlock-api.com/");
    private const string Modes = "ranked,unranked,private_lobby,coop_bot,server_test,tutorial,hero_labs";
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly HttpClient client;
    private static int Field(Dictionary<string,object> row, string name)
    {
        object value; int number;
        return row.TryGetValue(name,out value) && Int32.TryParse(Convert.ToString(value,CultureInfo.InvariantCulture),out number) ? number : -1;
    }
    internal readonly Dictionary<long, string> Registration = new Dictionary<long, string>();
    internal readonly Dictionary<long, DateTime> Attempts = new Dictionary<long, DateTime>();
    internal readonly Dictionary<long, bool> References = new Dictionary<long, bool>();
    internal SiteRecords Site;
    // This hint suppresses reads only. It must never authorize an upload.
    private readonly HashSet<long> deferredMissing = new HashSet<long>();
    private DateTime nextSteamLookup;
    private readonly Dictionary<long, DateTime> steamAttempts = new Dictionary<long, DateTime>();
    internal DateTime RetryAt { get; private set; }
    internal DateTime HistoryRetryAt { get; private set; }

    internal DeadlockApi(HttpMessageHandler handler)
    {
        client = new HttpClient(handler) { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("deaddockStatcollector/1.0");
    }

    internal DeadlockApi() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { }

    internal static void TraceMatch(long id,string status)
    {
        if (Environment.GetEnvironmentVariable("DEADDOCK_DIAG_MATCH")!=id.ToString(CultureInfo.InvariantCulture)) return;
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(),"Deaddock-MatchCheck.log"),
            DateTime.UtcNow.ToString("o")+" "+id+" "+status+Environment.NewLine); }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal async Task<bool> VerifyMetadata(MatchCandidate match, CancellationToken token)
    {
        if (match.Id <= 0 || match.Cluster < 1 || match.Cluster > 4000 || !match.Metadata.HasValue || match.Metadata.Value == 0) return false;
        var url = String.Format(CultureInfo.InvariantCulture,"http://replay{0}.valve.net/1422450/{1}_{2}.meta.bz2",
            match.Cluster,match.Id,match.Metadata.Value);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var request = new HttpRequestMessage(HttpMethod.Get,url))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0,3);
            using (var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token))
            {
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range==null || range.Unit!="bytes" ||
                    range.From!=0 || range.To!=3 || !range.Length.HasValue || range.Length.Value<=4) return false;
                using (var stream = await response.Content.ReadAsStreamAsync())
                {
                    var prefix = new byte[4]; int size = 0;
                    while (size < prefix.Length)
                    {
                        int read = await stream.ReadAsync(prefix,size,prefix.Length-size,deadline.Token);
                        if (read == 0) return false;
                        size += read;
                    }
                    return (prefix[0]=='B' && prefix[1]=='Z' && prefix[2]=='h' && prefix[3]>='1' && prefix[3]<='9') ||
                        (prefix[0]==0x28 && prefix[1]==0xb5 && prefix[2]==0x2f && prefix[3]==0xfd);
                }
            }
        }
    }

    internal async Task<Dictionary<long, PageMatch>> PlayerHistory(uint account, CancellationToken token)
    {
        string path = "v1/players/" + account.ToString(CultureInfo.InvariantCulture) + "/match-history?force_refetch=false";
        using (var response = await client.GetAsync(path, token))
        {
            DateTime? retry = RetryTime(response);
            if (retry.HasValue) HistoryRetryAt = retry.Value;
            response.EnsureSuccessStatusCode();
            var rows = json.DeserializeObject(await response.Content.ReadAsStringAsync()) as IList;
            if (rows == null) throw new InvalidOperationException("Invalid player history.");
            var matches = new Dictionary<long, PageMatch>();
            foreach (var item in rows)
            {
                var row = item as Dictionary<string, object>;
                object id, start;
                long matchId, unix;
                if (row == null || !row.TryGetValue("match_id", out id) || !row.TryGetValue("start_time", out start)
                    || !Int64.TryParse(Convert.ToString(id, CultureInfo.InvariantCulture), out matchId) || matchId <= 0
                    || !Int64.TryParse(Convert.ToString(start, CultureInfo.InvariantCulture), out unix)
                    || unix <= 0 || unix > uint.MaxValue) throw new InvalidOperationException("Invalid history row.");
                var hero = Number(row, "hero_id");
                matches[matchId] = new PageMatch { Start=unix, Hero=hero.HasValue && hero <= Int32.MaxValue ? (int)hero.Value : 0,
                    Mode=PageMatch.ModeName(Field(row,"game_mode"),Field(row,"match_mode")),
                    Outcome=PageMatch.ResultName(Field(row,"match_result"),Field(row,"player_team")) };
            }
            return matches;
        }
    }

    internal async Task<string> Health(CancellationToken token)
    {
        using (var response = await client.GetAsync("v1/info/health", token))
        {
            ObserveBackoff(response);
            if (!response.IsSuccessStatusCode) return "응답 오류 (" + (int)response.StatusCode + ")";
            var body = await ReadObject(response);
            object services;
            if (body == null || !body.TryGetValue("services", out services)) return "응답 확인 필요";
            var components = services as Dictionary<string, object>;
            if (components == null) return "응답 확인 필요";
            foreach (var value in components.Values)
                if (value is bool && !(bool)value) return "일부 서비스 오류";
            return "연결 정상";
        }
    }

    internal async Task<MatchResult> Process(MatchCandidate match, Func<bool> canSend, CancellationToken token, Action<long> missingReference = null)
    {
        string id = match.Id.ToString(CultureInfo.InvariantCulture);
        References[match.Id] = match.Metadata.HasValue || match.Replay.HasValue;
        bool hasReference = References[match.Id];
        if (deferredMissing.Contains(match.Id) && Site != null && Site.MatchLimited(match.Id) &&
            (!hasReference || !Site.FreshListMiss(match.Id)))
        {
            if (!hasReference && missingReference != null) missingReference(match.Id);
            return hasReference ? MatchResult.Waiting : MatchResult.NeedReference;
        }
        deferredMissing.Remove(match.Id);
        Registration[match.Id] = "확인 중";
        // For a sendable reference, check publication first and registration last.
        // Results from a previous scan must never authorize the POST.
        bool siteAllows = !hasReference || Site == null;
        if (hasReference && canSend() && Site != null)
            siteAllows = await Site.AllowsUpload(match.Id, token);
        var known = await LookupRegistration(match.Id, token);
        if (known != MatchResult.NeedReference)
        {
            Registration[match.Id] = known == MatchResult.Registered ? "등록됨" : "확인 보류";
            return known;
        }
        Registration[match.Id] = "미등록";
        TraceMatch(match.Id,"API missing; site allows="+siteAllows+"; key="+References[match.Id]);
        if (!canSend() || (Site != null && Site.Visible(match.Id))) return MatchResult.Waiting;
        // The two API reads can outlive a list miss. Check its deadline again
        // immediately before using it, without performing another site request.
        if (Site != null && hasReference && Site.State(match.Id)!="미반영" && !Site.FreshListMiss(match.Id))
            siteAllows = false;
        if (Site != null && Site.MatchLimited(match.Id) && (!siteAllows || !hasReference))
            deferredMissing.Add(match.Id);
        if (!siteAllows) return MatchResult.Waiting;
        if (!match.Metadata.HasValue && !match.Replay.HasValue)
        {
            if (missingReference != null) missingReference(match.Id);
            DateTime last;
            var now = DateTime.UtcNow;
            if (now < nextSteamLookup || (steamAttempts.TryGetValue(match.Id, out last) && now < last.AddHours(2)))
                return MatchResult.NeedReference;
            nextSteamLookup = now.AddMinutes(21);
            steamAttempts[match.Id] = now;
            using (var lookup = await client.GetAsync("v1/matches/" + id + "/salts?disable_steam=false", token))
            {
                if ((int)lookup.StatusCode==429)
                {
                    var wait=RetryTime(lookup);
                    if (wait.HasValue && wait.Value>nextSteamLookup) nextSteamLookup=wait.Value;
                }
                else ObserveBackoff(lookup);
                if (!lookup.IsSuccessStatusCode) return MatchResult.NeedReference;
                var data = await ReadObject(lookup);
                if (!HasId(data, match.Id)) return MatchResult.NeedReference;
                uint? cluster = Number(data, "cluster_id");
                var resolved = new MatchCandidate { Id = match.Id, Metadata = Number(data, "metadata_salt"),
                    Replay = Number(data, "replay_salt"), Detected = match.Detected };
                if (!cluster.HasValue || cluster.Value > Int32.MaxValue || (!resolved.Metadata.HasValue && !resolved.Replay.HasValue))
                    return MatchResult.NeedReference;
                resolved.Cluster = (int)cluster.Value;
                // Steam resolution may itself populate the API's store. Repeat both checks before posting.
                return await Process(resolved, canSend, token);
            }
        }
        var payload = new Dictionary<string, object> { { "match_id", match.Id }, { "cluster_id", match.Cluster } };
        if (!canSend()) return MatchResult.Waiting;
        Attempts[match.Id] = DateTime.Now;
        if (match.Metadata.HasValue) payload.Add("metadata_salt", match.Metadata.Value);
        if (match.Replay.HasValue) payload.Add("replay_salt", match.Replay.Value);
        using (var content = new StringContent(json.Serialize(new[] { payload }), Encoding.UTF8, "application/json"))
        using (var response = await client.PostAsync("v1/matches/salts", content, token))
        {
            ObserveBackoff(response);
            TraceMatch(match.Id,"POST HTTP "+(int)response.StatusCode);
            if (response.IsSuccessStatusCode) return MatchResult.Sent;
            if ((int)response.StatusCode == 409) return MatchResult.Waiting;
            if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500) return MatchResult.Waiting;
            return MatchResult.Failed;
        }
    }

    internal async Task<MatchResult> LookupRegistration(long matchId, CancellationToken token)
    {
        string id = matchId.ToString(CultureInfo.InvariantCulture);
        // The salts and statistics stores may contain different matches.
        using (var response = await client.GetAsync("v1/matches/" + id + "/salts?disable_steam=true", token))
        {
            ObserveBackoff(response);
            if (response.IsSuccessStatusCode)
                return HasId(await ReadObject(response), matchId) ? MatchResult.Registered : MatchResult.Waiting;
            if (!await IsMissing(response, "Match salts not found in Clickhouse and Steam fallback is disabled"))
                return MatchResult.Waiting;
        }
        using (var response = await client.GetAsync("v1/matches/metadata?match_ids=" + id +
            "&match_mode=" + Modes + "&limit=1&include_info=true", token))
        {
            ObserveBackoff(response);
            if (response.IsSuccessStatusCode)
            {
                var rows = json.DeserializeObject(await response.Content.ReadAsStringAsync()) as IList;
                if (rows == null) return MatchResult.Waiting;
                foreach (var row in rows)
                    if (HasId(row as Dictionary<string, object>, matchId)) return MatchResult.Registered;
                if (rows.Count != 0) return MatchResult.Waiting;
            }
            else if (!await IsMissing(response, "No matches found")) return MatchResult.Waiting;
        }
        return MatchResult.NeedReference;
    }

    private void ObserveBackoff(HttpResponseMessage response)
    {
        DateTime? suggested = RetryTime(response);
        if (suggested.HasValue && suggested.Value > RetryAt) RetryAt = suggested.Value;
    }

    private static DateTime? RetryTime(HttpResponseMessage response)
    {
        if ((int)response.StatusCode != 429 && (int)response.StatusCode != 503) return null;
        var retry = response.Headers.RetryAfter;
        if (retry == null) return null;
        return retry.Date.HasValue ? retry.Date.Value.UtcDateTime : DateTime.UtcNow.Add(retry.Delta.GetValueOrDefault());
    }

    private async Task<bool> IsMissing(HttpResponseMessage response, string expected)
    {
        if (response.StatusCode != HttpStatusCode.NotFound) return false;
        var document = await ReadObject(response);
        object error;
        return document != null && document.TryGetValue("error", out error) && (error as string) == expected;
    }

    private async Task<Dictionary<string, object>> ReadObject(HttpResponseMessage response)
    {
        return json.DeserializeObject(await response.Content.ReadAsStringAsync()) as Dictionary<string, object>;
    }

    private static bool HasId(Dictionary<string, object> row, long id)
    {
        object value;
        return row != null && row.TryGetValue("match_id", out value)
            && Convert.ToString(value, CultureInfo.InvariantCulture) == id.ToString(CultureInfo.InvariantCulture);
    }

    private static uint? Number(Dictionary<string, object> row, string name)
    {
        object value;
        uint number;
        return row.TryGetValue(name, out value) && UInt32.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
            NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 ? (uint?)number : null;
    }

    public void Dispose() { client.Dispose(); }
}
