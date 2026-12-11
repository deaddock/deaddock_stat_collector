using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal sealed partial class Statcollector : Form
{
    private static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "deaddockStatcollector");
    private static readonly string HistoryFile = Path.Combine(Data, "matches.tsv");
    private static readonly string CacheFolderFile = Path.Combine(Data, "cache-folder.txt");
    private readonly WebView2 view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(24, 27, 24) };
    private readonly CancellationTokenSource exit = new CancellationTokenSource();
    private readonly SteamCache cache = new SteamCache();
    private readonly GameFiles gameFiles = new GameFiles();
    private readonly Dictionary<long, DateTime> pending = new Dictionary<long, DateTime>();
    private readonly Dictionary<long, DateTime> retry = new Dictionary<long, DateTime>();
    private bool gameAvailable;
    private readonly LiveReplay liveReplay = new LiveReplay();
    private readonly HashSet<long> missingReferences = new HashSet<long>();
    private readonly Dictionary<long, MatchCandidate> liveReferences = new Dictionary<long, MatchCandidate>();
    private readonly LiveMemoryAccess memory = new LiveMemoryAccess();
    private bool liveEnabled { get { return memory.Session != null; } }
    private string liveStatus = "조회 키가 필요한 경기 대기";
    private string[] gameFolders = new string[0];
    private Dictionary<long,long> logStarts = new Dictionary<long,long>();
    private string lastScan;
    private readonly DeadlockApi api = new DeadlockApi();
    private readonly SiteRecords site = new SiteRecords();
    private readonly Dictionary<long, string> origins = new Dictionary<long, string>();
    private readonly Dictionary<long, DateTime> firstSeen = new Dictionary<long, DateTime>();
    private HashSet<long> indexed { get { return site.ConfirmedApi; } }
    private readonly Dictionary<long, DateTime> nextIndexCheck = new Dictionary<long, DateTime>();
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15000 };
    private readonly Dictionary<long, Entry> recent = new Dictionary<long, Entry>();
    private readonly HashSet<long> finished = new HashSet<long>();
    private Dictionary<long, DateTime> accountHistory = new Dictionary<long, DateTime>();
    private KeyValuePair<long,DateTime>[] newestHistory = new KeyValuePair<long,DateTime>[0];
    private int historyLimit = 20;
    private bool moreHistory;
    private readonly Dictionary<long,string> publishedRows = new Dictionary<long,string>();
    private uint historyAccount;
    private uint savedAccount;
    private bool savedHistoryLoaded;
    private DateTime savedFetched;
    private Dictionary<long, PageMatch> savedRows = new Dictionary<long, PageMatch>();
    private uint pageAccount;
    private readonly LiveReplay pageReader = new LiveReplay();
    private Dictionary<long, PageMatch> verifiedRows = new Dictionary<long, PageMatch>();
    private PageHistory pageDecoder = new PageHistory();
    private readonly HashSet<long> noReplayIds = new HashSet<long>();
    private bool pageScanStarted;

    private Dictionary<long, PageMatch> pages = new Dictionary<long, PageMatch>();
    private readonly HashSet<long> collectionPages = new HashSet<long>();
    private readonly HashSet<long> newPages = new HashSet<long>();
    private readonly HashSet<long> pageOnly = new HashSet<long>();
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromHours(6);
    private DateTime historyRetryAfter, historyEventAfter;
    private bool historyRequested, manualHistoryRequested;
    private DateTime historyFetched;
    private bool restoredHistory;
    private bool idle;
    private uint schedulingAccount;

    private static bool GameRunning()
    {
        var games = Process.GetProcessesByName("deadlock");
        foreach (var game in games) game.Dispose();
        return games.Length != 0;
    }

    private void UpdatePolling(long priority)
    {
        uint account = GetAccount();
        bool quiet = priority == 0 && pending.Count == 0 && !urgentUntil.Keys.Any(IsUrgent)
            && !recent.Any(p => p.Value.Result == MatchResult.Sent &&
                ((!indexed.Contains(p.Key) && !accountHistory.ContainsKey(p.Key)) || !site.WasListed(account,p.Key))) && !GameRunning();
        if ((idle && !quiet) || account != schedulingAccount)
        {
            nextHealth = nextRequests;
        }
        idle = quiet;
        schedulingAccount = account;
    }
    private bool historyError;
    private string folder;
    private string preferredFolder;
    private int? cacheMatches;
    private string apiStatus = "확인 중";
    private string statusNote;
    private string lastChecked;
    private DateTime nextHealth;
    private DateTime nextRequests;
    private bool busy;
    private bool manualScan;
    private volatile bool paused;
    private bool ready;
    private string availableRelease;
    private bool scanError;
    private int guideTab;
    private bool guideSeen;
    private bool guideSuppressed;

    internal sealed class Entry
    {
        public DateTime Time;
        public DateTime? Submitted;
        public MatchResult Result;
    }

    [STAThread]
    private static void Main()
    {
        bool first;
        // Share the instance lock with older builds during migration.
        using (var instance = new Mutex(true, @"Local\deaddock.Companion", out first))
        {
            if (!first) { MessageBox.Show("deaddock 전적 수집 앱이 이미 실행 중입니다."); return; }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new Statcollector()) Application.Run(window);
        }
    }

    private Statcollector()
    {
        if (Environment.GetCommandLineArgs().Contains("--minimized")) WindowState = FormWindowState.Minimized;
        Text = "deaddockStatcollector · 전적 자동 수집";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        api.SiteAllowsUpload = site.AllowsUpload;
        api.SiteAlreadyVisible = id => site.State(id) == "반영됨" || site.WasListed(GetAccount(),id);
        site.CurrentAccount = GetAccount;
        site.RecentMatch = IsUrgent;
        ClientSize = new Size(1000, 640);
        MinimumSize = new Size(800, 520);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(view);
        Shown += Initialize;
        timer.Tick += async (sender, args) => await Refresh();
        FormClosed += (sender, args) =>
        {
            timer.Dispose();
            exit.Cancel();
            cache.Dispose();
            api.Dispose();
            site.Dispose();
        };
    }

    protected override bool ShowWithoutActivation
    {
        get { return WindowState == FormWindowState.Minimized; }
    }

    internal static bool LoadMemorySetting(string directory)
    {
        string setting = Path.Combine(directory, "live-replay.setting");
        if (File.Exists(setting)) return File.ReadAllText(setting).Trim() == "1";
        // Older releases represented OFF by deleting the enabled marker.
        bool enabled = !Directory.Exists(directory) || File.Exists(Path.Combine(directory,"live-replay.enabled"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(setting, enabled ? "1" : "0");
        return enabled;
    }

    internal static void MigrateLocalData(string localAppData, string destination)
    {
        string previous = Path.Combine(localAppData, "deaddock", "Companion");
        if (!Directory.Exists(destination) && Directory.Exists(previous))
            Directory.Move(previous, destination);
    }

    private async void Initialize(object sender, EventArgs args)
    {
        try
        {
            MigrateLocalData(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Data);
            memory.SetEnabled(LoadMemorySetting(Data));
            site.OpenCache(Path.Combine(Data,"registration-v1.tsv"));
            SelectHistoryAccount(GetAccount());
            LoadHistory();
            foreach (var row in recent.Where(p => p.Value.Submitted.HasValue && p.Value.Submitted.Value.ToUniversalTime() > DateTime.UtcNow.AddMinutes(-5)))
                urgentUntil[row.Key] = row.Value.Submitted.Value.ToUniversalTime().AddMinutes(5);
            LoadGuideSettings();
            if (File.Exists(CacheFolderFile)) preferredFolder = SteamCache.ResolveFolder(File.ReadAllText(CacheFolderFile).Trim());
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Data, "WebView2"));
            await view.EnsureCoreWebView2Async(environment);
            var web = view.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.NewWindowRequested += (s, e) => e.Handled = true;
            web.WebMessageReceived += OnMessage;
            using (var stream = typeof(Statcollector).Assembly.GetManifestResourceStream("Statcollector.html"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                EmbeddedPage.Configure(web, reader.ReadToEnd());
            web.Navigate(EmbeddedPage.Address);
        }
        catch (Exception)
        {
            if (IsDisposed) return;
            MessageBox.Show(this, "앱 화면을 열 수 없습니다. Microsoft Edge WebView2 Runtime 설치와 로컬 앱 데이터 폴더 접근 권한을 확인하세요.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private void LoadHistory()
    {
        if (!File.Exists(HistoryFile)) return;
        foreach (var line in File.ReadLines(HistoryFile))
        {
            string[] fields = line.Split('\t');
            long id;
            DateTime time;
            MatchResult result;
            if (fields.Length < 3 || !Int64.TryParse(fields[0], out id) || id <= 0
                || !DateTime.TryParseExact(fields[1], "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out time)
                || !Enum.TryParse(fields[2], out result)) continue;
            if (result == MatchResult.Waiting && !finished.Contains(id)) pending[id] = time;
            else if (result == MatchResult.Registered || result == MatchResult.Sent)
            {
                pending.Remove(id);
                finished.Add(id);
            }
            else continue;
            recent[id] = new Entry { Time = time, Result = result };
            DateTime sent;
            if (result == MatchResult.Sent && fields.Length >= 4 && DateTime.TryParseExact(fields[3], "o",
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out sent)) recent[id].Submitted = sent.ToLocalTime();
            DateTime discovered;
            if (fields.Length >= 5 && DateTime.TryParseExact(fields[4], "o", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out discovered)) firstSeen[id] = discovered.ToLocalTime();
        }
        TrimHistory();
    }

    private void TrimHistory()
    {
        var active = ActiveMatches(historyAccount);
        foreach (long id in recent.Where(pair => !pages.ContainsKey(pair.Key) && !active.Contains(pair.Key))
            .OrderByDescending(pair => pair.Value.Time).Skip(60).Select(pair => pair.Key).ToArray()) recent.Remove(id);
    }

    private void LoadGuideSettings()
    {
        string file = Path.Combine(Data, "guide.txt");
        if (!File.Exists(file)) return;
        string[] values = File.ReadAllText(file).Split(':');
        if (values.Length != 2 || !Int32.TryParse(values[0], out guideTab) || guideTab < 0 || guideTab > 3)
        {
            guideTab = 0;
            return;
        }
        guideSeen = true;
        guideSuppressed = values[1] == "1";
    }

    private void Record(MatchCandidate match, MatchResult result)
    {
        recent[match.Id] = new Entry { Time = match.Detected, Result = result,
            Submitted = result == MatchResult.Sent ? (DateTime?)DateTime.Now : null };
        if (result != MatchResult.Registered && result != MatchResult.Sent) return;
        checkingEnd.Remove(match.Id);
        finished.Add(match.Id);
        collectionPages.Remove(match.Id);
        missingReferences.Remove(match.Id);
        liveReferences.Remove(match.Id);
        pending.Remove(match.Id);
        retry.Remove(match.Id);
        SaveRecord(match, result);
    }

    private void SaveRecord(MatchCandidate match, MatchResult result)
    {
        try
        {
            if (pageOnly.Contains(match.Id) && result != MatchResult.Sent) return;
            File.AppendAllText(HistoryFile, String.Format(CultureInfo.InvariantCulture,
                "{0}\t{1:o}\t{2}\t{3}\t{4}{5}", match.Id, match.Detected, result, result == MatchResult.Sent ?
                recent[match.Id].Submitted.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : "",
                firstSeen.ContainsKey(match.Id) ? firstSeen[match.Id].ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : "", Environment.NewLine));
        }
        catch (IOException) { statusNote = "처리 기록을 디스크에 저장할 수 없습니다."; }
        catch (UnauthorizedAccessException) { statusNote = "처리 기록을 디스크에 저장할 수 없습니다."; }
    }

    private readonly SemaphoreSlim manualUpdate = new SemaphoreSlim(0, 1);
    private bool installingUpdate;
    private async Task InstallUpdate()
    {
        if(installingUpdate) return;
        installingUpdate=true;
        bool wasPaused=paused;
        string folder=null;
        Send(new {type="update-install", busy=true, text="새 버전을 다운로드하고 검증하는 중입니다."});
        try {
            folder=await AppUpdate.Prepare(availableRelease,exit.Token);
            paused=true;
            while(busy) await Task.Delay(100,exit.Token);
            if(!site.Flush()) throw new IOException("수집 상태를 저장하지 못했습니다.");
            File.WriteAllText(Environment.GetEnvironmentVariable(AppUpdate.RequestVariable),folder);
            Environment.ExitCode=42;
            Close();
        } catch(Exception error) {
            paused=wasPaused;
            if(folder!=null) {try {Directory.Delete(folder,true);} catch(IOException) {} catch(UnauthorizedAccessException) {}}
            if(!exit.IsCancellationRequested) {
                Notify("업데이트하지 못했습니다. 기존 버전을 계속 사용합니다. " + error.Message);
                Send(new {type="update-install",busy=false,text="업데이트 실패 · 기존 버전 유지"});
            }
        } finally {installingUpdate=false;}
    }
    private async void WatchUpdates()
    {
        var token = exit.Token;
        try
        {
            using (var updates = new ReleaseUpdates(Data))
            {
                bool manual = false;
                while (!token.IsCancellationRequested)
                {
                    bool announce = false;
                    Send(new { type = "release-checking" });
                    try { announce = await updates.CheckAsync(DateTime.UtcNow, token, manual); }
                    catch (System.Net.Http.HttpRequestException) { }
                    catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
                    catch (ArgumentException) { } // Unsupported release metadata.
                    catch (InvalidOperationException) { }
                    availableRelease = updates.Available;
                    Send(new { type = "release", tag = availableRelease, announce, manual, confirmed = updates.Confirmed });
                    var delay = updates.Delay(DateTime.UtcNow);
                    manual = delay > TimeSpan.Zero && await manualUpdate.WaitAsync(delay, token);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        if (!token.IsCancellationRequested) Send(new { type = "release", tag = availableRelease, manual = true, confirmed = false });
    }

    private async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != EmbeddedPage.Address || IsDisposed) return;
        string message;
        try { message = args.TryGetWebMessageAsString(); }
        catch (ArgumentException) { return; }
        if (message == "ready")
        {
            if (ready) return;
            ready = true;
            Send(new { type = "installed", tag = ReleaseUpdates.CurrentTag });
            SelectHistoryAccount(GetAccount());
            PublishState();
            timer.Start();
            WatchEndLog();
            WatchUpdates();
            string updateReady=Environment.GetEnvironmentVariable(AppUpdate.ReadyVariable);
            if(!String.IsNullOrEmpty(updateReady)) File.WriteAllText(updateReady,ReleaseUpdates.CurrentTag);
            await Refresh();
        }
        else if (message == "release-check")
        {
            if (manualUpdate.CurrentCount == 0) manualUpdate.Release();
        }
        else if (message == "release-download" && availableRelease != null)
            await InstallUpdate();
        else if (message == "more-history" && moreHistory)
        {
            historyLimit += 20;
            Publish();
        }
        else if (message == "toggle")
        {
            paused = !paused;
            Notify(paused ? "수집을 일시정지했습니다." : "수집을 재개했습니다.");
            Publish();
            if (!paused) await Refresh();
        }
        else if (message == "folder" && folder != null && Directory.Exists(folder))
            Launch("explorer.exe", "\"" + folder + "\"");
        else if (message == "choose-folder") await ChooseCacheFolder();
        else if (message == "live:on" || message == "live:off")
        {
            memory.SetEnabled(message == "live:on");
            if (!liveEnabled)
            {
                liveReferences.Clear();
                pageDecoder = new PageHistory();
                nextMetadataProbe.Clear();
            }
            try
            {
                File.WriteAllText(Path.Combine(Data, "live-replay.setting"), liveEnabled ? "1" : "0");
                Notify(liveEnabled ? "실시간 참조 감지를 켰습니다." : "실시간 참조 감지를 껐습니다.");
            }
            catch (IOException) { statusNote = "실시간 감지 설정을 저장하지 못했습니다."; }
            catch (UnauthorizedAccessException) { statusNote = "실시간 감지 설정을 저장하지 못했습니다."; }
            Publish();
            if (liveEnabled && !paused) await Refresh();
        }
        else if (message == "scan" && !busy && !paused)
        {
            await Refresh(manual: true);

        }
        else if (message.StartsWith("replays:", StringComparison.Ordinal))
        {
            int index;
            if (Int32.TryParse(message.Substring(8), out index) && index >= 0 && index < gameFolders.Length)
            {
                string path = Path.Combine(gameFolders[index], "replays");
                if (Directory.Exists(path)) Launch("explorer.exe", "\"" + path + "\"");
            }
        }
        else if (message == "auto-folder") await SetCacheFolder(null);
        else if (message == "launch-game") LaunchGame();
        else if (message == "records")
        {
            uint account = GetAccount();
            if (account != 0) OpenRecords(account.ToString(CultureInfo.InvariantCulture));
            else Send(new { type = "accountInput" });
        }
        else if (message.StartsWith("records:", StringComparison.Ordinal) && message.Length < 300)
        {
            string query = AccountQuery(message.Substring(8));
            if (query != null)
            {
                Send(new { type = "accountAccepted" });
                OpenRecords(query);
            }
            else Send(new { type = "accountInvalid" });
        }
        else if (message == "health")
        {
            nextHealth = DateTime.MinValue;
            await Refresh(healthOnly: true);
            Notify("Deadlock API · " + apiStatus);
        }
        else if (Regex.IsMatch(message, @"^guide:[0-3]:[01]$"))
        {
            guideSeen = true;
            guideTab = message[6] - '0';
            guideSuppressed = message[8] == '1';
            try { File.WriteAllText(Path.Combine(Data, "guide.txt"), message.Substring(6)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        else if (message.StartsWith("retry:", StringComparison.Ordinal))
        {
            long id;
            if (Int64.TryParse(message.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out id)
                && recent.ContainsKey(id) && !finished.Contains(id) && !paused && !busy)
            {
                await Refresh(priority: id);
                Notify("경기 #" + id + " · " + (apiStatus == "연결 정상" ? "현재 처리 상태를 확인하세요." : apiStatus));
            }
        }
    }

    private void OpenRecords(string query)
    {
        Launch("https://deaddock.com/?view=records&type=player&q=" + Uri.EscapeDataString(query), null);
    }

    private async Task ChooseCacheFolder()
    {
        using (var picker = new FolderBrowserDialog
        {
            Description = "Steam의 appcache\\httpcache 폴더를 선택하세요.",
            SelectedPath = folder ?? "",
            ShowNewFolderButton = false
        })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            string selected = SteamCache.ResolveFolder(picker.SelectedPath);
            if (selected == null)
            {
                Send(new { type = "notice", message = "Steam의 appcache\\httpcache 폴더를 직접 선택하세요." });
                return;
            }
            await SetCacheFolder(selected);
        }
    }

    private async Task SetCacheFolder(string selected)
    {
        preferredFolder = selected;
        folder = selected ?? SteamCache.FindFolder();
        cacheMatches = null;
        scanError = false;
        try
        {
            File.WriteAllText(CacheFolderFile, selected ?? "");
            Send(new { type = "notice", message = selected == null ? "자동 탐색으로 복원했습니다." : "캐시 폴더를 지정했습니다." });
        }
        catch (IOException) { Send(new { type = "notice", message = "선택한 폴더를 다음 실행을 위해 저장하지 못했습니다." }); }
        catch (UnauthorizedAccessException) { Send(new { type = "notice", message = "선택한 폴더를 다음 실행을 위해 저장하지 못했습니다." }); }
        Publish();
        if (!paused) await Refresh();
    }

    internal static string AccountQuery(string input)
    {
        const ulong steamBase = 76561197960265728UL;
        string value = input.Trim();
        ulong numeric;
        if (UInt64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out numeric))
        {
            if (numeric > steamBase) numeric -= steamBase;
            return numeric > 0 && numeric <= UInt32.MaxValue ? numeric.ToString(CultureInfo.InvariantCulture) : null;
        }
        Uri uri;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")
            || (uri.Host != "steamcommunity.com" && uri.Host != "www.steamcommunity.com")
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        Match match = Regex.Match(uri.AbsolutePath, @"^/(profiles|id)/([A-Za-z0-9_-]{1,64})/?$", RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        if (match.Groups[1].Value == "profiles")
        {
            string id = match.Groups[2].Value;
            return id.Length == 17 && id.All(Char.IsDigit) ? AccountQuery(id) : null;
        }
        return "https://steamcommunity.com/id/" + match.Groups[2].Value + "/";
    }

    private DateTime nextGameLaunch;

    private void LaunchGame()
    {
        if (DateTime.UtcNow < nextGameLaunch) { Notify("Steam에서 실행을 준비 중입니다."); return; }
        if (GameRunning()) { Notify("Deadlock이 이미 실행 중입니다. 종료한 뒤 이 버튼으로 다시 실행하세요."); return; }
        try
        {
            string steam = SteamCache.InstallationFolders().Where(p => !String.IsNullOrWhiteSpace(p))
                .Select(p => Path.Combine(p, "steam.exe")).FirstOrDefault(File.Exists);
            if (steam == null) { Notify("Steam 설치 경로를 찾지 못했습니다."); return; }
            using (Process.Start(SteamLaunchOptions.Request(steam))) { }
            nextGameLaunch = DateTime.UtcNow.AddSeconds(10);
            Notify("Steam에 Deadlock 실행을 요청했습니다.");
        }
        catch (Win32Exception) { Notify("Deadlock 실행을 요청하지 못했습니다. Steam 설치 상태를 확인하세요."); }
    }

    private void Launch(string target, string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(target) { UseShellExecute = true };
            if (arguments != null) start.Arguments = arguments;
            using (Process.Start(start)) { }
        }
        catch (Win32Exception) { Send(new { type = "notice", message = "파일 탐색기 또는 기본 브라우저를 열 수 없습니다." }); }
    }

    private static uint GetAccount()
    {
        try { return SteamCache.ActiveAccount(); }
        catch (System.Security.SecurityException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
        catch (IOException) { return 0; }
    }

    private string PageFile(uint account)
    {
        return Path.Combine(Data, "pages-" + account.ToString(CultureInfo.InvariantCulture) + ".tsv");
    }

    private void LoadPages(uint account)
    {
        if (account == 0 || !File.Exists(PageFile(account))) return;
        foreach (string line in File.ReadLines(PageFile(account)))
        {
            var fields = line.Split('\t');
            long id, start; int hero, duration;
            if ((fields.Length == 5 || fields.Length == 6) && long.TryParse(fields[0], out id) && id > 0 &&
                long.TryParse(fields[1], out start) && start >= 1577836800 && start <= uint.MaxValue &&
                int.TryParse(fields[2], out hero) && hero > 0)
                StorePage(id, new PageMatch { Start=start, Hero=hero, Duration=fields.Length==6 && Int32.TryParse(fields[5],out duration) ? duration : 0, Mode=fields[3], Outcome=fields[4] });
        }
    }

    private void StorePage(long id, PageMatch page)
    {
        if (!pages.ContainsKey(id))
        {
            newPages.Add(id);
            collectionPages.Add(id);
        }
        pages[id] = page;
    }

    // Restore source labels once for archived matches loaded from disk.
    private bool NeedsCollectionSource(long id)
    {
        return !finished.Contains(id) || !origins.ContainsKey(id);
    }

    private readonly Dictionary<string,MatchEndLog> endLogs = new Dictionary<string,MatchEndLog>();
    private readonly Dictionary<long,DateTime> urgentUntil = new Dictionary<long,DateTime>();
    private readonly HashSet<long> checkingEnd = new HashSet<long>();
    private long queuedEnd;
    private readonly Dictionary<long,DateTime> nextMetadataProbe = new Dictionary<long,DateTime>();

    private bool IsUrgent(long id)
    {
        DateTime until;
        return urgentUntil.TryGetValue(id,out until) && DateTime.UtcNow < until;
    }

    private void Prioritize(long id)
    {
        urgentUntil[id] = DateTime.UtcNow.AddMinutes(5);
        nextIndexCheck.Remove(id);
        site.Prioritize(id);
        retry.Remove(id);
    }

    private async void RefreshEnded(long id) { await Refresh(priority:id); }

    private void OnMatchEnded(long id)
    {
        Prioritize(id);
        uint account = GetAccount();
        if (account != 0 && account == historyAccount) historyRequested = true;
        site.Track(account,id);
        if (!finished.Contains(id))
        {
            var now = DateTime.Now;
            checkingEnd.Add(id);
            if (!firstSeen.ContainsKey(id)) firstSeen[id]=now;
            pending[id]=now;
            recent[id]=new Entry { Time=now, Result=MatchResult.Waiting };
            origins[id]="게임 종료 로그";
            SaveRecord(new MatchCandidate { Id=id, Detected=now },MatchResult.Waiting);
        }
        queuedEnd=id;
        PublishState();
    }

    private DateTime fastPagesUntil = DateTime.Now.AddMinutes(2);

    private async void WatchEndLog()
    {
        var token = exit.Token;
        string[] games = GameFiles.GameFolders(SteamCache.ResolveFolder(preferredFolder) ?? SteamCache.FindFolder()).ToArray();
        try
        {
            while (!token.IsCancellationRequested)
            {
                foreach (string game in gameFolders.Length == 0 ? games : gameFolders)
                {
                    MatchEndLog log;
                    if (!endLogs.TryGetValue(game,out log)) endLogs[game]=log=new MatchEndLog();
                    List<long> ended;
                    try { ended = await Task.Run(() => log.Poll(Path.Combine(game,"console.log"),DateTime.Now),token); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if (paused || token.IsCancellationRequested) continue;
                    DateTime until = log.LastHistoryResponse.AddMinutes(2);
                    if (until > fastPagesUntil) fastPagesUntil = until;
                    foreach (long id in ended) OnMatchEnded(id);
                }
                if (queuedEnd!=0 && !busy && !paused)
                {
                    long id=queuedEnd;
                    queuedEnd=0;
                    RefreshEnded(id);
                }
                await Task.Delay(500,token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async void StartPageWatcher()
    {
        pageScanStarted = true;
        var token = exit.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                uint account = pageAccount;
                string[] games = gameFolders;
                object session = memory.Session;
                if (session != null && !paused && account != 0 && games.Length > 0 && GetAccount() == account)
                {
                    pageDecoder.Known = account == historyAccount ? verifiedRows : new Dictionary<long,PageMatch>();
                    var loggedTargets = logStarts.Where(p => pending.ContainsKey(p.Key) && !finished.Contains(p.Key)
                        && !liveReferences.ContainsKey(p.Key) && (!nextMetadataProbe.ContainsKey(p.Key) || DateTime.UtcNow >= nextMetadataProbe[p.Key]))
                        .ToDictionary(p => p.Key, p => p.Value);
                    bool quiet = DateTime.Now >= fastPagesUntil;
                    pageDecoder.PendingRows = liveEnabled ? pages.Where(p => p.Value.Duration==0 && !finished.Contains(p.Key))
                        .OrderByDescending(p => p.Value.Start).Take(4).ToDictionary(p => p.Key,p => p.Value) : new Dictionary<long,PageMatch>();
                    var targets = liveEnabled ? pending.Keys.Where(id => pages.ContainsKey(id) &&
                        !finished.Contains(id) && !liveReferences.ContainsKey(id) &&
                        (!nextMetadataProbe.ContainsKey(id) || DateTime.UtcNow >= nextMetadataProbe[id]))
                        .GroupBy(id => pages[id].Start).Where(g => g.Count() == 1).ToDictionary(g => g.Key,g => new KeyValuePair<long,int>(g.First(),pages[g.First()].Duration))
                        : null;
                    var decoder = pageDecoder;
                    long previousRequests = decoder.OwnPageRequests;
                    var replies = await Task.Run(() => memory.Scan(session, () => !paused && !token.IsCancellationRequested,
                        active => pageReader.Scan(games, noReplayIds, active, decoder, account, quiet, targets, loggedTargets)), token);
                    if (memory.Session == session && !paused && account == pageDecoder.Owner && account == pageAccount && account == GetAccount())
                    {
                        // An account-matched history request also signals pagination when console logging is off.
                        if (decoder.OwnPageRequests > previousRequests)
                            fastPagesUntil = DateTime.Now.AddMinutes(2);
                        var fresh = pageDecoder.Found.Where(p => !pages.ContainsKey(p.Key) ||
                            (pages[p.Key].Duration==0 && p.Value.Duration>0 && pages[p.Key].Start==p.Value.Start && pages[p.Key].Hero==p.Value.Hero)).ToArray();
                        bool recovered = false;
                        foreach (var candidate in replies)
                        {
                            if (!liveEnabled || paused || GetAccount()!=account) break;
                            if (finished.Contains(candidate.Id) || liveReferences.ContainsKey(candidate.Id) ||
                                (nextMetadataProbe.ContainsKey(candidate.Id) && DateTime.UtcNow < nextMetadataProbe[candidate.Id])) continue;
                            nextMetadataProbe[candidate.Id] = DateTime.UtcNow.AddMinutes(2);
                            bool verified = false;
                            try { verified = await api.VerifyMetadata(candidate,token); }
                            catch (System.Net.Http.HttpRequestException) { }
                            catch (IOException) { }
                            catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
                            DeadlockApi.TraceMatch(candidate.Id,"Valve metadata verified="+verified);
                            if (!verified || paused || memory.Session != session || finished.Contains(candidate.Id) || GetAccount()!=account || pageAccount!=account) continue;
                            liveReferences[candidate.Id] = candidate;
                            retry.Remove(candidate.Id);
                            recovered = true;
                        }
                        if (memory.Session != session) continue;
                        if (fresh.Length > 0)
                        {
                            if (account == historyAccount && fresh.Any(p => !pages.ContainsKey(p.Key) && !accountHistory.ContainsKey(p.Key))) historyRequested = true;
                            File.AppendAllLines(PageFile(account), fresh.Select(p => String.Join("\t", p.Key,p.Value.Start,p.Value.Hero,p.Value.Mode,p.Value.Outcome,p.Value.Duration)));
                            foreach (var row in fresh)
                            {
                                StorePage(row.Key, row.Value);
                                site.Track(account,row.Key);
                                if (finished.Contains(row.Key) || recent.ContainsKey(row.Key)) continue;
                                pageOnly.Add(row.Key);
                                DateTime start = DateTimeOffset.FromUnixTimeSeconds(row.Value.Start).LocalDateTime;
                                recent[row.Key] = new Entry { Time=start, Result=MatchResult.Waiting };
                                origins[row.Key] = "게임 전적 페이지";
                            }
                            Publish();
                        }
                        if ((recovered || fresh.Length > 0) && !busy) await Refresh();
                    }
                }
                await Task.Delay(1500,token);
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { if (!token.IsCancellationRequested) Notify("게임 연결을 다시 확인합니다."); }
        catch (IOException) { Notify("전적 페이지 기록을 저장할 수 없습니다."); }
        catch (UnauthorizedAccessException) { Notify("전적 페이지 기록 접근을 확인하세요."); }
        finally { pageScanStarted = false; }
    }

    private void ApplyHistory(Dictionary<long,PageMatch> rows)
    {
        verifiedRows = rows;
        accountHistory = rows.ToDictionary(p => p.Key,p => DateTimeOffset.FromUnixTimeSeconds(p.Value.Start).LocalDateTime);
        newestHistory = accountHistory.OrderByDescending(p => p.Value).ThenByDescending(p => p.Key).ToArray();
    }

    private void SelectHistoryAccount(uint account)
    {
        if (historyAccount == account) return;
        if (account != 0) HistorySnapshot.RememberAccount(Data, account);
        savedHistoryLoaded = false;
        historyAccount = account;
        historyLimit = 20;
        historyError = historyRequested = manualHistoryRequested = false;
        historyRetryAfter = historyEventAfter = historyFetched = DateTime.MinValue;
        var rows = new Dictionary<long,PageMatch>();
        restoredHistory = account != 0 && HistorySnapshot.Read(Data, account, out historyFetched, out rows);
        ApplyHistory(rows);
    }

    private async Task RefreshAccountHistory(CancellationToken token)
    {
        uint account = historyAccount;
        var now = DateTime.UtcNow;
        if (account == 0 || now < historyRetryAfter || now < api.HistoryRetryAt) return;
        if (!manualHistoryRequested && (!historyRequested || now < historyEventAfter)
            && now - historyFetched < HistoryInterval) return;
        historyRequested = manualHistoryRequested = false;
        historyEventAfter = now.AddSeconds(30);
        try
        {
            var rows = await api.PlayerHistory(account, token);
            if (GetAccount() != account || historyAccount != account) return;
            if (historyFetched != DateTime.MinValue)
                foreach (long id in rows.Keys.Where(id => !accountHistory.ContainsKey(id))) site.Track(account,id);
            ApplyHistory(rows);
            historyFetched = DateTime.UtcNow;
            restoredHistory = false;
            historyError = false;
            if (!HistorySnapshot.Write(Data,account,historyFetched,rows))
                statusNote = "최근 전적을 로컬에 저장하지 못했습니다.";
            return;
        }
        catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        catch (System.Net.Http.HttpRequestException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        historyError = historyRequested = true;
        historyRetryAfter = DateTime.UtcNow.AddMinutes(2);
    }

    private HashSet<long> ActiveMatches(uint account)
    {
        var active = new HashSet<long>(site.Tracked(account));
        active.UnionWith(checkingEnd);
        active.UnionWith(pending.Keys.Where(id => !recent.ContainsKey(id) || recent[id].Result != MatchResult.Failed));
        active.UnionWith(recent.Where(p => p.Value.Result == MatchResult.Sent &&
            (!site.WasListed(account,p.Key) || (!indexed.Contains(p.Key) && !accountHistory.ContainsKey(p.Key)))).Select(p => p.Key));
        return active;
    }

    private Dictionary<long,Entry> DisplayMatches(uint account)
    {
        var active = ActiveMatches(account);
        var history = account == historyAccount ? newestHistory.Where(p => !pages.ContainsKey(p.Key) && !checkingEnd.Contains(p.Key))
            .Take(historyLimit+1).ToDictionary(p => p.Key,p => p.Value) : new Dictionary<long,DateTime>();
        var combined = MergeHistory(recent,history);
        foreach (long id in active)
        {
            DateTime played;
            if (!combined.ContainsKey(id) && account == historyAccount && accountHistory.TryGetValue(id,out played))
                combined[id] = new Entry { Time=played, Result=MatchResult.Registered };
        }
        var ordered = combined.Where(p => !pageOnly.Contains(p.Key) || pageAccount == account)
            .OrderByDescending(p => account == historyAccount && accountHistory.ContainsKey(p.Key)
                ? accountHistory[p.Key] : p.Value.Time).ThenByDescending(p => p.Key).ToArray();
        var visible = ordered.Take(historyLimit).Concat(ordered.Skip(historyLimit).Where(p => active.Contains(p.Key)))
            .ToDictionary(p => p.Key,p => p.Value);
        moreHistory = visible.Count < ordered.Length || (account == historyAccount && newestHistory.Length > historyLimit && visible.Count < newestHistory.Length);
        return visible;
    }

    internal static Dictionary<long, Entry> MergeHistory(Dictionary<long, Entry> local, Dictionary<long, DateTime> registered)
    {
        var combined = new Dictionary<long, Entry>(local);
        foreach (var match in registered)
        {
            Entry previous;
            if (local.TryGetValue(match.Key, out previous) && previous.Result == MatchResult.Sent) continue;
            combined[match.Key] = new Entry { Time = match.Value, Result = MatchResult.Registered };
        }
        return combined;
    }

    private async Task Refresh(long priority = 0, bool healthOnly = false, bool manual = false)
    {
        if (busy || exit.IsCancellationRequested || (paused && !healthOnly)) return;
        busy = true;
        manualScan = manual;
        int discoveredCount = 0, sentCount = 0;
        bool scanned = false;
        Publish();
        var token = exit.Token;
        try
        {
            SelectHistoryAccount(GetAccount());
            if (manual) manualHistoryRequested = true;
            UpdatePolling(priority);
            if (DateTime.UtcNow >= nextHealth && DateTime.UtcNow >= api.RetryAt)
            {
                nextHealth = DateTime.UtcNow.AddMinutes(1);
                try { apiStatus = await api.Health(token); }
                catch (OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    apiStatus = "응답 시간 초과";
                }
                catch (System.Net.Http.HttpRequestException) { apiStatus = "연결 실패"; }
                catch (ArgumentException) { apiStatus = "응답 확인 필요"; }
                catch (InvalidOperationException) { apiStatus = "응답 확인 필요"; }
                lastChecked = DateTime.Now.ToString("HH:mm");
                if (apiStatus == "연결 정상") nextHealth = DateTime.UtcNow.AddMinutes(idle ? 30 : 5);
                Publish();
            }
            if (!paused && !healthOnly && apiStatus == "연결 정상")
            {
                await RefreshAccountHistory(token);
                Publish();
            }
            if (paused || healthOnly) return;
            string newFolder = SteamCache.ResolveFolder(preferredFolder) ?? SteamCache.FindFolder();
            if (!String.Equals(folder, newFolder, StringComparison.OrdinalIgnoreCase)) cacheMatches = null;
            folder = newFolder;
            scanError = false;
            string scanFolder = folder;
            uint scanAccount = GetAccount();
            if (pageAccount != scanAccount)
            {
                foreach (long id in pageOnly)
                {
                    pending.Remove(id); retry.Remove(id);
                    Entry previous;
                    bool sent = recent.TryGetValue(id, out previous) && previous.Result == MatchResult.Sent;
                    if (!sent) { recent.Remove(id); finished.Remove(id); }
                    missingReferences.Remove(id); liveReferences.Remove(id); origins.Remove(id); firstSeen.Remove(id);
                }
                pageOnly.Clear(); collectionPages.Clear(); newPages.Clear(); pages.Clear(); nextMetadataProbe.Clear(); pageAccount = scanAccount;
                LoadPages(scanAccount);
            }
            if (scanAccount == 0)
            {
                if (manual) Notify("Steam 로그인 후 경기 정보를 다시 확인할 수 있습니다.");
                return;
            }
            var local = await Task.Run(() =>
            {
                var found = new List<MatchCandidate>();
                var games = GameFiles.GameFolders(scanFolder).ToArray();
                foreach (var game in games)
                {
                    try { found.AddRange(gameFiles.Scan(game, token)); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return new { games, found };
            }, token);
            if (scanAccount != GetAccount()) return;
            logStarts = local.found.Where(m => m.Source == "게임 로그").GroupBy(m => m.Id)
                .ToDictionary(g => g.Key, g => new DateTimeOffset(g.Min(m => m.Detected)).ToUnixTimeSeconds());

            foreach (long id in newPages)
            {
                Entry old;
                if (!indexed.Contains(id) && finished.Contains(id) &&
                    recent.TryGetValue(id, out old) && old.Result == MatchResult.Registered)
                {
                    finished.Remove(id);
                    recent.Remove(id);
                    collectionPages.Add(id);
                }
            }
            newPages.Clear();
            local.found.RemoveAll(item => !NeedsCollectionSource(item.Id));
            var independent = new HashSet<long>(local.found.Select(m => m.Id));
            foreach (long id in collectionPages)
            {
                if (!recent.ContainsKey(id) && !pending.ContainsKey(id) && !finished.Contains(id) && !independent.Contains(id))
                    pageOnly.Add(id);
                local.found.Add(new MatchCandidate { Id = id, Detected = DateTimeOffset.FromUnixTimeSeconds(pages[id].Start).LocalDateTime,
                    Source = "게임 전적 페이지" });
            }
            gameAvailable = local.games.Length > 0;
            gameFolders = local.games;
            if (!pageScanStarted) StartPageWatcher();
            MatchCandidate[] cached = new MatchCandidate[0];
            try
            {
                if (scanFolder != null) cached = await Task.Run(() => cache.Scan(scanFolder, token, manual || priority > 0).ToArray(), token);
            }
            catch (IOException) { scanError = true; }
            catch (UnauthorizedAccessException) { scanError = true; }
            if (!String.Equals(folder, scanFolder, StringComparison.OrdinalIgnoreCase)) return;
            cacheMatches = cached.Length;
            scanned = true;
            if (liveEnabled && !paused)
            {
                var wanted = new HashSet<long>(missingReferences);
                wanted.ExceptWith(liveReferences.Keys);
                object session = memory.Session;
                var found = await liveReplay.ScanKeysAsync(memory, session, local.games, wanted,
                    () => !paused && !token.IsCancellationRequested, token);
                liveStatus = liveReplay.Status;
                if (memory.Session == session && !paused)
                    foreach (var reference in found)
                    {
                        MatchCandidate existing;
                        if (liveReferences.TryGetValue(reference.Id, out existing) && existing.Cluster == reference.Cluster)
                        {
                            existing.Metadata = existing.Metadata ?? reference.Metadata;
                            existing.Replay = existing.Replay ?? reference.Replay;
                        }
                        else liveReferences[reference.Id] = reference;
                        retry.Remove(reference.Id);
                    }
            }
            var liveBatch = new HashSet<MatchCandidate>(liveReferences.Values);
            var matches = liveBatch.Concat(cached).Where(item => NeedsCollectionSource(item.Id)).Concat(local.found).Concat(pending.Select(p => new MatchCandidate { Id = p.Key, Detected = p.Value }))
                .GroupBy(item => item.Id).Select(group => {
                    var candidate = group.FirstOrDefault(m => m.Metadata.HasValue || m.Replay.HasValue) ?? group.First();
                    var sources = group.Select(item => liveBatch.Contains(item) ? item.Source ?? "실시간 참조" : item.Source)
                        .Where(s => !String.IsNullOrEmpty(s)).Distinct().ToArray();
                    if (sources.Length > 0) origins[group.Key] = String.Join(", ", sources);
                    candidate.Detected = group.Max(item => item.Detected);
                    return candidate;
                }).OrderByDescending(item => item.Detected).ToArray();
            foreach (var match in matches)
            {
                if (finished.Contains(match.Id))
                {
                    collectionPages.Remove(match.Id);
                    continue;
                }
                if (!pending.ContainsKey(match.Id))
                {
                    discoveredCount++;
                    // Previously registered replay files on disk are archive entries.
                    // The end watcher and live history-page watcher track fresh discoveries directly.
                    if (!indexed.Contains(match.Id) && !accountHistory.ContainsKey(match.Id))
                    {
                        site.Track(scanAccount,match.Id);
                        if (scanAccount == historyAccount && !pages.ContainsKey(match.Id)) historyRequested = true;
                    }
                    pending[match.Id] = match.Detected;
                    firstSeen[match.Id] = DateTime.Now;
                    SaveRecord(match, MatchResult.Waiting);
                }
                if (indexed.Contains(match.Id)) Record(match, MatchResult.Registered);
                else if (historyAccount != 0 && !checkingEnd.Contains(match.Id) && !pages.ContainsKey(match.Id) && accountHistory.ContainsKey(match.Id)) Record(match, MatchResult.Registered);
                else if (!recent.ContainsKey(match.Id))
                    recent[match.Id] = new Entry { Time = match.Detected, Result = MatchResult.Waiting };
            }
            Publish();
            var candidates = matches.Where(item => !finished.Contains(item.Id)
                && (item.Id == priority || ((!retry.ContainsKey(item.Id) || DateTime.UtcNow >= retry[item.Id])
                    && (!recent.ContainsKey(item.Id) || recent[item.Id].Result != MatchResult.Failed))))
                .OrderByDescending(item => item.Id == priority).ThenByDescending(item => IsUrgent(item.Id)).ThenBy(item => retry.ContainsKey(item.Id) ? retry[item.Id] : DateTime.MinValue).Take(12).ToArray();
            bool apiReady = apiStatus == "연결 정상" && DateTime.UtcNow >= nextRequests && DateTime.UtcNow >= api.RetryAt;
            var sendable = new HashSet<long>(candidates.Where(m => apiReady && (m.Metadata.HasValue || m.Replay.HasValue)).Select(m => m.Id));
            var active = ActiveMatches(scanAccount).OrderByDescending(IsUrgent).ThenByDescending(id => id).ToArray();
            var due = active.Where(id => !site.WasListed(scanAccount,id) && !sendable.Contains(id) && site.Due(id)).ToArray();
            foreach (long id in due.Where(IsUrgent).Take(3).Concat(due.Where(id => !IsUrgent(id)).Take(1)).Take(3))
            {
                if (paused) break;
                await site.Check(id, token, urgent:IsUrgent(id));
                Publish();
                if (queuedEnd!=0) break;
            }
            if (!paused && queuedEnd==0)
                await site.CheckList(scanAccount, active, token, manual);
            if (apiStatus != "연결 정상" || DateTime.UtcNow < nextRequests || DateTime.UtcNow < api.RetryAt) return;
            var accepted = recent.Where(p => p.Value.Result == MatchResult.Sent && !indexed.Contains(p.Key) &&
                (IsUrgent(p.Key) || !accountHistory.ContainsKey(p.Key) || pages.ContainsKey(p.Key)) && (!nextIndexCheck.ContainsKey(p.Key) || nextIndexCheck[p.Key] <= DateTime.UtcNow))
                .OrderByDescending(p => IsUrgent(p.Key)).ThenByDescending(p => p.Value.Time).Select(p => p.Key).FirstOrDefault();
            if (!paused && accepted > 0)
            {
                nextIndexCheck[accepted] = IsUrgent(accepted) ? DateTime.UtcNow.AddSeconds(15) : DateTime.UtcNow.AddMinutes(5);
                if (await api.LookupRegistration(accepted, token) == MatchResult.Registered) site.RememberApi(accepted);
                Publish();
            }
            foreach (var match in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (paused || DateTime.UtcNow < api.RetryAt || !String.Equals(folder, scanFolder, StringComparison.OrdinalIgnoreCase)) break;
                if (queuedEnd!=0 && queuedEnd!=match.Id) break;
                bool fromLive = liveBatch.Contains(match);
                MatchResult result = await api.Process(match, () => !paused && scanAccount != 0 && GetAccount() == scanAccount && (!fromLive || liveEnabled) && !token.IsCancellationRequested
                    && String.Equals(folder, scanFolder, StringComparison.OrdinalIgnoreCase), token, id => missingReferences.Add(id));
                if (result == MatchResult.Registered) site.RememberApi(match.Id);
                DeadlockApi.TraceMatch(match.Id,"Result "+result);
                Record(match, result);
                checkingEnd.Remove(match.Id);
                if (result == MatchResult.Sent) { sentCount++; Prioritize(match.Id); }
                Publish();
                if (result == MatchResult.Waiting || result == MatchResult.NeedReference)
                    retry[match.Id] = IsUrgent(match.Id) ? DateTime.UtcNow.AddSeconds(15) : DateTime.UtcNow.AddMinutes(site.State(match.Id) == "반영됨" ? 60 : result == MatchResult.Waiting ? 1 : 5);
                if (DateTime.UtcNow < api.RetryAt) break;
            }
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested) DeferRequests("응답 시간 초과");
        }
        catch (System.Net.Http.HttpRequestException) { DeferRequests("연결 실패"); }
        catch (ArgumentException) { DeferRequests("응답 확인 필요"); }
        catch (InvalidOperationException) { if (!token.IsCancellationRequested) DeferRequests("응답 확인 필요"); }
        catch (IOException) { scanError = true; }
        catch (UnauthorizedAccessException) { scanError = true; }
        catch (System.Security.SecurityException) { scanError = true; }
        finally
        {
            foreach (long id in urgentUntil.Keys.Where(id => !IsUrgent(id)).ToArray()) urgentUntil.Remove(id);
            if (!site.Flush()) statusNote="등록 확인 결과를 로컬에 저장하지 못했습니다.";
            if (scanned) lastScan = DateTime.Now.ToString("HH:mm:ss");
            busy = false;
            manualScan = false;
            TrimHistory();
            Publish();
            if (!paused && !healthOnly && GetAccount() != 0 && (manual || discoveredCount > 0 || sentCount > 0 || scanError))
                Notify(!scanned || scanError ? "경기 확인 미완료 · 수집 경로를 확인하세요." :
                    "경기 확인 완료 · 새로 발견 " + discoveredCount + "건 · 전송 " + sentCount + "건" +
                    (apiStatus != "연결 정상" ? " · API 확인 보류" : ""));
        }
    }

    private void DeferRequests(string status)
    {
        apiStatus = status;
        nextRequests = DateTime.UtcNow.AddMinutes(1);
        nextHealth = nextRequests;
        lastChecked = DateTime.Now.ToString("HH:mm");
    }

    private bool publishQueued;
    private void Publish()
    {
        if (publishQueued || !ready || exit.IsCancellationRequested || IsDisposed) return;
        publishQueued = true;
        BeginInvoke(new Action(() =>
        {
            publishQueued = false;
            PublishState();
        }));
    }

    private void PublishState()
    {
        if (!ready || exit.IsCancellationRequested || IsDisposed) return;
        PublishState(GetAccount());
    }

    private void PublishState(uint account)
    {
        bool savedView = account == 0;
        if (savedView && !savedHistoryLoaded)
        {
            savedAccount = HistorySnapshot.SavedAccount(Data);
            if (savedAccount == 0 || !HistorySnapshot.Read(Data, savedAccount, out savedFetched, out savedRows))
            {
                savedAccount = 0;
                savedRows.Clear();
            }
            savedHistoryLoaded = true;
        }
        uint displayAccount = savedView ? savedAccount : account;
        var displayRows = savedView ? savedRows : verifiedRows;
        string publicId = account.ToString(CultureInfo.InvariantCulture);
        var matches = savedView
            ? savedRows.OrderByDescending(p => p.Value.Start).ThenByDescending(p => p.Key).Take(historyLimit)
                .ToDictionary(p => p.Key, p => new Entry { Time = DateTimeOffset.FromUnixTimeSeconds(p.Value.Start).LocalDateTime, Result = MatchResult.Registered })
            : DisplayMatches(account);
        if (savedView) moreHistory = savedRows.Count > matches.Count;
        var changed = new List<object>();
        var removed = publishedRows.Keys.Where(id => !matches.ContainsKey(id)).ToArray();
        foreach (long id in removed) publishedRows.Remove(id);
        foreach (var pair in matches)
        {
            PageMatch known = null;
            if (savedView || account == historyAccount) displayRows.TryGetValue(pair.Key,out known);
            PageMatch observed = null;
            if (!savedView && account == pageAccount) pages.TryGetValue(pair.Key, out observed);
            var row = new
            {
                mode = observed != null && !String.IsNullOrEmpty(observed.Mode) && observed.Mode != "모드 미확인" ? observed.Mode : known != null ? known.Mode : "모드 미확인",
                outcome = observed != null && !String.IsNullOrEmpty(observed.Outcome) && observed.Outcome != "승패 미확인" ? observed.Outcome : known != null ? known.Outcome : "승패 미확인",
                id = pair.Key.ToString(CultureInfo.InvariantCulture),
                justEnded = IsUrgent(pair.Key),
                detected = recent.ContainsKey(pair.Key) ? (long?)new DateTimeOffset(recent[pair.Key].Time).ToUnixTimeSeconds() : null,
                discovered = firstSeen.ContainsKey(pair.Key) ? (long?)new DateTimeOffset(firstSeen[pair.Key]).ToUnixTimeSeconds() : null,
                game = savedView && known != null ? (long?)known.Start : account == historyAccount && accountHistory.ContainsKey(pair.Key) ? (long?)new DateTimeOffset(accountHistory[pair.Key]).ToUnixTimeSeconds() :
                    account == pageAccount && pages.ContainsKey(pair.Key) ? (long?)pages[pair.Key].Start : site.Starts.ContainsKey(pair.Key) ? (long?)site.Starts[pair.Key] : null,
                hero = known != null && known.Hero > 0 ? (int?)known.Hero : account == pageAccount && pages.ContainsKey(pair.Key) && pages[pair.Key].Hero > 0 ? (int?)pages[pair.Key].Hero : site.Hero(pair.Key, account),
                sent = pair.Value.Submitted.HasValue ? (long?)new DateTimeOffset(pair.Value.Submitted.Value).ToUnixTimeSeconds() : null,
                attempt = api.Attempts.ContainsKey(pair.Key) ? (long?)new DateTimeOffset(api.Attempts[pair.Key]).ToUnixTimeSeconds() : null,
                reference = api.References.ContainsKey(pair.Key) ? (bool?)api.References[pair.Key] : null,
                source = origins.ContainsKey(pair.Key) ? origins[pair.Key] : accountHistory.ContainsKey(pair.Key) ? "공개 전적" : "로컬 기록",
                apiState = pair.Value.Result == MatchResult.Registered || indexed.Contains(pair.Key) || (account == historyAccount && !pages.ContainsKey(pair.Key) && accountHistory.ContainsKey(pair.Key)) ? "등록됨" : pair.Value.Result == MatchResult.Sent ? "접수됨" :
                    api.Registration.ContainsKey(pair.Key) ? api.Registration[pair.Key] : "미확인",
                siteState = site.ListState(displayAccount,pair.Key), detailState = site.State(pair.Key),
                siteChecked = site.ListChecked(displayAccount,pair.Key),
                checkingEnd = checkingEnd.Contains(pair.Key),
                result = pair.Value.Result.ToString()
            };
            string encoded = json.Serialize(row);
            string previous;
            if (!publishedRows.TryGetValue(pair.Key,out previous) || previous != encoded)
            {
                changed.Add(row);
                publishedRows[pair.Key] = encoded;
            }
        }
        Send(new
        {
            type = "state", paused, folder, apiStatus, lastChecked, statusNote, scanError, busy, manualScan, guideTab, guideSeen, guideSuppressed, historyError,
            savedView, savedAccount = savedView && savedAccount != 0 ? "•••• " + (savedAccount % 10000).ToString("D4",CultureInfo.InvariantCulture) : null,
            restoredHistory, historyChecked = savedView && savedAccount != 0 ? (long?)new DateTimeOffset(savedFetched).ToUnixTimeSeconds() : account == historyAccount && historyFetched != DateTime.MinValue
                ? (long?)new DateTimeOffset(historyFetched).ToUnixTimeSeconds() : null,
            cacheMatches, gameAvailable, lastScan, liveEnabled, liveStatus, manualFolder = preferredFolder != null,
            sources = gameFolders.Select(path => new { path, replays = Directory.Exists(Path.Combine(path, "replays")),
                log = File.Exists(Path.Combine(path, "console.log")) }).ToArray(),
            waiting = DateTime.UtcNow < nextRequests || DateTime.UtcNow < api.RetryAt,
            account = account == 0 ? null : "•••• " + publicId.Substring(Math.Max(0, publicId.Length - 4)),
            changed, removed = removed.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray(), moreHistory
        });
    }

    private void Notify(string message) { Send(new { type = "notice", message }); }

    private void Send(object data)
    {
        if (!exit.IsCancellationRequested && !IsDisposed && view.CoreWebView2 != null)
            view.CoreWebView2.PostWebMessageAsJson(json.Serialize(data));
    }
}
