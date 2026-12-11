using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

[assembly: System.Reflection.AssemblyInformationalVersion(ReleaseUpdates.CurrentTag)]

internal sealed class ReleaseUpdates : IDisposable
{
    internal const string CurrentTag = "v0.1.0-beta.4";
    internal const string Releases = "https://github.com/deaddock/deaddock_stat_collector/releases";
    private const string Latest = "https://api.github.com/repos/deaddock/deaddock_stat_collector/releases?per_page=100";
    private readonly HttpClient client;
    private readonly string path;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Version installed = ParseTag(CurrentTag);
    private DateTime nextCheck;
    private string latestTag, notifiedTag, etag;
    internal bool Confirmed { get; private set; }

    internal ReleaseUpdates(string directory) : this(directory, new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false,
        SslProtocols = System.Security.Authentication.SslProtocols.Tls12
    }) { }

    internal ReleaseUpdates(string directory, HttpMessageHandler handler)
    {
        path = Path.Combine(directory, "release-check-beta-semver.txt");
        client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("deaddockStatcollector/" + CurrentTag.Substring(1));
        if (!File.Exists(path)) return;
        string[] lines = File.ReadAllLines(path);
        if ((lines.Length != 4 && lines.Length != 5) || !DateTime.TryParseExact(lines[0], "o", CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out nextCheck)) return;
        latestTag = lines[1];
        notifiedTag = lines[2];
        etag = lines[3];
        Confirmed = lines.Length == 5 && lines[4] == "1";
    }

    private static Version ParseTag(string tag)
    {
        if (String.IsNullOrEmpty(tag) || tag[0] != 'v' || tag == "v2026.12.10") return null;
        string[] parts = tag.Substring(1).Split(new[] { "-beta." }, StringSplitOptions.None);
        Version core;
        if (parts.Length > 2 || !Version.TryParse(parts[0], out core) || core.Build < 0 ||
            core.Revision >= 0 || core.ToString() != parts[0]) return null;
        int revision = Int32.MaxValue; // A stable release follows every beta of the same core.
        if (parts.Length == 2 && (!Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out revision)
            || revision <= 0 || revision == Int32.MaxValue || revision.ToString(CultureInfo.InvariantCulture) != parts[1])) return null;
        return new Version(core.Major, core.Minor, core.Build, revision);
    }

    internal string Available { get { return installed.CompareTo(ParseTag(latestTag)) < 0 ? latestTag : null; } }
    internal TimeSpan Delay(DateTime utc)
    {
        var remaining = nextCheck - utc;
        return remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining;
    }

    private void Save()
    {
        string temporary = path + ".tmp";
        File.WriteAllLines(temporary, new[] { nextCheck.ToString("o", CultureInfo.InvariantCulture), latestTag, notifiedTag, etag, Confirmed ? "1" : "0" });
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
    }

    internal async Task<bool> CheckAsync(DateTime utc, CancellationToken token, bool manual = false)
    {
        if (!manual && nextCheck > utc && nextCheck - utc <= TimeSpan.FromDays(1)) return false;
        nextCheck = utc.AddDays(1);
        Confirmed = false;
        Save(); // Failed or interrupted attempts also consume today's check.
        using (var request = new HttpRequestMessage(HttpMethod.Get, Latest))
        {
            EntityTagHeaderValue previous;
            if (EntityTagHeaderValue.TryParse(etag, out previous)) request.Headers.IfNoneMatch.Add(previous);
            using (var response = await client.SendAsync(request, token))
            {
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    Confirmed = previous != null;
                    Save();
                    return false;
                }
                if (!response.IsSuccessStatusCode) return false;
                var releases = json.Deserialize<Release[]>(await response.Content.ReadAsStringAsync());
                if (releases == null) return false;
                var stable = releases.Where(r => r != null && r.draft == false && r.prerelease == false && ParseTag(r.tag_name) != null)
                    .OrderByDescending(r => ParseTag(r.tag_name)).FirstOrDefault();
                if (stable == null && releases.Length >= 100) return false;
                latestTag = stable == null ? null : stable.tag_name;
                Confirmed = true;
                etag = response.Headers.ETag == null ? null : response.Headers.ETag.ToString();
                bool announce = Available != null && ParseTag(latestTag).CompareTo(ParseTag(notifiedTag)) > 0;
                if (announce) notifiedTag = latestTag;
                Save();
                return announce;
            }
        }
    }

    private sealed class Release
    {
        public string tag_name { get; set; }
        public bool? draft { get; set; }
        public bool? prerelease { get; set; }
    }

    public void Dispose() { client.Dispose(); }
}
