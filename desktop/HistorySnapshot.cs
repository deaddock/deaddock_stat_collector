using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal static class HistorySnapshot
{
    internal static void RememberAccount(string directory, uint account)
    {
        if (account == 0) return;
        string path = System.IO.Path.Combine(directory, "last-account.txt");
        try
        {
            string value = account.ToString(CultureInfo.InvariantCulture);
            if (File.Exists(path) && File.ReadAllText(path).Trim() == value) return;
            File.WriteAllText(path + ".tmp", value);
            if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
            else File.Move(path + ".tmp", path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // A saved account is for display only. Never use it as the active Steam account.
    internal static uint SavedAccount(string directory)
    {
        try
        {
            string path = System.IO.Path.Combine(directory, "last-account.txt");
            uint account;
            if (File.Exists(path))
                return UInt32.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out account) ? account : 0;
            // Older versions did not remember the account. Only adopt an unambiguous snapshot.
            var files = Directory.GetFiles(directory, "account-history-*.tsv");
            if (files.Length != 1) return 0;
            string name = System.IO.Path.GetFileNameWithoutExtension(files[0]);
            return UInt32.TryParse(name.Substring("account-history-".Length), out account) ? account : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    internal static string PathFor(string directory, uint account)
    {
        return System.IO.Path.Combine(directory, "account-history-" + account.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tsv");
    }

    internal static bool Read(string directory, uint account, out DateTime fetched, out Dictionary<long,PageMatch> rows)
    {
        fetched = DateTime.MinValue;
        rows = new Dictionary<long,PageMatch>();
        try
        {
            using (var reader = File.OpenText(PathFor(directory, account)))
            {
                var header = (reader.ReadLine() ?? "").Split('\t');
                long ticks; int count;
                if (header.Length != 4 || header[0] != "v1" || header[1] != account.ToString(CultureInfo.InvariantCulture)
                    || !long.TryParse(header[2], out ticks) || ticks <= 0 || ticks > DateTime.UtcNow.Ticks
                    || !int.TryParse(header[3], out count) || count < 0) return false;
                var loaded = new Dictionary<long,PageMatch>();
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var f = line.Split('\t'); long id,start; int hero;
                    if (f.Length != 5 || !long.TryParse(f[0],out id) || id <= 0 || loaded.ContainsKey(id)
                        || !long.TryParse(f[1],out start) || start <= 0 || start > uint.MaxValue
                        || !int.TryParse(f[2],out hero) || hero < 0 || f[3].Length > 30 || f[4].Length > 20) return false;
                    loaded.Add(id,new PageMatch { Start=start, Hero=hero, Mode=f[3], Outcome=f[4] });
                }
                if (loaded.Count != count) return false;
                rows = loaded;
                fetched = new DateTime(ticks,DateTimeKind.Utc);
                return true;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool Write(string directory, uint account, DateTime fetched, Dictionary<long,PageMatch> rows)
    {
        string path = PathFor(directory,account), temp = path + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temp,false))
            {
                writer.WriteLine(String.Join("\t","v1",account,fetched.Ticks,rows.Count));
                foreach (var p in rows) writer.WriteLine(String.Join("\t",p.Key,p.Value.Start,p.Value.Hero,p.Value.Mode,p.Value.Outcome));
            }
            if (File.Exists(path)) File.Replace(temp,path,null);
            else File.Move(temp,path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
