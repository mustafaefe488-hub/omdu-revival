#!/usr/bin/env python3
"""Extract the OMDU menu's localization tables into omdu-server/data/loc/.

Where the menu keeps its text (decompiled Assembly-CSharp, RGameMgr.Awake + Localization + ByteReader):
    <SpitfireDashboard_Data>/StreamingAssets/Localization/<lang>/Dashboard_<lang>.txt
read with File.ReadAllText (UTF-8), one "key = value" per line, "//" comments, "\\n" = newline, keys
case-insensitive. <lang> is the two-letter "Robot" code (en de fr es it pl tr pt ru zh pseudo).
The Unity asset files (resources.assets, sharedassets0.assets) do NOT hold this table: their TextAssets are
the Resources/*.xml configs only, and the NGUI prefabs carry keys/placeholder text. This script still scans them
(with UnityPy) for any TextAsset shaped like a key = value table, so a different client build is covered too.

usage: python3 -I extract_loc.py <SpitfireDashboard_Data dir or game root> [out dir]
Writes <out>/Dashboard_<lang>.txt (verbatim copy) and prints a summary of the key families the server cares about.
"""
import os, re, shutil, sys, collections

def parse(text):
    """NGUI ByteReader.ReadDictionary, as the client does it."""
    d = {}
    for line in re.split(r'[\r\n]+', text):
        line = line.lstrip(''.join(chr(c) for c in range(32)))
        if not line or line.startswith('//'):
            continue
        parts = [p for p in line.split('=', 1) if p != '']
        if len(parts) == 2:
            d[parts[0].strip().lower()] = parts[1].strip().replace('\\n', '\n')
    return d

def find_data_dir(p):
    for c in (p, os.path.join(p, 'Dashboard', 'Bin', 'SpitfireDashboard_Data')):
        if os.path.isdir(os.path.join(c, 'StreamingAssets')) or os.path.exists(os.path.join(c, 'resources.assets')):
            return c
    sys.exit('not a SpitfireDashboard_Data folder: ' + p)

def from_streaming_assets(data, out):
    found = {}
    root = os.path.join(data, 'StreamingAssets', 'Localization')
    if not os.path.isdir(root):
        print('  no StreamingAssets/Localization folder in', data)
        return found
    for lang in sorted(os.listdir(root)):
        src = os.path.join(root, lang, 'Dashboard_%s.txt' % lang)
        if os.path.isfile(src):
            shutil.copyfile(src, os.path.join(out, 'Dashboard_%s.txt' % lang))
            found[lang] = parse(open(src, encoding='utf-8-sig', errors='replace').read())
    return found

def from_assets(data, out):
    found = {}
    try:
        import UnityPy
    except ImportError:
        print('  UnityPy not installed (pip install UnityPy): asset scan skipped')
        return found
    for name in ('resources.assets', 'sharedassets0.assets'):
        path = os.path.join(data, name)
        if not os.path.exists(path):
            continue
        env = UnityPy.load(path)
        for o in env.objects:
            if o.type.name != 'TextAsset':
                continue
            ta = o.read()
            raw = ta.m_Script
            text = raw if isinstance(raw, str) else raw.decode('utf-8', 'replace')
            table = parse(text)
            shaped = sum(1 for l in text.splitlines() if re.match(r'^\s*[\w.]+\s*=', l))
            print('  %s TextAsset %-22s %7d bytes, %d key=value lines' % (name, ta.m_Name, len(text), shaped))
            if shaped >= 50 and not text.lstrip('﻿').startswith('<'):
                lang = ta.m_Name
                open(os.path.join(out, 'Dashboard_%s.txt' % lang), 'w', encoding='utf-8').write(text)
                found[lang] = table
    return found

def summary(tables):
    fams = ('quests.quest_', 'achievements.achievement_', 'buckets.', 'gameselectpage_', 'awarditem_',
            'campaignpage_', 'keystone', 'chaos', 'dailylogin', 'playerprogresspopup_', 'storepage', 'inbox')
    for lang, t in sorted(tables.items()):
        c = collections.Counter(next((f for f in fams if k.startswith(f)), None) for k in t)
        print('%s: %d keys; ' % (lang, len(t)) + ', '.join('%s %d' % (f, n) for f, n in sorted(c.items(), key=str) if f))
    en = tables.get('en')
    if en:
        q = sorted({int(m.group(1)) for k in en for m in [re.match(r'quests\.quest_(\d+)_name$', k)] if m})
        a = sorted({int(m.group(1)) for k in en for m in [re.match(r'achievements\.achievement_(\d+)_name$', k)] if m})
        print('quest GUIDs with text (%d): %s' % (len(q), q))
        print('achievement GUIDs with text (%d): %s' % (len(a), a[:400]))
        for k in sorted(en):
            if '%' in en[k] and re.search(r'bonus|matchmak|owned|xp', k + en[k], re.I):
                print('  %-60s = %s' % (k, en[k][:160]))
        print('keys the server cites as SOURCE (docs/loc-findings.md):')
        for k in FACT_KEYS:
            print('  %-60s = %s' % (k, en.get(k.lower(), '(missing)')[:200].replace('\n', ' | ')))
    for lang, t in sorted(tables.items()):
        if lang != 'en' and t and not any(v for v in t.values()):
            print('%s: every value is empty (keys only): selecting this language shows raw keys everywhere' % lang)
        elif lang != 'en' and not t:
            print('%s: no key has a value (lines are "key=" only): selecting this language shows raw keys everywhere' % lang)

# Keys whose text settles a number or rule in the server (see docs/loc-findings.md, "Settled by the text table").
FACT_KEYS = [
    'CardItem_OwnedHeroBonusDescription', 'PostGameRewardPage2_UnownedHeroXPNotice', 'GameSelectPage_SurvivalMatchmakeDesc',
    'CampaignPage_MatchmakeBonus', 'GameSelectPage_SurvivalMatchmakeRewardBonusDescription', 'PostGameRewardPage2_StarBonus',
    'CampaignPage_BucketSelect_StarCountAmounts', 'CampaignPage_BucketSelect_OtherStars', 'CampaignPage_BucketSelect_RewardTooltipHeroChest',
    'CampaignPage_BucketSelect_BucketChestSpecialCondition', 'CampaignPage_RiftsUnlockTooltip', 'CampaignPage_Overview_SabotageLocked',
    'PlayerProgressPopup_DailyLoginDescription', 'PlayerProgressPopup_LoginProgressForMonth', 'PlayerProgressPopup_DailyLoginComplete',
    'Achievements.Achievement_1075_Desc', 'SabotageTiers_GoldTier1', 'SabotageTiers_DiamondTier5', 'SabotageTierHeader_Gold',
    'LoginPage_eRegistrationStatus_NicknameTooShort', 'LoginPage_eRegistrationStatus_NicknameTooLong',
    'LoginPage_eRegistrationStatus_InvalidNickname', 'GameSelectPage_SurvivalPracticeDesc', 'CampaignPage_CantLaunchWithPartySize',
    'CampaignPage_Sabotage_LeaderboardGuildRankRequirements', 'StorePage_KeystoneDescription', 'StorePage_AboutGibsDetails',
    'PostGameStatsPage_ReducedReward',
]

def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    data = find_data_dir(sys.argv[1])
    out = sys.argv[2] if len(sys.argv) > 2 else os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'data', 'loc')
    os.makedirs(out, exist_ok=True)
    print('StreamingAssets:')
    tables = from_streaming_assets(data, out)
    print('Unity assets:')
    for k, v in from_assets(data, out).items():
        tables.setdefault(k, v)
    if not tables:
        print('NO localization table found. Copy <game>/Dashboard/Bin/SpitfireDashboard_Data/StreamingAssets/Localization/ and rerun.')
        return 1
    summary(tables)
    return 0

if __name__ == '__main__':
    sys.exit(main())
