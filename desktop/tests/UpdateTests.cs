using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

internal static class UpdateTests
{
    private sealed class Reply : HttpMessageHandler
    {
        internal byte[] Bytes;
        internal int Status=200;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        { return Task.FromResult(new HttpResponseMessage((HttpStatusCode)Status) {Content=new ByteArrayContent(Bytes)}); }
    }
    private static void Assert(bool ok,string message) {if(!ok) throw new Exception(message);}
    private static void Main()
    {
        string root=Path.Combine(Path.GetTempPath(),"deaddock-update-tests-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            string target=Path.Combine(root,"app.exe"), transaction=Path.Combine(root,"transaction");
            Directory.CreateDirectory(transaction);
            string downloaded=Path.Combine(transaction,"new.exe"), settings=Path.Combine(root,"settings.txt");
            File.WriteAllText(settings,"settings and match history sentinel");
            foreach(string mode in new[]{"success","start-failure","hash-failure","locked-target"}) {
                File.WriteAllText(target,"old"); File.WriteAllText(downloaded,"new");
                var job=new UpdateJob {Target=target,Hash=AppUpdate.Hash(downloaded)};
                if(mode=="hash-failure") job.Hash=new string('0',64);
                int restarts=0, starts=0;
                using(var locked=mode=="locked-target" ? new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.Read) : null) {
                    bool success=AppUpdate.Apply(transaction,job,(path,ready)=>{starts++; return mode=="success";},path=>{restarts++; Assert(File.ReadAllText(path)=="old","Restart old bytes");});
                    Assert(success==(mode=="success"),mode+" result");
                }
                Assert(File.ReadAllText(target)==(mode=="success" ? "new" : "old"),mode+" target");
                Assert(!File.Exists(downloaded) && !File.Exists(Path.Combine(transaction,"old.exe")),mode+" cleanup");
                Assert(restarts==(mode=="success" ? 0 : 1),mode+" restart count");
                Assert(starts==((mode=="success" || mode=="start-failure") ? 1 : 0),mode+" new launch count");
                Assert(File.ReadAllText(settings)=="settings and match history sentinel","Preserve app data");
                Console.WriteLine("PASS replacement: "+mode);
            }
            var bytes=new byte[]{77,90,1,2,3};
            File.WriteAllBytes(target,bytes); string hash=AppUpdate.Hash(target);
            foreach(string mode in new[]{"success","truncated","hash-failure","http-failure","untrusted-host","cancelled"}) {
                var reply=new Reply {Bytes=bytes,Status=mode=="http-failure" ? 503 : 200};
                using(var client=new HttpClient(reply)) {
                    bool failed=false;
                    try {AppUpdate.Download(client,new Uri(mode=="untrusted-host" ? "https://example.com/file.exe" : "https://github.com/deaddock/deaddock_stat_collector/releases/download/v1.0.0/app.exe"),downloaded,
                        mode=="truncated" ? 6 : 5,mode=="hash-failure" ? new string('0',64) : hash,new CancellationToken(mode=="cancelled")).GetAwaiter().GetResult();}
                    catch {failed=true;}
                    Assert(failed==(mode!="success"),mode+" download result");
                    Assert(File.Exists(downloaded)==!failed,mode+" partial cleanup");
                    File.Delete(downloaded);
                }
                Console.WriteLine("PASS download: "+mode);
            }
        } finally {Directory.Delete(root,true);}
    }
}
