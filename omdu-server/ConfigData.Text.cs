using System.Collections.Generic;

namespace OmduServer;

// Player-facing text the server sends that the client shows as is (Localization.Get falls back to the literal string
// when the value is not a key of its table). Kept apart from the numbers in ConfigData.cs.
public static partial class ConfigData
{
    // Weekly challenge descriptions, keyed by ChallengeTable title. The Weekly Challenge tab shows the challenge map's
    // MapDescription (UIWeeklyChallengeTab.RefreshMapDisplay: DescriptionLabel.text = rDBGameMap.Description, via
    // RDBGameMap: Localization.Get(gameMap.MapDescription) [client]). SOURCE: Project Rechained
    // SingleplayerLauncher/Entities/Battlegrounds/WeeklyChallenge.cs "Description" (the live in-game texts, commit
    // 0086a84), verbatim except "arcane-pòwered" -> "arcane-powered". The original loc keys are unknown (the menu's
    // StreamingAssets/Localization table was not in the uploaded client files), so the English text is sent.
    // A lazy property, not a field: static field initialisers of a partial class run in an unspecified file order, and
    // ConfigData.Maps (ConfigData.cs) is built from this table during type initialisation.
    private static Dictionary<string, string> _challengeDescriptions;
    public static Dictionary<string, string> ChallengeDescriptions => _challengeDescriptions ??= new()
    {
        ["Alms for the Poor"] =
            "Your hero will have to rely on handouts in this challenge. Once the hero's starting coin runs out, the only coin generated in the level is the coin that drops with each wave--no coin from combos, kills, or abilities. Don't forget to pick up coin!",
        ["Do The Trap Shuffle"] =
            "In this challenge, you start with all the trap money you're going to get, and your main weapon does no damage. Use your traps, abilities, and gear to stop the waves of Unchained minions!",
        ["Dodge City"] =
            "Ranged minions roam this battleground backed up by their heavy friends. Your hero better learn how to duck and dodge to complete this challenge.",
        ["Doublets!"] =
            "No, you're NOT seeing double. In this weekly challenge, waves double in size each wave for 5 waves. Do you think your hero can stop this prison break?",
        ["Freezed to Meet You"] =
            "It's all ice, ice, baby! All the enemies on this level deal frost damage, and so do all the heroes and traps. Do you have what it takes to thaw this challenge out?",
        ["Fun with Physics"] =
            "Give your enemies a physics lesson. Achieve victory with only physics traps to beat this challenge.",
        ["Gotta Go Fast"] =
            "Everyone's in a hurry in this weekly challenge. Both minions and heroes move at increased speed, but don't count on getting a break for your hero to catch its breath, This challenge has NO go breaks.",
        ["Grand Finale"] =
            "Chain boom barrel explosions together to defeat the Wu Xing dynasty.",
        ["I'm the Boss Now"] =
            "This challange pits you against numerous bosses. Take them down using big game traps.",
        ["Inferiority Complex"] =
            "Assert your superiority by surviving this challenge as a melee hero with 1 health. Keep your eyes peeled for archers!",
        ["Keep Your Distance"] =
            "This challenge puts a large aura around your Hero that heals minions. Defeat the minions at long range.",
        ["Library-rinth"] =
            "Use barricades to turn this library into a bookshelf maze if you want a chance to win this weekly challenge!",
        ["Memory Lanes"] =
            "Survive a single wave without using the minimap. You'll need to use your memory to keep track of where enemies are coming from.",
        ["Off the Chain!"] =
            "Your hero will have to stay Unchained to tackle all the heavy units and bosses this challenge throws at you. Luckily, some Unchained drops will help you along the way. Make sure to pick them up and keep your Unchained meter glowing and going.",
        ["One and Done"] =
            "In this challenge, your rift starts out with one rift point left before it fails. Keep ALL enemies out of it or you'll be \"one and done!\"",
        ["Playing With Fire"] =
            "Start at battle level 3 equipped with only coin and mostly non-damage dealing traps in this weekly challenge. Minions are exceptionally lethal and come from unstable rifts at every angle too. Don't let this challenge burn you out!",
        ["Purple Maze"] =
            "Purple it up with OMD!U's arcane-powered heroes and maze it up with totally free barricades and traps. But be prepared; this challenge features HUGE waves of minions after the first wave.",
        ["Rift Instability"] =
            "Something has gone terribly wrong with the rifts at this jungle fortress. Stop the unstable rifts and the enemies controlling them.",
        ["Rolling in it"] =
            "You'll need to be rolling in it to afford these traps. Good things come to those who wait.",
        ["The Merc's Litter"] =
            "Battle enemy mercenaries and their tiny kobold friends in this weekly challenge.",
        ["Vanishing Act"] =
            "Sneaky, invisible enemies are trying to overtake Frostbite Fortress in this weekly challenge. Damage them to knock them into visibility and defeat them.",
        ["We Can Rebuild It"] =
            "Be prepared to build and rebuild your killboxes to deal with waves of every minion and boss type Centre has to offer. You'll have to think quickly about your strategy to complete this challenge!",
        ["Your Own Devices"] =
            "Use the Great Wall Barricade and little else but your hero's abilities to keep enemies out of your rift in this challenge. Don't forget to bring some gear!",
    };
}
