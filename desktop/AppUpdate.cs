using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class UpdateJob
{
    public string Target { get; set; }
    public string Hash { get; set; }
    public string Tag { get; set; }
    public int Parent { get; set; }
}

internal static class AppUpdate
{
    internal const string HostVariable = "DEADDOCK_UPDATE_HOST";
    internal const string RequestVariable = "DEADDOCK_UPDATE_REQUEST";
    internal const string ReadyVariable = "DEADDOCK_UPDATE_READY";
    internal const long MaxBytes = 64 * 1024 * 1024;
    internal static string Hash(string path)
    {
        using (var stream=File.OpenRead(path)) using(var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
    }
    internal static bool Allowed(Uri uri)
    {
        return uri.Scheme=="https" && uri.IsDefaultPort && String.IsNullOrEmpty(uri.UserInfo) &&
            (uri.Host=="github.com" || uri.Host=="release-assets.githubusercontent.com" || uri.Host=="objects.githubusercontent.com");
    }
    internal static async Task Download(HttpClient client, Uri uri, string file, long size, string hash, CancellationToken token)
    {
        if (size<=0 || size>MaxBytes || !Regex.IsMatch(hash ?? "", "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("업데이트 검증 정보가 없습니다.");
        try {
            for(int redirect=0;redirect<6;redirect++) {
                if (!Allowed(uri)) throw new InvalidDataException("허용되지 않은 다운로드 주소입니다.");
                using(var response=await client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,token)) {
                    int status=(int)response.StatusCode;
                    if(status==301 || status==302 || status==303 || status==307 || status==308) {
                        if(response.Headers.Location==null) throw new InvalidDataException();
                        uri=new Uri(uri,response.Headers.Location); continue;
                    }
                    response.EnsureSuccessStatusCode();
                    using(var input=await response.Content.ReadAsStreamAsync())
                    using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                        var buffer=new byte[65536]; long total=0; int count;
                        while((count=await input.ReadAsync(buffer,0,buffer.Length,token))>0) {
                            total+=count;
                            if(total>size) throw new InvalidDataException("업데이트 크기가 일치하지 않습니다.");
                            await output.WriteAsync(buffer,0,count,token);
                        }
                        if(total!=size) throw new InvalidDataException("다운로드가 완료되지 않았습니다.");
                    }
                    if(!String.Equals(Hash(file),hash,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("업데이트 파일 검증에 실패했습니다.");
                    return;
                }
            }
            throw new InvalidDataException("다운로드 이동 횟수를 초과했습니다.");
        } catch { if(File.Exists(file)) File.Delete(file); throw; }
    }
    private sealed class Asset { public string name {get;set;} public string browser_download_url {get;set;} public string digest {get;set;} public long size {get;set;} }
    private sealed class Release { public string tag_name {get;set;} public bool draft {get;set;} public bool prerelease {get;set;} public Asset[] assets {get;set;} }
    internal static async Task<string> Prepare(string tag, CancellationToken token)
    {
        string target=Environment.GetEnvironmentVariable(HostVariable);
        string request=Environment.GetEnvironmentVariable(RequestVariable);
        if(String.IsNullOrEmpty(target) || !File.Exists(target) || String.IsNullOrEmpty(request))
            throw new InvalidOperationException("배포용 EXE로 실행한 뒤 다시 시도해 주세요.");
        if(!Regex.IsMatch(tag ?? "",@"^v\d+\.\d+\.\d+(-beta\.\d+)?$")) throw new InvalidDataException();
        string folder=Path.Combine(Path.GetDirectoryName(target),".deaddock-update-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {
            using(var handler=new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false,SslProtocols=System.Security.Authentication.SslProtocols.Tls12})
            using(var client=new HttpClient(handler) {Timeout=TimeSpan.FromMinutes(5),MaxResponseContentBufferSize=1024*1024}) {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("deaddockStatcollector-updater/1.0");
                using(var response=await client.GetAsync("https://api.github.com/repos/deaddock/deaddock_stat_collector/releases/tags/"+tag,token)) {
                    response.EnsureSuccessStatusCode();
                    var release=new JavaScriptSerializer().Deserialize<Release>(await response.Content.ReadAsStringAsync());
                    if(release==null || release.tag_name!=tag || release.draft || release.prerelease) throw new InvalidDataException("공개 릴리스를 확인할 수 없습니다.");
                    var assets=(release.assets ?? new Asset[0]).Where(a=>a.name=="deaddockStatcollector.exe").ToArray();
                    if(assets.Length!=1 || assets[0].digest==null || !assets[0].digest.StartsWith("sha256:")) throw new InvalidDataException("릴리스 파일의 SHA-256 검증 정보가 없습니다.");
                    var asset=assets[0];
                    string prefix="https://github.com/deaddock/deaddock_stat_collector/releases/download/"+tag+"/";
                    if(!asset.browser_download_url.StartsWith(prefix,StringComparison.Ordinal)) throw new InvalidDataException();
                    await Download(client,new Uri(asset.browser_download_url),Path.Combine(folder,"new.exe"),asset.size,asset.digest.Substring(7),token);
                    File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"UpdateHelper.exe"),Path.Combine(folder,"UpdateHelper.exe"));
                    File.WriteAllText(Path.Combine(folder,"job.json"),new JavaScriptSerializer().Serialize(new UpdateJob {Target=target,Hash=asset.digest.Substring(7),Tag=tag}));
                }
            }
            return folder;
        } catch { Directory.Delete(folder,true); throw; }
    }
    internal static bool Apply(string folder, UpdateJob job, Func<string,string,bool> startAndConfirm, Action<string> restartOld)
    {
        string downloaded=Path.Combine(folder,"new.exe"), backup=Path.Combine(folder,"old.exe");
        bool replaced=false;
        try {
            if(!String.Equals(Hash(downloaded),job.Hash,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 mismatch");
            File.Replace(downloaded,job.Target,backup);
            replaced=true;
            if(!startAndConfirm(job.Target,Path.Combine(folder,"ready"))) throw new IOException("New version did not become ready");
        } catch {
            if(replaced) File.Replace(backup,job.Target,null);
            if(File.Exists(downloaded)) File.Delete(downloaded);
            restartOld(job.Target);
            return false;
        }
        // Cleanup failures must never roll back a healthy, running new version.
        try {File.Delete(backup);} catch(IOException) {} catch(UnauthorizedAccessException) {}
        return true;
    }
}

internal static class UpdateHelper
{
    private static int Main(string[] args)
    {
        if(args.Length!=1) return 1;
        string folder=Path.GetFullPath(args[0]);
        try {
            var job=new JavaScriptSerializer().Deserialize<UpdateJob>(File.ReadAllText(Path.Combine(folder,"job.json")));
            if(Path.GetDirectoryName(folder)!=Path.GetDirectoryName(Path.GetFullPath(job.Target)) ||
                !Path.GetFileName(folder).StartsWith(".deaddock-update-",StringComparison.Ordinal)) return 1;
            try {using(var parent=Process.GetProcessById(job.Parent)) if(!parent.WaitForExit(30000)) return 1;} catch(ArgumentException) {}
            bool result=AppUpdate.Apply(folder,job,(target,ready)=> {
                var info=StartInfo(target,folder);
                info.EnvironmentVariables[AppUpdate.ReadyVariable]=ready;
                info.EnvironmentVariables["DEADDOCK_UPDATE_TAG"]=job.Tag;
                using(var process=Process.Start(info)) {
                    if(process==null) return false;
                    // The launcher owns and terminates its child if readiness times out.
                    while(!process.HasExited) {
                        if(File.Exists(ready)) {
                            Thread.Sleep(2000);
                            if(!process.HasExited && File.ReadAllText(ready)==job.Tag) return true;
                            if(process.HasExited) return false;
                        }
                        Thread.Sleep(200);
                    }
                    return false;
                }
            },target=>Process.Start(StartInfo(target,folder)));
            return result ? 0 : 1;
        } catch(Exception error) {
            File.WriteAllText(Path.Combine(folder,"failure.txt"),error.GetType().Name+": "+error.Message);
            return 1;
        }
    }
    private static ProcessStartInfo StartInfo(string target,string folder)
    {
        var info=new ProcessStartInfo(target) {UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(target)};
        info.EnvironmentVariables.Remove(AppUpdate.ReadyVariable);
        info.EnvironmentVariables["DEADDOCK_UPDATE_CLEANUP"]=folder;
        info.EnvironmentVariables["DEADDOCK_UPDATE_HELPER_PID"]=Process.GetCurrentProcess().Id.ToString();
        return info;
    }
}
