using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

internal sealed class MatchCandidate
{
    public long Id;
    public int Cluster;
    public uint? Metadata;
    public uint? Replay;
    public DateTime Detected;
    public string Source;
}

internal sealed class SteamCache : IDisposable
{
    // Steam can store the replay host and path as separate NUL-terminated fields.
    private static readonly Regex Address = new Regex(
        @"(?<![A-Za-z0-9.])replay(?<cluster>[0-9]{1,6})\.valve\.net\x00?/1422450/(?<id>[0-9]{1,19})_(?<salt>[0-9]{1,10})\.(?<type>meta|dem)\.bz2(?=$|[\x00\s'""?])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly Dictionary<string, Tuple<long, long, MatchCandidate[]>> files =
        new Dictionary<string, Tuple<long, long, MatchCandidate[]>>(StringComparer.OrdinalIgnoreCase);

    internal static string FindFolder()
    {
        return InstallationFolders().Where(path => !String.IsNullOrWhiteSpace(path))
            .Select(path => ResolveFolder(Path.Combine(path, "appcache", "httpcache")))
            .FirstOrDefault(path => path != null);
    }

    internal static IEnumerable<string> InstallationFolders()
    {
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            string executable = null;
            using (process)
            {
                try { executable = process.MainModule.FileName; }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            if (executable != null) yield return Path.GetDirectoryName(executable);
        }
        yield return ReadInstallPath(RegistryHive.CurrentUser, RegistryView.Default, "SteamPath");
        yield return ReadInstallPath(RegistryHive.LocalMachine, RegistryView.Registry32, "InstallPath");
        yield return ReadInstallPath(RegistryHive.LocalMachine, RegistryView.Registry64, "InstallPath");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam");
    }

    private static string ReadInstallPath(RegistryHive hive, RegistryView view, string name)
    {
        try
        {
            using (var registry = RegistryKey.OpenBaseKey(hive, view))
            using (var key = registry.OpenSubKey(@"Software\Valve\Steam"))
                return key == null ? null : key.GetValue(name) as string;
        }
        catch (System.Security.SecurityException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }

    internal static string ResolveFolder(string selection)
    {
        if (String.IsNullOrWhiteSpace(selection)) return null;
        try
        {
            var directory = new DirectoryInfo(selection);
            return directory.Exists && directory.Name.Equals("httpcache", StringComparison.OrdinalIgnoreCase)
                && directory.Parent != null && directory.Parent.Name.Equals("appcache", StringComparison.OrdinalIgnoreCase)
                ? directory.FullName : null;
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static uint ActiveAccount()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess"))
        {
            if (key == null) return 0;
            object pid = key.GetValue("pid");
            object account = key.GetValue("ActiveUser");
            if (!(pid is int) || (int)pid <= 0 || !(account is int)) return 0;
            try
            {
                using (var steam = Process.GetProcessById((int)pid))
                    return steam.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) ? unchecked((uint)(int)account) : 0;
            }
            catch (ArgumentException) { return 0; }
            catch (InvalidOperationException) { return 0; }
            catch (System.ComponentModel.Win32Exception) { return 0; }
        }
    }

    private readonly object monitorLock = new object();
    private FileSystemWatcher watcher;
    private int changes, lastScanVersion;
    private DateTime nextFullScan;
    private bool disposed;
    private MatchCandidate[] previous = new MatchCandidate[0];

    private void StartWatching(string folder)
    {
        if (watcher != null && String.Equals(watcher.Path,folder,StringComparison.OrdinalIgnoreCase)) return;
        if (watcher != null) watcher.Dispose();
        watcher = null;
        nextFullScan = DateTime.MinValue;
        var candidate = new FileSystemWatcher(folder);
        try
        {
            candidate.IncludeSubdirectories = true;
            candidate.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
            FileSystemEventHandler changed = (sender,args) => Interlocked.Increment(ref changes);
            candidate.Changed += changed;
            candidate.Created += changed;
            candidate.Deleted += changed;
            candidate.Renamed += (sender,args) => Interlocked.Increment(ref changes);
            candidate.Error += (sender,args) => Interlocked.Increment(ref changes);
            candidate.EnableRaisingEvents = true;
            watcher = candidate;
        }
        finally { if (watcher == null) candidate.Dispose(); }
    }

    public void Dispose()
    {
        lock (monitorLock)
        {
            disposed = true;
            if (watcher != null) watcher.Dispose();
        }
    }

    internal IEnumerable<MatchCandidate> Scan(string folder, CancellationToken token, bool force = false)
    {
        int version;
        lock (monitorLock)
        {
            if (disposed) return new MatchCandidate[0];
            try { StartWatching(folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.ComponentModel.Win32Exception) { }
            version = Volatile.Read(ref changes);
            if (watcher != null && !force && lastScanVersion == version && DateTime.UtcNow < nextFullScan)
                return previous.Select(Clone);
        }
        var currentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<long, MatchCandidate>();
        var buffer = new byte[4096];
        foreach (var file in Enumerate(folder, token))
        {
            currentFiles.Add(file.FullName);
            try
            {
                long time = file.LastWriteTimeUtc.Ticks;
                long length = file.Length;
                Tuple<long, long, MatchCandidate[]> cached;
                if (!files.TryGetValue(file.FullName, out cached) || cached.Item1 != time || cached.Item2 != length)
                {
                    using (var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        cached = Tuple.Create(time, length, Parse(Encoding.ASCII.GetString(buffer, 0, stream.Read(buffer, 0, buffer.Length)), file.LastWriteTime).ToArray());
                    files[file.FullName] = cached;
                }
                foreach (var item in cached.Item3)
                {
                    MatchCandidate combined;
                    if (!found.TryGetValue(item.Id, out combined) || item.Detected > combined.Detected && item.Cluster != combined.Cluster)
                        found[item.Id] = new MatchCandidate { Id = item.Id, Cluster = item.Cluster, Metadata = item.Metadata, Replay = item.Replay, Detected = item.Detected, Source = "Steam 캐시" };
                    else if (combined.Cluster == item.Cluster)
                    {
                        if (item.Metadata.HasValue && (!combined.Metadata.HasValue || item.Detected >= combined.Detected)) combined.Metadata = item.Metadata;
                        if (item.Replay.HasValue && (!combined.Replay.HasValue || item.Detected >= combined.Detected)) combined.Replay = item.Replay;
                        if (item.Detected > combined.Detected) combined.Detected = item.Detected;
                    }
                }
            }
            catch (IOException) { files.Remove(file.FullName); }
            catch (UnauthorizedAccessException) { files.Remove(file.FullName); }
        }
        foreach (string removed in files.Keys.Where(path => !currentFiles.Contains(path)).ToArray()) files.Remove(removed);
        previous = found.Values.OrderByDescending(item => item.Detected).ToArray();
        lastScanVersion = version;
        nextFullScan = DateTime.UtcNow.AddMinutes(1);
        return previous.Select(Clone);
    }

    private static MatchCandidate Clone(MatchCandidate item)
    {
        return new MatchCandidate { Id=item.Id, Cluster=item.Cluster, Metadata=item.Metadata, Replay=item.Replay,
            Detected=item.Detected, Source=item.Source };
    }

    private static IEnumerable<FileInfo> Enumerate(string folder, CancellationToken token)
    {
        var directories = new Stack<string>();
        directories.Push(folder);
        while (directories.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            FileSystemInfo[] entries;
            string directory = directories.Pop();
            bool isRoot = String.Equals(directory, folder, StringComparison.OrdinalIgnoreCase);
            try { entries = new DirectoryInfo(directory).GetFileSystemInfos(); }
            catch (IOException) { if (isRoot) throw; continue; }
            catch (UnauthorizedAccessException) { if (isRoot) throw; continue; }
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var file = entry as FileInfo;
                if (file != null) yield return file;
                else directories.Push(entry.FullName);
            }
        }
    }

    internal static IEnumerable<MatchCandidate> Parse(string header, DateTime detected)
    {
        foreach (Match match in Address.Matches(header))
        {
            long id;
            uint salt;
            if (!long.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id) || id == 0
                || !uint.TryParse(match.Groups["salt"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out salt) || salt == 0) continue;
            int cluster = Int32.Parse(match.Groups["cluster"].Value, CultureInfo.InvariantCulture);
            if (cluster == 0) continue;
            bool metadata = match.Groups["type"].Value == "meta";
            yield return new MatchCandidate { Id = id, Cluster = cluster, Metadata = metadata ? (uint?)salt : null, Replay = metadata ? null : (uint?)salt, Detected = detected };
        }
    }
}
