using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// Each enable starts a distinct session. Disabling waits for any in-flight
// scan to close its game handle before the settings UI reports completion.
internal sealed class LiveMemoryAccess
{
    private readonly object scanLock = new object();
    private volatile object session;
    internal object Session { get { return session; } }

    internal void SetEnabled(bool enabled)
    {
        if (enabled == (session != null)) return;
        session = enabled ? new object() : null;
        if (!enabled) { lock (scanLock) { } }
    }

    internal List<MatchCandidate> Scan(object expected, Func<bool> running,
        Func<Func<bool>,List<MatchCandidate>> scan)
    {
        lock (scanLock)
        {
            Func<bool> active = () => expected != null && session == expected && running();
            return active() ? scan(active) : new List<MatchCandidate>();
        }
    }
}

// Read-only lookup of Valve replay URLs in the installed Windows x64 game.
internal sealed class LiveReplay
{
    private const int Block = 512 * 1024;
    private const int Overlap = 128;
    private const string WaitingForKeys = "조회 키가 필요한 경기 대기";
    private const uint Private = 0x20000, Committed = 0x1000, ReadWrite = 4;
    private long cursor;
    private int lastPid;
    internal string Status = "게임 실행 대기";

    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public IntPtr Base, Allocation;
        public uint AllocationProtection;
        public UIntPtr Size;
        public uint State, Protection, Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll")]
    private static extern UIntPtr VirtualQueryEx(SafeProcessHandle process, IntPtr address, out Region result, UIntPtr length);
    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, [Out] byte[] buffer, UIntPtr size, out UIntPtr read);

    internal Task<List<MatchCandidate>> ScanKeysAsync(LiveMemoryAccess memory, object session, string[] games,
        HashSet<long> wanted, Func<bool> running, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (wanted.Count == 0)
        {
            Status = WaitingForKeys;
            return Task.FromResult(new List<MatchCandidate>());
        }
        return Task.Run(() => memory.Scan(session, running, active => Scan(games, wanted, active)), token);
    }

    internal List<MatchCandidate> Scan(string[] games, HashSet<long> wanted, Func<bool> active, PageHistory history = null, uint account = 0, bool quiet = false, Dictionary<long,KeyValuePair<long,int>> matchesByStart = null, Dictionary<long,long> loggedStarts = null)
    {
        var found = new List<MatchCandidate>();
        if (wanted.Count == 0 && history == null) { Status = WaitingForKeys; return found; }
        var allowed = new HashSet<string>(games.Select(p => Path.Combine(Directory.GetParent(p).FullName,
            @"bin\win64\deadlock.exe")), StringComparer.OrdinalIgnoreCase);
        Status = "게임 실행 대기";
        foreach (var game in Process.GetProcessesByName("deadlock"))
        using (game)
        {
            if (!active()) break;
            using (var handle = OpenProcess(0x400 | 0x10, false, game.Id))
            {
                var path = new StringBuilder(1024);
                int length = path.Capacity;
                if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref length))
                { Status = "게임 읽기 권한 확인 필요"; continue; }
                if (!allowed.Contains(path.ToString())) continue;
                if (lastPid != game.Id) { cursor = 0; lastPid = game.Id; }
                if (history != null) history.Begin(account, game.Id);
                ReadSlice(handle, wanted, active, found, history, quiet, matchesByStart, loggedStarts);
                Status = found.Count == 0 ? "게임 연결됨 · 경기 참조 검색 중" : "게임에서 경기 참조 확인";
            }
        }
        return found;
    }

    private void ReadSlice(SafeProcessHandle handle, HashSet<long> wanted, Func<bool> active, List<MatchCandidate> found, PageHistory history, bool quiet, Dictionary<long,KeyValuePair<long,int>> matchesByStart, Dictionary<long,long> loggedStarts)
    {
        byte[] bytes = new byte[Block + (history == null ? Overlap : 16384)];
        var size = (UIntPtr)(uint)Marshal.SizeOf(typeof(Region));
        int budget = (quiet ? 64 : 256) * 1024 * 1024;
        try
        {
            while (active() && budget > 0)
            {
                Region region;
                if (VirtualQueryEx(handle, new IntPtr(cursor), out region, size) == UIntPtr.Zero) { cursor = 0; break; }
                long end = region.Base.ToInt64() + (long)region.Size.ToUInt64();
                if (end <= cursor) { cursor = 0; break; }
                if (region.Type != Private || region.State != Committed || region.Protection != ReadWrite)
                { cursor = end; continue; }
                while (cursor < end && budget > 0 && active())
                {
                    int step = (int)Math.Min(Block, end - cursor);
                    int length = (int)Math.Min(bytes.Length, end - cursor);
                    UIntPtr count;
                    if (ReadProcessMemory(handle, new IntPtr(cursor), bytes, (UIntPtr)(uint)length, out count))
                    {
                        int read = (int)count.ToUInt64();
                        if (history != null) history.Extract(bytes, read);
                        if (wanted.Count > 0) Extract(bytes, read, wanted, found);
                        if ((matchesByStart != null && matchesByStart.Count > 0) || (loggedStarts != null && loggedStarts.Count > 0))
                            ExtractMetadataReplies(bytes, read, matchesByStart, found, loggedStarts);
                    }
                    cursor += step;
                    budget -= step;
                }
            }
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    // Valve's successful GetMatchMetaData response has no match ID. Use the
    // documented ingest-tool correlation (valid-through = start + 21 days)
    // only for a pending match on this account. Confirm the exact CDN object
    // independently before accepting the association.
    internal static void ExtractMetadataReplies(byte[] bytes, int length, Dictionary<long,KeyValuePair<long,int>> matchesByStart, List<MatchCandidate> found, Dictionary<long,long> loggedStarts = null)
    {
        for (int at = 0; at + 48 <= length; at += 16)
        {
            if (bytes[at+16] != 63 || BitConverter.ToUInt32(bytes,at+16) != 63 ||
                BitConverter.ToUInt64(bytes,at+8) != 0 || BitConverter.ToUInt32(bytes,at+20) != 0 ||
                BitConverter.ToUInt32(bytes,at+24) != 1) continue;
            long start = (long)BitConverter.ToUInt32(bytes,at+36) - 21*86400;
            uint module = BitConverter.ToUInt32(bytes,at+4), salt = BitConverter.ToUInt32(bytes,at+32);
            uint cluster = BitConverter.ToUInt32(bytes,at+40);
            long duration = (long)BitConverter.ToUInt32(bytes,at+44) - start - 1200;
            if (module == 0 || module > 0x7fff || salt == 0 || cluster == 0 || cluster > 4000 ||
                start < 1577836800 || duration <= 0 || duration > 10800) continue;
            KeyValuePair<long,int> match;
            long id = 0;
            bool fromHistory = matchesByStart != null && matchesByStart.TryGetValue(start,out match)
                && match.Value > 0 && Math.Abs(duration-match.Value) <= 5;
            if (fromHistory) id = matchesByStart[start].Key;
            else if (loggedStarts != null)
            {
                // Connection tickets can arrive after match creation. This is
                // only a candidate; VerifyMetadata must confirm the exact URL.
                foreach (var ticket in loggedStarts)
                {
                    if (Math.Abs(ticket.Value-start) > 300) continue;
                    if (id != 0) { id = 0; break; }
                    id = ticket.Key;
                }
            }
            if (id <= 0 || found.Any(m => m.Id==id && m.Cluster==(int)cluster && m.Metadata==salt)) continue;
            found.Add(new MatchCandidate { Id=id, Cluster=(int)cluster, Metadata=salt, Detected=DateTime.Now,
                Source=fromHistory ? "게임 메타데이터 응답" : "게임 로그·메타데이터 응답" });
        }
    }

    internal static void Extract(byte[] bytes, int length, HashSet<long> wanted, List<MatchCandidate> found)
    {
        for (int start = 0; start < length;)
        {
            int i = Array.IndexOf(bytes, (byte)'r', start, length - start);
            if (i < 0 || i + 24 >= length) return;
            start = i + 1;
            if (bytes[i+1] != 'e' || bytes[i+2] != 'p' || bytes[i+3] != 'l' || bytes[i+4] != 'a' || bytes[i+5] != 'y') continue;
            int end = i + 6;
            while (end < length && end - i < Overlap && bytes[end] > 32 && bytes[end] < 127 &&
                bytes[end] != '"' && bytes[end] != '\'' && bytes[end] != '?') end++;
            if (end == length || end - i >= Overlap) continue;
            foreach (var match in SteamCache.Parse(Encoding.ASCII.GetString(bytes, i, end - i), DateTime.Now))
                if (wanted.Contains(match.Id)) found.Add(match);
        }
    }
}
