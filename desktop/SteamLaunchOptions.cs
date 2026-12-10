using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

internal static class SteamLaunchOptions
{
    private const string Flag = "-condebug";
    private static readonly string[] GamePath = { "UserLocalConfigStore", "Software", "Valve", "Steam", "apps", "1422450" };
    private static readonly Regex Tokens = new Regex(@"\G(?:\s+|//[^\r\n]*|""(?:\\.|[^""\\])*""|[{}])", RegexOptions.Compiled);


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

    internal static string GameUri(string file)
    {
        // Steam applies its own saved arguments. Pass only the missing flag.
        return Configured(file) ? "steam://run/1422450" : "steam://run/1422450//-condebug";
    }

    private static bool Configured(string file)
    {
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
        {
            if (stream.Length > 64L * 1024 * 1024) throw new InvalidDataException();
            var text = reader.ReadToEnd();
            var path = new List<string>();
            string key = null;
            foreach (Match m in Tokens.Matches(text))
            {
                string t = m.Value;
                if (Char.IsWhiteSpace(t[0]) || t.StartsWith("//", StringComparison.Ordinal)) continue;
                if (t == "{") { if (key == null) throw new InvalidDataException(); path.Add(key); key = null; }
                else if (t == "}") { if (path.Count == 0) throw new InvalidDataException(); path.RemoveAt(path.Count - 1); }
                else if (key == null) key = t.Substring(1, t.Length - 2);
                else
                {
                    if (key.Equals("LaunchOptions", StringComparison.OrdinalIgnoreCase) && path.SequenceEqual(GamePath, StringComparer.OrdinalIgnoreCase))
                        return HasFlag(t.Substring(1, t.Length - 2));
                    key = null;
                }
            }
            return false;
        }
    }
}
