using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using System.Threading;
using System.Web.Script.Serialization;

internal static class Launcher
{
    private const string Executable = "deaddockStatcollector.exe";
    private static readonly string[] Files = {
        Executable, "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll",
        "WebView2Loader.dll", "WebView2-LICENSE.txt", "UpdateHelper.exe"
    };

    [STAThread]
    private static int Main(string[] args)
    {
        string folder = Path.Combine(Path.GetTempPath(), "deaddock-statcollector-" + Guid.NewGuid().ToString("N"));
        try
        {
            CleanupUpdate();
            Extract(folder);
            string request=Path.Combine(folder,"update-request.txt");
            var info=new ProcessStartInfo(Path.Combine(folder, Executable))
            {
                WorkingDirectory = folder,
                Arguments = Array.IndexOf(args, "--minimized") >= 0 ? "--minimized" : "",
                UseShellExecute = false
            };
            info.EnvironmentVariables[AppUpdate.HostVariable]=Assembly.GetExecutingAssembly().Location;
            info.EnvironmentVariables[AppUpdate.RequestVariable]=request;
            using (var app = Process.Start(info))
            {
                if (app == null) throw new InvalidOperationException();
                string ready=Environment.GetEnvironmentVariable(AppUpdate.ReadyVariable);
                if(!String.IsNullOrEmpty(ready)) {
                    DateTime deadline=DateTime.UtcNow.AddSeconds(60);
                    while(!app.HasExited && !File.Exists(ready) && DateTime.UtcNow<deadline) Thread.Sleep(100);
                    if(!File.Exists(ready) || File.ReadAllText(ready)!=Environment.GetEnvironmentVariable("DEADDOCK_UPDATE_TAG")) {
                        if(!app.HasExited) {app.Kill(); app.WaitForExit();}
                        return 1;
                    }
                }
                app.WaitForExit();
                if(app.ExitCode==42 && File.Exists(request)) {
                    string transaction=File.ReadAllText(request);
                    string jobFile=Path.Combine(transaction,"job.json");
                    var job=new JavaScriptSerializer().Deserialize<UpdateJob>(File.ReadAllText(jobFile));
                    if(job.Target!=Assembly.GetExecutingAssembly().Location) throw new InvalidDataException();
                    job.Parent=Process.GetCurrentProcess().Id;
                    File.WriteAllText(jobFile,new JavaScriptSerializer().Serialize(job));
                    try {
                        Process.Start(new ProcessStartInfo(Path.Combine(transaction,"UpdateHelper.exe"),"\""+transaction+"\"") {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden});
                    } catch {
                        Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location) {UseShellExecute=false});
                        throw;
                    }
                }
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
            try {File.Delete(Path.Combine(folder,"update-request.txt"));} catch(IOException) {} catch(UnauthorizedAccessException) {}
            try { Directory.Delete(folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void CleanupUpdate()
    {
        string folder=Environment.GetEnvironmentVariable("DEADDOCK_UPDATE_CLEANUP");
        string host=Assembly.GetExecutingAssembly().Location;
        int pid;
        if(String.IsNullOrEmpty(folder) || Path.GetDirectoryName(Path.GetFullPath(folder))!=Path.GetDirectoryName(host) ||
            !Path.GetFileName(folder).StartsWith(".deaddock-update-",StringComparison.Ordinal) ||
            !int.TryParse(Environment.GetEnvironmentVariable("DEADDOCK_UPDATE_HELPER_PID"),out pid)) return;
        var thread=new Thread(()=> {
            try {
                try {using(var helper=Process.GetProcessById(pid)) helper.WaitForExit();} catch(ArgumentException) {}
                // Keep the backup if recovery itself failed.
                if(File.Exists(Path.Combine(folder,"old.exe"))) return;
                Directory.Delete(folder,true);
            } catch(IOException) {} catch(UnauthorizedAccessException) {}
        });
        thread.IsBackground=true; thread.Start();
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
