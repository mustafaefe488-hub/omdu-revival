using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using NetworkProtocols;

// Dynamic content and every URL the menu builds from ResponseDashboardConfigs:
//  * BaseCDNContentURL must point at our HTTP server (the address/port this client used) and end with '/'.
//  * Scene content (home/store/landing): template definition exists in CBTemplateDefinitions.xml, every box names a
//    layout of it and a content definition; every asset the boxes make the client download answers 200 with a type
//    the client can use (UIWebTexture: image, ExecuteTextBlock: text, ExecuteURL: http page or omdu:// command).
//  * Store page: UIStoreCurrencyDisplayMgr.Init dereferences the offer of every content definition, so each OfferID
//    must exist in the store.
//  * Web links (forums, support, ...): 200 text/html.
//  * Store offer art: non-empty ImageName must be served; the CDN must not serve files outside its folder.
public static partial class Program
{
    static readonly HttpClient CdnHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    static (int Status, string Type, byte[] Body) Get(string url)
    {
        try
        {
            using var resp = CdnHttp.GetAsync(url).GetAwaiter().GetResult();
            return ((int)resp.StatusCode, resp.Content.Headers.ContentType?.MediaType ?? string.Empty, resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
        }
        catch (Exception ex) { return (-1, ex.GetType().Name + ": " + ex.Message, Array.Empty<byte>()); }
    }

    // UIWebTexture.Init / UIContentBox: relative names are joined with Path.Combine (absolute http names kept).
    static string CdnUrl(string baseCdn, string rel) =>
        rel != null && rel.StartsWith("http", StringComparison.InvariantCultureIgnoreCase) ? rel : Path.Combine(baseCdn, rel ?? string.Empty);

    static void ExpectServed(string url, string what, params string[] types)
    {
        var (status, type, body) = Get(url);
        if (!Checks.Expect(status == 200, "cdn", $"{what}: GET {url} -> {status} {type}")) return;
        Checks.Expect(types.Any(t => type.StartsWith(t, StringComparison.OrdinalIgnoreCase)), "cdn", $"{what}: {url} served as '{type}', expected {string.Join(" or ", types)}");
        Checks.Expect(body.Length > 0, "cdn", $"{what}: {url} is empty (UIWebTexture / WWW treat size 0 as a failure)");
    }

    static void CdnAndContent()
    {
        var cfg = DB.ConfigService.DashboardConfigs;
        string httpBase = MenuClient.HttpBase.TrimEnd('/') + "/";
        string cdn = cfg.BaseCDNContentURL ?? string.Empty;
        Checks.Expect(cdn.StartsWith(httpBase, StringComparison.OrdinalIgnoreCase), "cdn", $"BaseCDNContentURL '{cdn}' does not point at this server ({httpBase})");
        Checks.Expect(cdn.EndsWith("/"), "cdn", $"BaseCDNContentURL '{cdn}' must end with '/' (client appends 'Videos/...' with string.Format)");

        // Web links opened in the browser (RCommon.URLPressed).
        var links = new Dictionary<string, string>
        {
            ["ForumsUrl"] = cfg.ForumsUrl, ["CustomerServiceUrl"] = cfg.CustomerServiceUrl, ["PlayerReportingUrl"] = cfg.PlayerReportingUrl,
            ["LeaderboardUrl"] = cfg.LeaderboardUrl, ["ChestContentsUrl"] = cfg.ChestContentsUrl, ["ReferAFriendURL"] = cfg.ReferAFriendURL,
            ["EULAUrl"] = cfg.EULAUrl, ["TermsOfServiceUrl"] = cfg.TermsOfServiceUrl, ["ResetPasswordUrl"] = cfg.ResetPasswordUrl,
        };
        foreach (var (name, url) in links)
        {
            if (string.IsNullOrEmpty(url)) continue;
            Checks.Expect(url.StartsWith(httpBase, StringComparison.OrdinalIgnoreCase) || !url.Contains("127.0.0.1"), "links", $"{name} '{url}' points at a local address other than this server");
            if (url.StartsWith(httpBase, StringComparison.OrdinalIgnoreCase)) ExpectServed(url, name, "text/html");
        }

        // Scene content for every page that asks for it.
        int ev = MenuClient.EvMark();
        foreach (var scene in new[] { eSceneID.HomePage, eSceneID.StorePage, eSceneID.LandingPage })
            DB.ContentService.SendSceneContentRequest(scene);
        DB.StoreService.SendStoreDataRequest();
        MenuClient.WaitUntil(() => MenuClient.EventsSince("ContentService.OnSceneContentReceived", ev).Count() >= 3, 10, "scene content for home/store/landing");
        MenuClient.WaitEvent("StoreService.OnStoreDataReceived", ev);
        var offers = DB.StoreService.CurrentStore?.Offers ?? new List<RDBOffer>();
        foreach (var e in MenuClient.EventsSince("ContentService.OnSceneContentReceived", ev))
        {
            var scene = (eSceneID)e.Args[0];
            var tpl = (RDBCBTemplate)e.Args[1];
            var defs = (RDBCBDefinitions)e.Args[2];
            var tdef = DB.TemplateDefinitions.FindTemplateDefn(tpl.TemplateDefnGUID);
            if (!Checks.Expect(tdef != null, "content", $"{scene}: template definition {tpl.TemplateDefnGUID} not in CBTemplateDefinitions.xml (RSceneMgr.DisplayDynamicContent fails)")) continue;
            int tiles = 0;
            foreach (var box in tpl.ContentBoxList)
            {
                var layout = tdef.FindLayoutBox(box.BoxLayoutGUID);
                Checks.Expect(layout != null, "content", $"{scene}: box {box.GUID} names layout {box.BoxLayoutGUID}, not in {tdef.Name}");
                var c = defs.FindCBContent(box.ContentDefnGUID);
                if (!Checks.Expect(c != null, "content", $"{scene}: box {box.GUID} names content definition {box.ContentDefnGUID}, not sent")) continue;
                tiles++;
                if (layout != null && layout.Size != c.CBSize) Checks.Note($"{scene}: box {box.GUID} size {c.CBSize} on a {layout.Size} layout (client only logs a warning)");
                string what = $"{scene} box {box.GUID} ({c.CBType} '{c.PrimaryText}')";
                // PrimaryAsset is always downloaded; an empty one is allowed (no art) and is answered 404 by design.
                if (!string.IsNullOrEmpty(c.PrimaryAsset)) ExpectServed(CdnUrl(cdn, c.PrimaryAsset), what + " PrimaryAsset", "image/");
                foreach (var img in c.URLImages ?? new List<string>())
                    if (!string.IsNullOrEmpty(img)) ExpectServed(CdnUrl(cdn, img), what + " URLImage", "image/");
                switch (c.CBType)
                {
                    case eContentType.TextBlock:
                        ExpectServed(CdnUrl(cdn, c.TargetAsset), what + " text", "text/");
                        break;
                    case eContentType.URL:
                        if (c.TargetAsset.StartsWith("omdu://", StringComparison.OrdinalIgnoreCase)) break;
                        Checks.Expect(c.TargetAsset.StartsWith("http", StringComparison.OrdinalIgnoreCase), "content", $"{what}: URL target '{c.TargetAsset}' is not absolute (ExecuteURL opens it as is)");
                        if (c.TargetAsset.StartsWith(httpBase, StringComparison.OrdinalIgnoreCase)) ExpectServed(c.TargetAsset, what + " page", "text/html");
                        break;
                    case eContentType.TabLink:
                        Checks.Expect(c.TabLink != eTabLink.None && c.TabLink != eTabLink.Leaderboards, "content", $"{what}: tab link {c.TabLink} does nothing in the final client");
                        break;
                    case eContentType.HTML:
                        Checks.Fail("content", $"{what}: eContentType.HTML is not supported by the final client");
                        break;
                }
                if (c.CBType == eContentType.StoreOffer || c.OfferID != 0)
                    Checks.Expect(offers.Any(o => o.OfferID == c.OfferID), "content", $"{what}: offer {c.OfferID} not in the store");
            }
            if (scene == eSceneID.StorePage)
                foreach (var c in defs.CBDefinitions)
                    Checks.Expect(offers.Any(o => o.OfferID == c.OfferID), "content", $"StorePage content {c.GUID}: offer {c.OfferID} not in the store (UIStoreCurrencyDisplayMgr.Init would throw)");
            if (scene == eSceneID.HomePage) Checks.Expect(tiles > 0, "content", "home page has no tiles");
        }

        // Store art (UIStoreOffer / RFeaturedOffersDisplay / UIOfferPanel -> UIWebTexture.Init(ImageName)).
        int noArt = 0;
        foreach (var o in offers)
        {
            if (string.IsNullOrEmpty(o.ImageName)) { if (o.HasTag("Featured")) noArt++; continue; }
            ExpectServed(CdnUrl(cdn, o.ImageName), $"store offer {o.OfferID} ImageName", "image/");
        }
        if (noArt > 0) Checks.Note($"{noArt} offer(s) tagged Featured have no ImageName: the featured carousel requests {cdn} for them (404, no art)");

        // The CDN serves its own folder only.
        foreach (var bad in new[] { "..%2Fserver_key.xml", "..%5Cserver_key.xml", "News%2F..%2F..%2Fserver_key.xml" })
        {
            var (status, _, body) = Get(cdn + bad);
            Checks.Expect(status == 404 && !System.Text.Encoding.UTF8.GetString(body).Contains("RSAKeyValue"), "cdn", $"CDN path '{bad}' escaped the cdn folder ({status})");
        }
        // A missing file is a plain 404 (client keeps the widget's own look), never a server error.
        Checks.Expect(Get(cdn + "Videos/en/sabotage.mp4").Status == 404, "cdn", "missing video should answer 404");
    }
}
