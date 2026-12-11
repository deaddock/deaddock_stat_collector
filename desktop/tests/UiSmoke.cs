using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class UiSmoke
{
    [STAThread]
    private static int Main(string[] args)
    {
        int result = 1;
        Application.EnableVisualStyles();
        using (var window = new Form { ClientSize = new Size(740, 660), ShowInTaskbar = false, Opacity = .01 })
        using (var view = new WebView2 { Dock = DockStyle.Fill })
        using (var timer = new Timer { Interval = 30000 })
        {
            window.Controls.Add(view);
            timer.Tick += (sender, eventArgs) => { Console.Error.WriteLine("WebView2 test timed out."); window.Close(); };
            window.Shown += async (sender, eventArgs) =>
            {
                try
                {
                    timer.Start();
                    var environment = await CoreWebView2Environment.CreateAsync(null, args[1]);
                    await view.EnsureCoreWebView2Async(environment);
                    var web = view.CoreWebView2;
                    var ready = new TaskCompletionSource<bool>();
                    var commands = new System.Collections.Generic.List<string>();
                    Console.WriteLine("WebView2 initialized.");
                    EmbeddedPage.Configure(web, File.ReadAllText(args[0]));
                    web.WebMessageReceived += (s, e) =>
                    {
                        if (e.Source != EmbeddedPage.Address) return;
                        var command = e.TryGetWebMessageAsString();
                        commands.Add(command);
                        if (command == "ready") ready.TrySetResult(true);
                    };
                    web.NavigationCompleted += async (s, e) =>
                    {
                        if (!e.IsSuccess) ready.TrySetException(new InvalidOperationException("Navigation failed: " + e.WebErrorStatus));
                        else
                        {
                            string page = await view.ExecuteScriptAsync("JSON.stringify([location.href, typeof window.chrome?.webview, !!document.querySelector('#dd-manual')])");
                            Console.WriteLine("WebView2 page: " + page);
                        }
                    };
                    web.Navigate(EmbeddedPage.Address);
                    if (await Task.WhenAny(ready.Task, Task.Delay(5000)) != ready.Task)
                        throw new InvalidOperationException("The app page did not message the native host.");
                    await ready.Task;
                    web.PostWebMessageAsJson("{\"type\":\"installed\",\"tag\":\"v0.1.0-beta.1\"}");
                    await Verify(view, "document.querySelector('[data-installed]').innerText==='v0.1.0-beta.1' && document.querySelector('[data-action=release-download]').offsetWidth>0");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":\"v9998.1.1\",\"announce\":true}");
                    await Verify(view, "!document.querySelector('[data-release]').hidden && document.querySelector('[data-release-note]').textContent.includes('v9998.1.1') && !document.querySelector('dialog[open]')");
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=release-download]').click()");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"manual\":true,\"tag\":null,\"confirmed\":true}");
                    await Verify(view, "document.querySelector('[data-notice]').textContent==='최신 버전입니다.'");
                    if (commands.Contains("release-download")) throw new InvalidOperationException("Opened a stale release");
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=release-download]').click()");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":\"v9998.1.1\",\"manual\":true,\"confirmed\":true}");
                    await Verify(view, "document.querySelector('[data-action=release-download]').dataset.tag==='v9998.1.1'");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":null,\"manual\":true,\"announce\":false,\"confirmed\":true}");
                    await Verify(view, "document.querySelector('[data-release-note]').textContent===''");
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=release-download]').click()");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":null,\"manual\":true,\"confirmed\":true}");
                    await Verify(view, "document.querySelector('[data-notice]').textContent==='최신 버전입니다.' && document.querySelector('[data-action=release-download]').offsetWidth>0");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":null,\"manual\":true,\"confirmed\":false}");
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=release-download]').click()");
                    web.PostWebMessageAsJson("{\"type\":\"release\",\"tag\":null,\"manual\":true,\"confirmed\":false}");
                    await Verify(view, "document.querySelector('[data-notice]').textContent==='최신 버전을 확인할 수 없습니다.'");
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=launch-game]').click()");
                    await Verify(view, "document.querySelector('aside > section:first-of-type > [data-action=launch-game] + small').textContent === '실행 옵션 -condebug 를 추가해주세요.'");
                    if (!commands.Contains("launch-game")) throw new InvalidOperationException("Missing Steam launch command");
                    if (!commands.Contains("release-check") || !commands.Contains("release-download")) throw new InvalidOperationException("Missing GitHub download command");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"paused\":false,\"folder\":null,\"apiStatus\":\"연결 정상\",\"account\":\"•••• 1234\",\"matches\":[{\"id\":\"1234\",\"time\":\"20:00\",\"result\":\"Registered\"}],\"guideTab\":0,\"guideSeen\":false}");
                    await Verify(view, "document.querySelector('#dd-manual').open && !document.querySelector('[data-first-only]').hidden");
                    await Verify(view, "document.querySelector('.collection-icon').getBoundingClientRect().width > 0 && getComputedStyle(document.querySelector('.refresh-icon')).animationName === 'none'");
                    await view.ExecuteScriptAsync("document.querySelector('#dd-statcollector-preview').toggleAttribute('data-manual-scan',true)");
                    await Verify(view, "getComputedStyle(document.querySelector('.refresh-icon')).transformOrigin === '8px 8px' || getComputedStyle(document.querySelector('.refresh-icon')).transformOrigin === '12px 12px'");
                    await view.ExecuteScriptAsync("document.querySelector('#dd-statcollector-preview').removeAttribute('data-manual-scan')");
                    await Verify(view, "document.querySelector('[data-matches] .dd-skipped').textContent === '이미 등록됨' && !document.querySelector('[data-matches] .dd-retry')");
                    await view.ExecuteScriptAsync("const f=document.querySelector('[data-filter]'); f.value='pending'; f.dispatchEvent(new Event('change'))");
                    await Verify(view, "document.querySelector('[data-matches]').textContent.includes('이 상태의 최근 경기가 없습니다.')");
                    await view.ExecuteScriptAsync("document.querySelector('[data-filter]').value='all'; document.querySelector('[data-filter]').dispatchEvent(new Event('change'))");
                    await Verify(view, "document.querySelector('[data-matches] .dd-skipped') !== null");
                    await view.ExecuteScriptAsync("document.querySelector('[data-guide-next]').click()");
                    await Verify(view, "document.querySelector('#dd-tab-use').getAttribute('aria-selected') === 'true'");
                    await Verify(view, "Array.from(document.querySelectorAll('.dd-guide-footer button')).every(b=>b.offsetWidth===60 && b.offsetHeight===32)");
                    await view.ExecuteScriptAsync("document.querySelector('#dd-tab-faq').click(); document.querySelectorAll('.dd-faq summary')[0].click(); document.querySelectorAll('.dd-faq summary')[1].click()");
                    await Verify(view, "document.querySelectorAll('.dd-faq details[open]').length === 1 && document.querySelector('[data-guide-next]').textContent === '확인'");
                    await view.ExecuteScriptAsync("document.querySelector('[data-guide-next]').click(); document.querySelector('[data-action=manual]').click()");
                    await Verify(view, "document.querySelector('#dd-tab-faq').getAttribute('aria-selected') === 'true'");
                    await view.ExecuteScriptAsync("document.querySelector('[data-guide-next]').click()");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"busy\":true,\"matches\":[{\"id\":\"1234\",\"justEnded\":true,\"checkingEnd\":true,\"result\":\"Waiting\"}]}");
                    await Verify(view, "document.querySelector('[data-matches] tr').innerText.includes('등록 확인 중')");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"moreHistory\":true,\"changed\":[{\"id\":\"12\",\"result\":\"Registered\"}],\"removed\":[]}");
                    await Verify(view, "document.querySelectorAll('tr[data-id]').length===2 && !document.querySelector('[data-action=more-history]').hidden");
                    await view.ExecuteScriptAsync("window.previousRow=document.querySelector('tr[data-id=\\\"12\\\"]')");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"lastScan\":\"11:00:00\",\"changed\":[],\"removed\":[]}");
                    await Verify(view, "document.querySelector('[data-description]').innerText.includes('11:00:00') && window.previousRow===document.querySelector('tr[data-id=\\\"12\\\"]')");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"changed\":[],\"removed\":[\"12\"]}");
                    await Verify(view, "document.querySelectorAll('tr[data-id]').length===1");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"apiStatus\":\"연결 정상\",\"matches\":[{\"id\":\"1234\",\"hero\":1,\"mode\":\"Street Brawl\",\"outcome\":\"승리\",\"game\":1790000000,\"result\":\"Registered\",\"apiState\":\"등록됨\",\"siteState\":\"미반영\"}]}");
                    await Verify(view, "document.querySelector('tr[data-id] td:nth-child(3)').innerText.includes('Street Brawl') && document.querySelector('tr[data-id] td:nth-child(3)').innerText.includes('승리')");
                    await Verify(view, "document.querySelector('[data-status]').textContent === '자동 수집 중' && (matchMedia('(prefers-reduced-motion:reduce)').matches || getComputedStyle(document.querySelector('.radar')).animationName === 'radar-pulse')");
                    await Verify(view, "document.querySelector('tr[data-outcome=win]') && document.querySelector('[data-group=Registered]').style.getPropertyValue('--share')==='100%'");
                    await Verify(view, "document.querySelector('td img')?.naturalWidth > 0 && document.querySelector('td small').textContent.includes('사이트 미반영')");
                    await view.ExecuteScriptAsync("document.querySelector('.match-open').click()");
                    await Verify(view, "document.querySelector('#match-dialog').open && document.querySelector('[data-details]').textContent.includes('미반영')");
                    await Verify(view, "getComputedStyle(document.querySelector('td .site-missing')).color === 'rgb(243, 174, 120)' && getComputedStyle(document.querySelector('dd.site-missing')).color === 'rgb(243, 174, 120)'");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"matches\":[{\"id\":\"1234\",\"result\":\"Registered\",\"apiState\":\"등록됨\",\"siteState\":\"반영됨\"}]}");
                    await Verify(view, "getComputedStyle(document.querySelector('td .site-published')).color === 'rgb(131, 201, 162)' && getComputedStyle(document.querySelector('dd.site-published')).color === 'rgb(131, 201, 162)'");
                    await view.ExecuteScriptAsync("document.querySelector('#match-dialog [data-close]').click();document.querySelector('[data-group=Registered]').click()");
                    await Verify(view, "document.querySelector('[data-filter]').value==='Registered'");
                    foreach (var id in new[] { "live-dialog", "paths-dialog", "api-dialog" })
                    {
                        await view.ExecuteScriptAsync("window.listHeight=document.querySelector('.scroll-list').clientHeight; window.openerButton=document.querySelector('[data-dialog=" + id + "]'); window.openerButton.focus(); window.openerButton.click()");
                        await Verify(view, "document.querySelector('#" + id + ":modal') && document.querySelector('.scroll-list').clientHeight===window.listHeight && !document.querySelector('[data-live]').checked");
                        if (id == "api-dialog")
                            await Verify(view, "Array.from(document.querySelectorAll('#api-dialog footer button')).every(b=>b.offsetWidth===104 && b.offsetHeight===34 && b.scrollWidth<=b.clientWidth)");
                        await view.ExecuteScriptAsync("document.querySelector('#" + id + " [data-close]').click()");
                        await Verify(view, "document.activeElement===window.openerButton && document.querySelector('[data-filter]').value==='Registered'");
                    }
                    await view.ExecuteScriptAsync("document.querySelector('[data-live]').click();document.querySelector('[data-live]').click();document.querySelector('[data-action=scan]').click();document.querySelector('[data-action=toggle]').click();document.querySelector('[data-sort=sent]').click()");
                    await Verify(view, "document.querySelector('[data-sort=sent]').closest('th').getAttribute('aria-sort')==='descending' && !document.querySelector('dialog[open]')");
                    foreach (var command in new[] { "live:on", "live:off", "scan", "toggle" })
                        if (!commands.Contains(command)) throw new InvalidOperationException("Missing UI command: " + command);
                    await Verify(view, "document.querySelector('[data-toggle-label]').textContent==='일시정지' && getComputedStyle(document.querySelector('.play-mark')).display==='none'");
                    const string monitorButtonsFit = "Array.from(document.querySelectorAll('.dd-monitor button')).every(b=>b.offsetWidth===104 && b.offsetHeight===34 && b.scrollWidth<=b.clientWidth)";
                    await Verify(view, monitorButtonsFit);
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"liveEnabled\":true}");
                    await view.ExecuteScriptAsync("document.querySelector('[data-dialog=live-dialog]').click()");
                    await Verify(view, "document.querySelector('#live-dialog:modal [data-live-setting]').textContent==='켜짐' && document.querySelector('[data-live]').checked");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"liveEnabled\":true,\"paused\":true}");
                    await Verify(view, "document.querySelector('#live-dialog:modal [data-live-setting]').textContent==='켜짐 · 수집 일시정지'");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"liveEnabled\":false,\"paused\":true}");
                    await Verify(view, "document.querySelector('#live-dialog:modal [data-live-setting]').textContent==='꺼짐' && !document.querySelector('[data-live]').checked");
                    await view.ExecuteScriptAsync("document.querySelector('#live-dialog [data-close]').click()");
                    await Verify(view, "document.querySelector('[data-toggle-label]').textContent==='수집 계속' && getComputedStyle(document.querySelector('.pause-mark')).display==='none' && getComputedStyle(document.querySelector('.play-mark')).display!=='none'");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"savedView\":true,\"savedAccount\":\"•••• 0042\",\"historyChecked\":1790000000,\"apiStatus\":\"연결 정상\",\"paused\":false,\"matches\":[{\"id\":\"1234\",\"result\":\"Registered\",\"mode\":\"Street Brawl\",\"outcome\":\"승리\",\"apiState\":\"등록됨\",\"siteState\":\"반영됨\"}]}");
                    await Verify(view, "document.querySelector('[data-status]').textContent==='Steam 로그인 대기' && document.querySelector('[data-account-state]').textContent.includes('읽기 전용') && document.querySelector('[data-history-note]').textContent.includes('저장된 전적') && document.querySelector('[data-matches]').textContent.includes('Street Brawl')");
                    web.PostWebMessageAsJson("{\"type\":\"state\",\"savedView\":false,\"account\":\"•••• 0043\",\"apiStatus\":\"연결 정상\",\"paused\":false}");
                    await Verify(view, "document.querySelector('[data-status]').textContent==='자동 수집 중' && document.querySelector('[data-account]').textContent==='•••• 0043'");
                    foreach (var size in new[] { new Size(1000,640), new Size(800,520) })
                    {
                        window.ClientSize = size;
                        foreach (double zoom in new[] { 1.0, 1.25, 1.5 })
                        {
                            view.ZoomFactor = zoom;
                            await Verify(view, monitorButtonsFit);
                            await Verify(view, @"(() => {
                                const hint=document.querySelector('#launch-help'), card=hint.closest('aside'), text=document.createRange();
                                text.selectNodeContents(hint);
                                return text.getClientRects().length===1 && text.getBoundingClientRect().right<=card.getBoundingClientRect().right
                                    && card.scrollWidth<=card.clientWidth && getComputedStyle(card).scrollbarWidth==='none';
                            })()");
                            await Verify(view, @"(() => { const end=document.querySelector('.live-label-end'), r=document.createRange();
                                r.setStart(end.firstChild,0);r.setEnd(end.firstChild,2);
                                const label=r.getBoundingClientRect(), icon=end.querySelector('span').getBoundingClientRect();
                                return icon.left>=label.right-1 && icon.left-label.right<8 && Math.abs(icon.top-label.top)<3; })()");
                            await Verify(view, "document.querySelector('.bar').getBoundingClientRect().bottom<=innerHeight+1 && document.documentElement.scrollWidth<=innerWidth+1 && document.querySelector('.scroll-list').clientHeight>0");
                        }
                    }
                    view.ZoomFactor = 1.0;
                    await view.ExecuteScriptAsync("document.querySelector('[data-action=manual]').click()");
                    window.ClientSize = new Size(360, 440);
                    await Verify(view, @"(() => { const d=document.querySelector('#dd-manual'), r=d.getBoundingClientRect();
                        return r.width > 0 && r.height > 0 && r.left >= 0 && r.right <= innerWidth + 1 && r.bottom <= innerHeight + 1
                        && document.querySelector('.dd-guide-body').clientHeight > 0; })()");
                    Console.WriteLine("Passed real WebView2 guide launch, tabs, FAQ, reopening and narrow-window checks.");
                    result = 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
                finally { if (!window.IsDisposed) window.Close(); }
            };
            Application.Run(window);
        }
        return result;
    }

    private static async Task Verify(WebView2 view, string condition)
    {
        for (int i = 0; i < 20; i++)
        {
            if (await view.ExecuteScriptAsync(condition) == "true") return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("WebView2 assertion failed: " + condition);
    }
}
