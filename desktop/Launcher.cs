using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

internal static class Launcher
{
    private const string Executable = "deaddockStatcollector.exe";
    private static readonly string[] Files = {
        Executable, "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll",
        "WebView2Loader.dll", "WebView2-LICENSE.txt"
    };

    [STAThread]
    private static int Main(string[] args)
    {
        string folder = Path.Combine(Path.GetTempPath(), "deaddock-statcollector-" + Guid.NewGuid().ToString("N"));
        try
        {
            Extract(folder);
            using (var app = Process.Start(new ProcessStartInfo(Path.Combine(folder, Executable))
            {
                WorkingDirectory = folder,
                Arguments = Array.IndexOf(args, "--minimized") >= 0 ? "--minimized" : "",
                UseShellExecute = false
            }))
            {
                if (app == null) throw new InvalidOperationException();
                app.WaitForExit();
                return app.ExitCode;
            }
        }
        catch (IOException) { return ShowError(); }
        catch (UnauthorizedAccessException) { return ShowError(); }
        catch (InvalidOperationException) { return ShowError(); }
        catch (Win32Exception) { return ShowError(); }
        finally
        {
            foreach (string name in Files)
            {
                try { File.Delete(Path.Combine(folder, name)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try { Directory.Delete(folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void Extract(string folder)
    {
        Directory.CreateDirectory(folder);
        var assembly = Assembly.GetExecutingAssembly();
        foreach (string name in Files)
        {
            using (var payload = assembly.GetManifestResourceStream(name))
            {
                if (payload == null) throw new InvalidDataException("Missing bundled file.");
                using (var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    payload.CopyTo(file);
            }
        }
    }

    private static int ShowError()
    {
        MessageBox.Show("수집기를 실행할 수 없습니다. Windows 임시 폴더의 접근 권한을 확인하세요.",
            "deaddock.com 전적 수집", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return 1;
    }
}
