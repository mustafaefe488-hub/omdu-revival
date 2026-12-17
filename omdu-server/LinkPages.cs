using System;
using System.Collections.Generic;
using System.Net;

namespace OmduServer;

// Pages behind the web links of ResponseDashboardConfigs. The menu opens them in the player's browser
// (RCommon.URLPressed -> Process.Start): Forums (card details), Customer Service (game menu), Player Reporting
// (post-game stats), Leaderboards (profile), Chest Contents (store), Refer a Friend (friends panel), EULA and Terms of
// Service (login page). The live targets were Robot Entertainment web pages that no longer exist, so each link opens
// a short local page saying what it was and where the in-game equivalent is, instead of a browser error.
public static class LinkPages
{
    private static readonly Dictionary<string, (string Title, string Body)> Pages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["forums"] = ("Forums",
            "The official Orcs Must Die! Unchained forums closed together with the live servers (April 2019)."),
        ["support"] = ("Customer Service",
            "Robot Entertainment's support site for Orcs Must Die! Unchained is no longer available. This is a private server: " +
            "the server window and its server.log file show what happened."),
        ["report"] = ("Report a Player",
            "Player reports went to Robot Entertainment's support team, which no longer exists. On a private server, talk to the person running it."),
        ["leaderboards"] = ("Leaderboards",
            "The web leaderboards are gone. The in-game leaderboards (weekly challenge, maps, keystones, Sabotage) are served by this server."),
        ["chests"] = ("Chest Contents",
            "Chest contents and odds were listed on the official website. In the game, use the info button on a chest in the store to see what it can contain."),
        ["refer"] = ("Refer a Friend",
            "The refer-a-friend program ended with the live servers. Friends can join this server with the OMDU setup's \"join a friend\" option."),
        ["eula"] = ("End User License Agreement",
            "The game's EULA was hosted by Robot Entertainment and is no longer online."),
        ["tos"] = ("Terms of Service",
            "The game's Terms of Service were hosted by Robot Entertainment and are no longer online."),
    };

    public static bool TryGet(string path, out string html)
    {
        html = null;
        string key = path.Trim('/');
        int q = key.IndexOfAny(new[] { '?', '#', '/' });
        if (q >= 0) key = key[..q];
        if (!Pages.TryGetValue(key, out var p)) return false;
        string t = WebUtility.HtmlEncode(p.Title), b = WebUtility.HtmlEncode(p.Body);
        html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Orcs Must Die! Unchained - " + t + "</title>" +
               "<style>body{background:#0b1a2a;color:#e8e8e8;font-family:Segoe UI,Arial,sans-serif;max-width:640px;margin:60px auto;padding:0 20px}" +
               "h1{color:#ffc83d;font-size:26px}p{line-height:1.5}</style></head><body>" +
               "<h1>" + t + "</h1><p>" + b + "</p></body></html>";
        return true;
    }

    public static IEnumerable<string> Paths => Pages.Keys;
}
