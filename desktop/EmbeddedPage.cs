using System;
using System.IO;
using System.Text;
using Microsoft.Web.WebView2.Core;

internal static class EmbeddedPage
{
    internal const string Address = "https://statcollector.deaddock.invalid/";

    internal static void Configure(CoreWebView2 web, string html)
    {
        byte[] page = Encoding.UTF8.GetBytes(html);
        web.NavigationStarting += (sender, args) => { if (args.Uri != Address) args.Cancel = true; };
        web.AddWebResourceRequestedFilter("https://statcollector.deaddock.invalid/*", CoreWebView2WebResourceContext.All);
        web.WebResourceRequested += (sender, args) =>
        {
            bool document = args.Request.Uri == Address && args.Request.Method == "GET";
            var stream = new MemoryStream(document ? page : new byte[0], false);
            args.Response = web.Environment.CreateWebResourceResponse(stream, document ? 200 : 404,
                document ? "OK" : "Not Found", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        };
    }
}
