using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

// Compile against either version of SiteRecords to compare the same workload.
internal static class ListTraffic
{
    private sealed class Counter : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("{\"listed\":[]}")
            });
        }
    }
    private static void Main(string[] args)
    {
        var now = new DateTime(2026,12,12,0,0,0,DateTimeKind.Utc);
        var handler = new Counter();
        string cache = Path.GetTempFileName();
        try {
            for (int hour=0;hour<24;hour++) {
                using (var site = new SiteRecords(handler,()=>now)) {
                    site.OpenCache(cache);
                    for (int tick=0;tick<240;tick++,now=now.AddSeconds(15))
                        site.CheckList(42,new long[]{1,2,3},CancellationToken.None).Wait();
                }
            }
            Console.WriteLine("24 hours, 3 unresolved matches, hourly restart: " + handler.Requests + " requests");
            if (args.Length>0 && handler.Requests!=int.Parse(args[0])) Environment.ExitCode=1;
        } finally {File.Delete(cache);}
    }
}
