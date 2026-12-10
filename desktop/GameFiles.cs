using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class GameFiles
{
    internal static readonly Regex Ticket = new Regex(
        @"^(?<time>\d\d/\d\d \d\d:\d\d:\d\d) \[SteamNetSockets\] Received Steam datagram ticket for server steamid:\d+ vport -?\d+\. match_id=(?<id>[0-9]{1,19})\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly Dictionary<long, DateTime> logIds = new Dictionary<long, DateTime>();
    private string lastPath;
    private DateTime lastWrite, creation;
    private string partialTicket = "";
    private long lastLength;

    internal static IEnumerable<string> GameFolders(string cache)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cache != null) roots.Add(Directory.GetParent(cache).Parent.FullName);
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
        foreach (string root in roots.ToArray())
        {
            string libraryFile = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            try
            {
                if (File.Exists(libraryFile))
                    foreach (string line in File.ReadLines(libraryFile))
                    {
                        var path = Regex.Match(line, "^\\s*\"path\"\\s+\"([A-Za-z]:[^\"]*)\"");
                        if (path.Success) roots.Add(path.Groups[1].Value.Replace(@"\\", @"\"));
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return roots.Select(root => Path.Combine(root, @"steamapps\common\Deadlock\game\citadel")).Where(Directory.Exists);
    }

    internal IEnumerable<MatchCandidate> Scan(string game, CancellationToken token)
    {
        var results = new Dictionary<long, DateTime>();
        try { ScanReplays(game, results, token); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var replayIds = new HashSet<long>(results.Keys);
        try { ScanLog(game, results, token); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return results.Select(item => new MatchCandidate { Id = item.Key, Detected = item.Value,
            Source = replayIds.Contains(item.Key) ? "리플레이" : "게임 로그" });
    }

    private static void ScanReplays(string game, Dictionary<long, DateTime> results, CancellationToken token)
    {
        string replays = Path.Combine(game, "replays");
        if (Directory.Exists(replays))
            foreach (var file in new DirectoryInfo(replays).EnumerateFiles("*.dem"))
            {
                token.ThrowIfCancellationRequested();
                long id;
                if (file.Extension.Equals(".dem", StringComparison.OrdinalIgnoreCase) &&
                    Int64.TryParse(Path.GetFileNameWithoutExtension(file.Name), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0)
                    results[id] = file.LastWriteTime;
            }
    }

    private void ScanLog(string game, Dictionary<long, DateTime> results, CancellationToken token)
    {
        var log = new FileInfo(Path.Combine(game, "console.log"));
        if (log.Exists && (lastPath != log.FullName || lastLength != log.Length || lastWrite != log.LastWriteTime))
        {
            bool reset = lastPath != log.FullName || creation != log.CreationTimeUtc ||
                log.Length <= lastLength || log.Length-lastLength > 8*1024*1024;
            var parsed = new Dictionary<long,DateTime>();
            long consumed;
            string tail;
            using (var stream = log.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = reset ? Math.Max(0,stream.Length-8*1024*1024) : lastLength;
                using (var reader = new StreamReader(stream))
                {
                    string[] lines = ((reset ? "" : partialTicket) + reader.ReadToEnd()).Split('\n');
                    consumed = stream.Position;
                    tail = lines[lines.Length-1];
                    for (int i=0;i<lines.Length-1;i++)
                    {
                        string line=lines[i].TrimEnd('\r');
                        token.ThrowIfCancellationRequested();
                        var ticket = Ticket.Match(line);
                        long id;
                        DateTime time;
                        if (!ticket.Success || !Int64.TryParse(ticket.Groups["id"].Value, out id) || id <= 0 ||
                            !DateTime.TryParseExact(log.LastWriteTime.Year + "/" + ticket.Groups["time"].Value,
                                "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) continue;
                        if (time > log.LastWriteTime.AddMinutes(1)) time = time.AddYears(-1);
                        parsed[id] = time;
                    }
                }
            }
            if (reset) logIds.Clear();
            partialTicket=tail;
            creation=log.CreationTimeUtc;
            foreach (var item in parsed) logIds[item.Key] = item.Value;
            lastPath = log.FullName;
            lastLength = consumed;
            lastWrite = log.LastWriteTime;
        }
        if (lastPath == log.FullName)
            foreach (var item in logIds)
                if (!results.ContainsKey(item.Key) || results[item.Key] < item.Value) results[item.Key] = item.Value;
    }
}

internal sealed class MatchEndLog
{
    internal DateTime LastHistoryResponse { get; private set; }
    private long offset, activeId;
    private DateTime created, ticketTime;
    private string partial = "";
    private static readonly Regex PostGame = new Regex(@"^\d\d/\d\d \d\d:\d\d:\d\d OnGameStateChanged: PostGame \(8\)\s*$");

    internal List<long> Poll(string path, DateTime now)
    {
        var ended = new List<long>();
        var file = new FileInfo(path);
        if (!file.Exists) return ended;
        using (var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (created != file.CreationTimeUtc || stream.Length < offset)
            {
                activeId = 0;
                partial = "";
                offset = Math.Max(0,stream.Length - 8 * 1024 * 1024);
                created = file.CreationTimeUtc;
            }
            if (offset == stream.Length) return ended;
            stream.Position = offset;
            using (var reader = new StreamReader(stream))
            {
                var lines = (partial + reader.ReadToEnd()).Split('\n');
                offset = stream.Position;
                partial = lines[lines.Length - 1];
                for (int i=0; i<lines.Length-1; i++)
                {
                    string line = lines[i].TrimEnd('\r');
                    bool ticket = line.Contains("Received Steam datagram ticket");
                    bool page = line.Length > 15 && line.IndexOf("[GCClient] Recv msg 9113 (k_EMsgClientToGCGetMatchHistoryResponse)",15,StringComparison.Ordinal) == 15;
                    if (!ticket && !page && !PostGame.IsMatch(line)) continue;
                    DateTime stamp;
                    if (line.Length<14 || !DateTime.TryParseExact(now.Year + "/" + line.Substring(0,14),
                        "yyyy/MM/dd HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out stamp)) continue;
                    if (stamp > now.AddMinutes(1)) stamp=stamp.AddYears(-1);
                    if (page) { LastHistoryResponse = stamp; continue; }
                    if (ticket)
                    {
                        long.TryParse(GameFiles.Ticket.Match(line).Groups["id"].Value,out activeId);
                        ticketTime=stamp;
                    }
                    else
                    {
                        if (activeId>0 && stamp>=ticketTime && stamp-ticketTime<TimeSpan.FromHours(3) &&
                            now-stamp<=TimeSpan.FromMinutes(5)) ended.Add(activeId);
                        activeId=0;
                    }
                }
            }
        }
        return ended;
    }
}
