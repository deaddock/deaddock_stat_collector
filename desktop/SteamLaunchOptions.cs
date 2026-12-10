using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

internal sealed class SteamLaunchOptions
{
    private const string Flag = "-condebug";
    private static readonly string[] GamePath = { "UserLocalConfigStore", "Software", "Valve", "Steam", "apps", "1422450" };
    private static readonly Regex Tokens = new Regex(@"\G(?:\s+|//[^\r\n]*|""(?:\\.|[^""\\])*""|[{}])", RegexOptions.Compiled);
    private uint checkedAccount;
    private string recheckFile;
    private DateTime retryAfter;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string command, out int argc);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr block);

    private static bool HasFlag(string escaped)
    {
        string command = Regex.Replace(escaped, @"\\([""\\])", "$1");
        int count;
        IntPtr argv = CommandLineToArgvW("game.exe " + command, out count);
        if (argv == IntPtr.Zero) throw new IOException("Cannot parse launch options");
        try
        {
            for (int i = 1; i < count; i++)
                if (String.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)), Flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        finally { LocalFree(argv); }
    }

    // Return the original text, including its formatting, unless a single verified edit is needed.
    internal static string WithFlag(string text)
    {
        var path = new List<string>();
        string key = null;
        int appsEnd = -1, gameEnd = -1, valueStart = -1, valueLength = 0, parsed = 0;
        foreach (Match m in Tokens.Matches(text))
        {
            parsed = m.Index + m.Length;
            string t = m.Value;
            if (Char.IsWhiteSpace(t[0]) || t.StartsWith("//", StringComparison.Ordinal)) continue;
            if (t == "{")
            {
                if (key == null) throw new InvalidDataException();
                path.Add(key); key = null;
            }
            else if (t == "}")
            {
                if (key != null || path.Count == 0) throw new InvalidDataException();
                if (path.SequenceEqual(GamePath, StringComparer.OrdinalIgnoreCase))
                {
                    if (gameEnd >= 0) throw new InvalidDataException();
                    gameEnd = m.Index;
                }
                else if (path.Count == 5 && path.SequenceEqual(GamePath.Take(5), StringComparer.OrdinalIgnoreCase))
                {
                    if (appsEnd >= 0) throw new InvalidDataException();
                    appsEnd = m.Index;
                }
                path.RemoveAt(path.Count - 1);
            }
            else if (key == null) key = t.Substring(1, t.Length - 2);
            else
            {
                if (key.Equals("LaunchOptions", StringComparison.OrdinalIgnoreCase) && path.SequenceEqual(GamePath, StringComparer.OrdinalIgnoreCase))
                {
                    if (valueStart >= 0) throw new InvalidDataException();
                    valueStart = m.Index + 1; valueLength = m.Length - 2;
                }
                key = null;
            }
        }
        if (parsed != text.Length || key != null || path.Count != 0 || appsEnd < 0) throw new InvalidDataException();
        if (valueStart >= 0)
        {
            string old = text.Substring(valueStart, valueLength);
            if (HasFlag(old)) return text;
            int command = old.IndexOf("%command%", StringComparison.OrdinalIgnoreCase);
            int position = command < 0 ? old.Length : command + "%command%".Length;
            if (command >= 0 && old.Substring(position).StartsWith("\\\"", StringComparison.Ordinal)) position += 2;
            return text.Insert(valueStart + position, (position > 0 && !Char.IsWhiteSpace(old[position - 1]) ? " " : "") + Flag);
        }
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        int end = gameEnd >= 0 ? gameEnd : appsEnd;
        string indent = new string('\t', gameEnd >= 0 ? 6 : 5);
        string option = "\"LaunchOptions\"\t\t\"-condebug\"";
        string addition = gameEnd >= 0 ? option : "\"1422450\"" + nl + indent + "\t{" + nl + indent + "\t\t" + option + nl + indent + "\t}";
        return text.Insert(end, "\t" + addition + nl + indent);
    }

    internal static bool EnsureFile(string file)
    {
        string temp = null;
        var utf8 = new UTF8Encoding(false, true);
        try
        {
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length > 64L * 1024 * 1024) throw new InvalidDataException();
                byte[] bytes;
                using (var reader = new BinaryReader(input, utf8, true)) bytes = reader.ReadBytes((int)input.Length);
                bool bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf;
                string before = utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                string after = WithFlag(before);
                if (after == before) return false;
                temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, after, new UTF8Encoding(bom, true));
                File.Replace(temp, file, null);
                return true;
            }
        }
        finally { if (temp != null && File.Exists(temp)) File.Delete(temp); }
    }

    internal string Check(uint account)
    {
        if (DateTime.UtcNow < retryAfter) return null;
        try
        {
            if (account == 0)
            {
                checkedAccount = 0;
                if (recheckFile == null) return null;
                var processes = Process.GetProcessesByName("steam");
                foreach (var p in processes) p.Dispose();
                if (processes.Length > 0) return null;
                EnsureFile(recheckFile);
                recheckFile = null;
                return null;
            }
            if (checkedAccount == account) return null;
            string file = SteamCache.InstallationFolders().Where(p => !String.IsNullOrEmpty(p))
                .Select(p => Path.Combine(p, "userdata", account.ToString(CultureInfo.InvariantCulture), "config", "localconfig.vdf"))
                .FirstOrDefault(File.Exists);
            if (file == null) throw new FileNotFoundException();
            bool changed = EnsureFile(file);
            checkedAccount = account;
            if (!changed) return null;
            recheckFile = file;
            return "Deadlock 시작 옵션에 -condebug를 추가했습니다. 실행 중인 게임에는 재시작 후 적용됩니다.";
        }
        catch (Exception ex)
        {
            if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is DecoderFallbackException || ex is System.Security.SecurityException)) throw;
            retryAfter = DateTime.UtcNow.AddMinutes(5);
            return "Steam 시작 옵션을 확인하지 못했습니다. 5분 후 다시 확인합니다.";
        }
    }
}
