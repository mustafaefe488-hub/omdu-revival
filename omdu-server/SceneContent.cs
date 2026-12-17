using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkProtocols;

namespace OmduServer;

// Dynamic content of the menu pages (RequestSceneContent -> ResponseSceneContent), what the live admin site called
// "content boxes": the home page tiles and the store's featured boxes.
//
// How the client uses it (RServiceContent, RSceneMgr.DisplayDynamicContent, UICBTemplate.Init, UIContentBox):
//  * Template.TemplateDefinitionID picks a definition in the client's Resources/CBTemplateDefinitions.xml, whose Name
//    is the prefab loaded from Resources/Prefabs/CBTemplates/<Name>. Unknown IDs log an error and show no tiles.
//  * Each ContentBox: BoxLayoutID must be one of that definition's RDBCBLayout GUIDs, ContentBoxID must equal the
//    BoxGUID of a UIContentBox in the prefab (else the client logs a WARNING and skips it), ContentDefinitionID picks
//    one of ContentDefinitions. Boxes without content stay hidden (UIContentBox.Init is what activates them).
//  * Every tile downloads PrimaryAsset through UIWebTexture ({cdn}<PrimaryAsset>; an empty name requests {cdn} itself,
//    which answers 404 so the tile keeps the prefab's own look); URL tiles open TargetAsset in the browser (or an
//    omdu://card-detail|store-offer|tab-link?x=<value> command in the menu); TextBlock tiles open the template's
//    text popup with the text file at {cdn}<TargetAsset>; TabLink tiles navigate (Challenge, Sabotage and Keystone
//    open the Campaign page on that tab, the others open a store tab by search tag).
//  * Store page: UIStoreCurrencyDisplayMgr.Init looks up EVERY content definition's OfferID in the store without a
//    null check, so a StorePage definition must never name an offer the store does not have.
//
// The live content was authored on Robot's admin site and is lost, and so is its art. Defaults below are GUESS: the
// home page uses HomePage1 (Large + 3 Small), filled with the 2.7 patch notes (a page summarising the published
// notes, see cdn/SOURCES.md) and links to the three Campaign tabs of the final client. No tile has art (none was
// recoverable); drop images into the server's cdn folder and name them in PrimaryAsset to add it. The prefab's BoxGUIDs are not
// in the decompiled code; they are assumed to equal the layout GUIDs (1..4). If the player's output_log.txt shows
// "There was no UIContent Box assigned a BoxGUID of N", fix it in scene_content.json without rebuilding:
//
// scene_content.json next to the server (optional) replaces the defaults scene by scene, e.g.
//   [ { "SceneID": "HomePage", "TemplateDefinitionID": 1009,
//       "Boxes": [ { "BoxID": 1, "LayoutID": 1, "Content": { "ContentType": "TabLink", "ContentSize": "Large",
//                    "TabLink": "Challenge", "PrimaryText": "Weekly Challenge", "PrimaryAsset": "Images/x.png" } } ] } ]
public static class SceneContent
{
    public sealed class SceneDef
    {
        public eSceneID SceneID { get; set; }
        public ulong TemplateDefinitionID { get; set; }
        public List<BoxDef> Boxes { get; set; } = new();
    }

    public sealed class BoxDef
    {
        public ulong BoxID { get; set; }
        public ulong LayoutID { get; set; }
        public ContentDefinition Content { get; set; }
    }

    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static string _path;
    private static DateTime _stamp;
    private static List<SceneDef> _override = new();

    public static void Init(string baseDir) => _path = Path.Combine(baseDir, "scene_content.json");

    // Page the patch-notes tile opens (served from the embedded cdn/ folder). URL tiles hand TargetAsset to the browser
    // as is (UIContentBox.ExecuteURL), so it must be absolute: "{base}" becomes this server's address as the client
    // sees it (HttpFrontend.BaseUrlFor). A TextBlock tile was not used because it needs the template prefab to have a
    // text popup, which the decompiled code cannot confirm (UIContentBox.ExecuteTextBlock logs an error otherwise).
    public const string BasePlaceholder = "{base}";
    public const string PatchNotesPage = "cdn/News/patch-2-7.html";

    public static List<SceneDef> Defaults() => new()
    {
        new SceneDef
        {
            SceneID = eSceneID.HomePage,
            TemplateDefinitionID = 1002,   // HomePage1: layout 1 Large, 2-4 Small
            Boxes =
            {
                Box(1, new ContentDefinition
                {
                    ContentType = eContentType.URL, ContentSize = eContentSize.Large,
                    PrimaryText = "Patch 2.7: A Betta Meta",
                    TargetAsset = BasePlaceholder + PatchNotesPage,
                }),
                Box(2, new ContentDefinition
                {
                    ContentType = eContentType.TabLink, ContentSize = eContentSize.Small, TabLink = eTabLink.Challenge,
                    PrimaryText = "Weekly Challenge",
                }),
                Box(3, new ContentDefinition
                {
                    ContentType = eContentType.TabLink, ContentSize = eContentSize.Small, TabLink = eTabLink.Sabotage,
                    PrimaryText = "Sabotage",
                }),
                Box(4, new ContentDefinition
                {
                    ContentType = eContentType.TabLink, ContentSize = eContentSize.Small, TabLink = eTabLink.Keystone,
                    PrimaryText = "Keystones",
                }),
            },
        },
        // Store featured page: no boxes (see the store note above); the template must still be a real definition
        // because RFeaturedOffersDisplay.Start dereferences it.
        new SceneDef { SceneID = eSceneID.StorePage, TemplateDefinitionID = 1001 },   // StoreFeaturePage1
        new SceneDef { SceneID = eSceneID.LandingPage, TemplateDefinitionID = 1000 }, // LandingPage1
    };

    private static BoxDef Box(ulong id, ContentDefinition c) => new() { BoxID = id, LayoutID = id, Content = c };

    private static List<SceneDef> Overrides
    {
        get
        {
            try
            {
                if (_path == null || !File.Exists(_path)) return _override = new List<SceneDef>();
                var stamp = File.GetLastWriteTimeUtc(_path);
                if (stamp != _stamp)
                {
                    _override = JsonSerializer.Deserialize<List<SceneDef>>(File.ReadAllText(_path), Opts) ?? new();
                    _stamp = stamp;
                    Log.Info($"scene content: {_override.Count} scene(s) loaded from {_path}");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("scene_content.json unreadable, using built-in content: " + ex.Message);
                _override = new List<SceneDef>();
                _stamp = default;
            }
            return _override;
        }
    }

    public static SceneDef Find(eSceneID scene) =>
        Overrides.FirstOrDefault(s => s.SceneID == scene) ?? Defaults().FirstOrDefault(s => s.SceneID == scene);

    public static ResponseSceneContent Build(eSceneID scene, string baseUrl = "http://127.0.0.1:8080/")
    {
        var def = Find(scene);
        var r = new ResponseSceneContent
        {
            Template = new ContentTemplate
            {
                SceneID = scene,
                TemplateID = 1 + (ulong)scene,
                TemplateDefinitionID = def?.TemplateDefinitionID ?? 0,
                ContentBoxes = new List<ContentBox>(),
            },
            ContentDefinitions = new List<ContentDefinition>(),
        };
        if (def == null) return r;
        ulong nextId = 1;
        foreach (var b in def.Boxes ?? new List<BoxDef>())
        {
            if (b?.Content == null) continue;
            var c = Sanitize(b.Content, baseUrl);
            if (c.ContentDefinitionID == 0) c.ContentDefinitionID = 100 * (ulong)(scene + 1) + nextId;
            nextId++;
            r.ContentDefinitions.Add(c);
            r.Template.ContentBoxes.Add(new ContentBox { ContentBoxID = b.BoxID, BoxLayoutID = b.LayoutID, ContentDefinitionID = c.ContentDefinitionID });
        }
        return r;
    }

    // Strings may be null on the wire (written as ""), lists may not.
    private static ContentDefinition Sanitize(ContentDefinition c, string baseUrl)
    {
        string B(string x) => (x ?? string.Empty).Replace(BasePlaceholder, baseUrl);
        return new ContentDefinition
        {
        ContentDefinitionID = c.ContentDefinitionID, ContentType = c.ContentType, ContentSize = c.ContentSize,
        TabLink = c.TabLink, UseLocalContent = c.UseLocalContent,
            PrimaryAsset = B(c.PrimaryAsset), PrimaryText = c.PrimaryText ?? string.Empty,
            SecondaryText = c.SecondaryText ?? string.Empty, TargetAsset = B(c.TargetAsset),
            OfferID = c.OfferID, QuestCurrent = c.QuestCurrent, QuestMax = c.QuestMax,
            URLTexts = c.URLTexts?.Select(x => x ?? string.Empty).ToList() ?? new List<string>(),
            URLImages = c.URLImages?.Select(B).ToList() ?? new List<string>(),
            TargetURLs = c.TargetURLs?.Select(B).ToList() ?? new List<string>(),
        };
    }
}
