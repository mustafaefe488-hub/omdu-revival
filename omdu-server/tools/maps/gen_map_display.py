# Usage: python3 -I tools/maps/gen_map_display.py <SpitfireDashboard_Data> <re/uc dir> [server dir]
#
# Generates the per-map display data the menu shows on the map select screens (ConfigData.MapDisplay.gen.cs) and the
# list of client asset / text names it relies on (data/client-assets/map-display-assets.txt, read by the tests).
#
# Inputs (all the game's own files):
#   <SpitfireDashboard_Data>/Resources/DataMap.xml, CardDatabase.xml   mobs, bosses, the wave cards that give a mob its icon
#   <SpitfireDashboard_Data>/resources.assets                         NGUI atlas sprite names, MapImages textures (UnityPy)
#   <SpitfireDashboard_Data>/StreamingAssets/Localization/en/Dashboard_en.txt   the live map record keys (MapDescriptions.*,
#                                                                     MapSubBucketSuggestedLevelRange.*, MapNames.*)
#   <re/uc>/ROnslaught*.uc, RWave*.uc                                 each map's wave blocks (decompiled game script)
#   ConfigData.cs                                                     the server's map tables (umaps, levels, waves, codes)
#
# What the client does with the fields [decompiled Assembly-CSharp]:
#   GameMap.Mobs            UICampaignMapDetailsView.PopulateMinionDisplay / UIGameInfoPopupPanel / UICustomGamesTab:
#                           DataMap.FindCardByMobGUID(guid) (RDBBoss by GUID, else the RDBMob's DisplayWave = first RDBWave
#                           with a CardGUID whose MobRefs hold it) -> CardDatabase card -> sprite "Ico_{CardPrefab}"
#   GameMap.Flag*           special condition icons (UICampaignMapDetailsView.PopulateSpecialConditions, popup tiles)
#   SplashImage             atlas sprite "{x}_camp_sm" (UIMapItem tile, keystone, leaderboards; NGUI: case-sensitive) and
#                           Resources "MapImages/{x}_camp_med" (post-game, weekly overview tile; Unity: case-insensitive)
#   SubBucketSuggestedLevelRange, MapDescription   Localization.Get(x) (RDBGameMap)
import sys, os, re, json, struct, glob
import xml.etree.ElementTree as ET

DATA = sys.argv[1]
UC = sys.argv[2]
SRV = sys.argv[3] if len(sys.argv) > 3 else os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

# ---------------------------------------------------------------- client text
LOC = {}
for raw in open(os.path.join(DATA, 'StreamingAssets', 'Localization', 'en', 'Dashboard_en.txt'), encoding='utf-8-sig'):
    line = raw.strip()
    if not line or line.startswith('//') or '=' not in line: continue
    k, v = line.split('=', 1)
    LOC[k.strip()] = v.strip()

# ---------------------------------------------------------------- client assets (sprite / texture names)
def asset_names():
    import UnityPy
    env = UnityPy.load(os.path.join(DATA, 'resources.assets'))
    textures, atlases = [], []
    for o in env.objects:
        if o.type.name == 'Texture2D':
            textures.append(o.read().m_Name)
        elif o.type.name == 'MonoBehaviour':
            raw = o.get_raw_data(); strs = []; i = 28
            while i + 4 <= len(raw):
                L = struct.unpack_from('<i', raw, i)[0]
                if 2 <= L <= 4000 and i + 4 + L <= len(raw):
                    try:
                        s = raw[i + 4:i + 4 + L].decode('utf-8')
                        if all(ch.isprintable() for ch in s) and re.search(r'[A-Za-z]', s):
                            strs.append(s); i = (i + 4 + L + 3) & ~3; continue
                    except UnicodeDecodeError: pass
                i += 4
            if len(strs) >= 40: atlases.append(strs)
    return textures, atlases
TEXTURES, ATLASES = asset_names()
MAP_ATLAS = next(a for a in ATLASES if sum(s.endswith('_camp_sm') for s in a) > 50)
ICON_ATLAS = max((a for a in ATLASES if 'barbarians_icon' in a and 'boss_border' in a), key=len)
SPRITES = set(MAP_ATLAS) | set(ICON_ATLAS)
MED = {t.lower() for t in TEXTURES if t.lower().endswith('_camp_med')}

# ---------------------------------------------------------------- DataMap: pawn -> mob GUID shown with an icon
dm = ET.parse(os.path.join(DATA, 'Resources', 'DataMap.xml')).getroot()
cdb = ET.parse(os.path.join(DATA, 'Resources', 'CardDatabase.xml')).getroot()
cards = {c.findtext('GUID'): c for c in cdb.iter('RDBCard')}
waves = [(w.findtext('CardGUID'), [m.findtext('MobGUID') for m in w.iter('MobRef')]) for w in dm.iter('RDBWave')]
PAWN = {}   # pawn key (lower) -> dict(guid, boss, icon, name, hp)
def pawn_key(name):   # "RAIPawnOgre.MenuName" / "Pawn_ASN_Giant.Pawn_ASN_Giant.MenuName" -> spawn-string form
    n = name[:-len('.MenuName')] if name.endswith('.MenuName') else name
    return ('spitfiregame.' + n if '.' not in n else n).lower()
for b in dm.iter('RDBBoss'):
    c = cards.get(b.findtext('CardGUID'))
    if not b.findtext('Name') or c is None: continue
    PAWN[pawn_key(b.findtext('Name'))] = dict(guid=int(b.findtext('GUID')), boss=True, icon='Ico_' + c.findtext('CardPrefab'),
                                              name=c.findtext('CardName') or b.findtext('ToolName'), hp=int(b.findtext('HP') or 0))
for m in dm.iter('RDBMob'):
    g = m.findtext('GUID')
    cg = next((w[0] for w in waves if w[0] not in (None, '0') and g in w[1]), None)   # RDBDataMap: DisplayWave
    c = cards.get(cg)
    if c is None: continue
    PAWN.setdefault(pawn_key(m.findtext('Name')), dict(guid=int(g), boss=False, icon='Ico_' + c.findtext('CardPrefab'),
                                                       name=m.findtext('ToolName') or c.findtext('CardName'), hp=int(m.findtext('HP') or 0)))
# The pirate boss pawn of the wave scripts is the DataMap's RAIPawnOrcPirateBoss "Scurvy Rum Rudder" (GUESS by name).
PAWN['scurvy_boss.pawn_scurvy'] = PAWN['spitfiregame.raipawnorcpirateboss']
PAWN = {k: v for k, v in PAWN.items() if v['icon'] in SPRITES}   # no icon in the atlas -> the client shows a blank tile

# Minion factions (special condition icons). Sub-factions by the pawn's own name; Order vs Unchained by the OMD
# bestiary (DataMap card names "Minion_Ord_*" / "Minion_Unc_*" where they exist): GUESS for the rest.
MERC = ('prideassassin.', 'chaotickobold.')
def faction(p):
    q = p.split('.')[-1].lower()
    if p.startswith(MERC): return 'Bots'
    if q.startswith('pawn_asn_'): return 'Chinese'
    if 'firefiend' in q: return 'FireFiends'
    if 'pirate' in q or 'scurvy' in q: return 'Pirate'
    if 'ice' in q and q != 'raipawnkoboldice' and ('soldier' in q or 'crossbowman' in q or 'grizzly' in q or 'satyr' in q or 'giant' in q):
        return 'Barbarian'
    if q.endswith('ice') or 'icesatyr' in q or 'kamikazeice' in q or 'tntice' in q or 'frost' in q or 'elementalice' in q or 'yeti' in q:
        return 'NorthernClan'
    order = ('soldier', 'crossbowman', 'ordermage', 'satyr', 'dwarf', 'elementalearth', 'giant', 'lionhunter', 'gnome',
             'cyclops', 'grizzly', 'plaguedoctor', 'healerboss', 'slipperyskin', 'rezzingboss', 'supplycart')
    return 'Order' if any(o in q for o in order) else 'Unchained'

def wave_pawns(cls):
    path = os.path.join(UC, cls + '.uc')
    if not os.path.exists(path): return []
    out = []
    for m in re.finditer(r'WaveItems\[\d+\]=\(SpawnType=([^,]*),SpawnString="([^"]*)",SpawnCount=(\d+)', open(path).read()):
        st, ss, n = m.groups()
        key = ss if ss else st.replace("Class'SpitfireGame.dec.", 'SpitfireGame.').rstrip("'")
        if key and key != 'none': out.append((key.lower(), int(n)))
    return out

# ---------------------------------------------------------------- onslaught simulation (SetupWaves)
def N130(a, b): return a and b
def N152(a, b): return a <= b
def N153(a, b): return a >= b
def N155(a, b): return a != b
def N158(a, b): return a | b
def setup_body(path):
    src = open(path).read()
    m = re.search(r'function SetupWaves\(\)\s*\{', src); i = m.end(); d = 1; j = i
    while d:
        d += {'{': 1, '}': -1}.get(src[j], 0); j += 1
    return src[i:j - 1]
def tokenize(body):
    toks = []; i = 0; n = len(body)
    while i < n:
        c = body[i]
        if c.isspace(): i += 1; continue
        if body.startswith('//', i):
            k = body.find('\n', i); i = n if k < 0 else k; continue
        if c in '{}': toks.append(c); i += 1; continue
        if re.match(r'if\s*\(', body[i:]):
            k = body.index('(', i); d = 0; j = k
            while True:
                d += {'(': 1, ')': -1}.get(body[j], 0)
                if d == 0: break
                j += 1
            toks.append(('if', body[k + 1:j])); i = j + 1; continue
        if re.match(r'else\b', body[i:]): toks.append('else'); i += 4; continue
        j = body.index(';', i); toks.append(('stmt', body[i:j].strip())); i = j + 1
    return toks
class Sim:
    def __init__(s, toks, env): s.t = toks; s.p = 0; s.env = env; s.waves = []; s.cur = s.empty()
    @staticmethod
    def empty(): return dict(classes=[], bots=0, rifts=[])
    def ev(s, c):
        return eval(re.sub(r'__NFUN_(\d+)__', r'N\1', c), {'N130': N130, 'N152': N152, 'N153': N153, 'N155': N155, 'N158': N158, **s.env})
    def block(s, run):
        if s.t[s.p] == '{':
            s.p += 1
            while s.t[s.p] != '}': s.stmt(run)
            s.p += 1
        else: s.stmt(run)
    def stmt(s, run):
        tk = s.t[s.p]
        if isinstance(tk, tuple) and tk[0] == 'if':
            s.p += 1; c = s.ev(tk[1]) if run else False
            s.block(run and c)
            if s.p < len(s.t) and s.t[s.p] == 'else': s.p += 1; s.block(run and not c)
            return
        if tk == '{': s.block(run); return
        s.p += 1
        if not run or not isinstance(tk, tuple): return
        st = tk[1]
        if st.startswith('macroEntry = emptyEntry'): s.cur = s.empty(); s.pen = None
        elif st.startswith('macroEntry.waveClasses.AddItem'):
            m = re.search(r"Class'SpitfireGame\.dec\.(\w+)'", st)
            if m: s.cur['classes'].append(m.group(1))
        elif st.startswith('macroEntry.numRandomBots'): s.cur['bots'] = int(st.split('=')[1])
        elif st.startswith('macroDSE.PenaltyWave'):
            m = re.search(r"Class'SpitfireGame\.dec\.(\w+)'", st); s.pen = m.group(1) if m else None
        elif st.startswith('macroEntry.DynamicSpawnEntries.AddItem'): s.cur['rifts'].append(getattr(s, 'pen', None))
        elif st.startswith('macroEntry.DynamicSpawnEntries.Length'): s.cur['rifts'] = []
        elif st.startswith('Waves.AddItem'):
            s.waves.append(dict(classes=list(s.cur['classes']), bots=s.cur['bots'], rifts=list(s.cur['rifts'])))
    def run(s):
        while s.p < len(s.t): s.stmt(True)
        return s.waves
TOKS = {}
def simulate(onslaught, level=0, h2h=0, players=4, endless=False, weekly=''):
    if onslaught not in TOKS: TOKS[onslaught] = tokenize(setup_body(os.path.join(UC, 'ROnslaught' + onslaught + '.uc')))
    env = {'GetSuggestedLevel': lambda: level, 'GetHeadToHeadLevel': lambda: h2h, 'GetNumberPlayers': lambda: players,
           'CheckDifficultyMask': lambda m: endless and (m & 32) != 0, 'CheckWeeklyChallenge': lambda c: c == weekly,
           'RandVal': 0, 'hatehatehate': None, 'randWaves': [], 'spawnerIndexOverride': 0}
    return Sim(TOKS[onslaught], env).run()

ONSLAUGHT = {   # umap -> the onslaught its level loads (ROnslaught<x>01: the live block set, as in ConfigData's wave counts)
    'PvE_TrainingGrounds': 'TrainingGrounds01', 'PvE_Sewers': 'Sewers01', 'PvE_AcademyLibrary': 'AcademyLibrary01',
    'PvE_Avalanche': 'Avalanche01', 'PvE_BanquetHall': 'Banquet01', 'PvE_ASN_CastleGates': 'CastlesGates01',
    'PvE_2Lane': '2Lane01', 'PvE_AcademyCanals': 'AcademyCanals01', 'PvE_CrogonKeep': 'CrogonKeep01',
    'PvE_SUR_Pirates': 'SUR_Pirates01', 'PvE_Surrounded': 'Surround01', 'PvE_SUR_NorthernClans': 'NorthernClans01',
    'PvE_FrostBite': 'Frostbite01', 'PvE_Corridors': 'Corridors01', 'PvE_Highlands': 'HL01',
    'PvE_AcademyDungeon': 'AcademyDungeon01', 'PvE_ASN_NightMarket': 'MidnightMarket01', 'PvE_Orcatraz': 'Orcatraz01a',
    'PvE_OrcVil_Temple': 'OrcTemple01', 'PvE_RestrictedSection': 'Restricted01', 'PvE_AcademyTemple': 'AcademyTemple01',
    'PvE_SharkIsle': 'SharkIsle01', 'PvE_SUR_JungleTribe': 'Jungle01', 'PvE_Flushed': 'Flushed01',
    'PvE_Mausoleum': 'Mausoleum01', 'PvE_Baths': 'Baths01', 'PvE_Towering': 'Towering01', 'PvE_TheWall': 'TheWall01',
    'PvE_ThroneRoom': 'ThroneRoom01', 'PvE_Gap': 'Gap01', 'PvE_OneWay': 'UF01', 'PvE_ASN_WaterGarden': 'WaterGarden01',
}

# Map art: atlas sprite customgame_map_<x>_0N_camp_sm + texture MapImages/customgame_map_<x>_0N_camp_med.
# Names match the umaps (besieged = Eventide Ramparts "overrun its ramparts"; rifttemple4door = Temple Graveyard, the
# Riftmaker's Temple cemetery with "four breaches" [MapDescriptions.pve_mausoleum / SAB_Mausoleum_Lvl40]: GUESS).
# Archmage Library / Riftmaker's Temple only have a _camp_med texture (weekly challenge / prologue art), no tile sprite.
ART = {
    'PvE_TrainingGrounds': 'traininggrounds', 'PvE_Sewers': 'sewers', 'PvE_AcademyLibrary': 'academylibrary',
    'PvE_Avalanche': 'avalanche', 'PvE_BanquetHall': 'banquethall', 'PvE_ASN_CastleGates': 'castlegates',
    'PvE_2Lane': 'twolane', 'PvE_AcademyCanals': 'academycanals', 'PvE_CrogonKeep': 'crogons_keep',
    'PvE_SUR_Pirates': 'pirates', 'PvE_Surrounded': 'surrounded', 'PvE_SUR_NorthernClans': 'besieged',
    'PvE_FrostBite': 'frostbite', 'PvE_Corridors': 'corridors', 'PvE_Highlands': 'highlands',
    'PvE_AcademyDungeon': 'academydungeon', 'PvE_ASN_NightMarket': 'midnightmarket', 'PvE_Orcatraz': 'orcatraz',
    'PvE_OrcVil_Temple': 'orc_temple', 'PvE_RestrictedSection': 'restrictedsection', 'PvE_AcademyTemple': 'academytemple',
    'PvE_SharkIsle': 'shark_island', 'PvE_SUR_JungleTribe': 'jungle', 'PvE_Flushed': 'flushed',
    'PvE_Mausoleum': 'rifttemple4door', 'PvE_Baths': 'baths', 'PvE_Towering': 'towering', 'PvE_TheWall': 'thewall',
    'PvE_ThroneRoom': 'throneroom', 'PvE_Gap': 'gap', 'PvE_OneWay': 'oneway', 'PvE_ASN_WaterGarden': 'watergarden',
}

# ---------------------------------------------------------------- the server's map tables (ConfigData.cs)
cfg = open(os.path.join(SRV, 'ConfigData.cs'), encoding='utf-8-sig').read()
def section(name):
    i = cfg.index(name); j = cfg.index('};', i); return cfg[i:j]
MAPTABLE = [(m.group(1).replace('.umap', ''), m.group(2), [int(x) for x in re.findall(r'\d+', m.group(3) or '')])
            for m in re.finditer(r'\("([^"]+\.umap)",\s*"([^"]+)",\s*\d+,\s*\d+,\s*new(?:\[\]\s*(\{[^}]*\})|\s*int\[0\])', section('MapTable ='))]
UMAP = {n: u for u, n, _ in MAPTABLE}
SURV = {(m.group(1), int(m.group(2))): (int(m.group(3)), int(m.group(4)))
        for m in re.finditer(r'\[\("([^"]+)", (\d)\)\] = \((\d+), (\d+), \d+\)', section('SurvivalStats = new()'))}
ENDLESS = [(m.group(1), int(m.group(2)), m.group(3), int(m.group(4)))
           for m in re.finditer(r'\("([^"]+)", (\d), "([^"]+)", (\d+)\)', section('EndlessTable ='))]
SABOTAGE = [(m.group(1), [int(x) for x in m.group(2).split(',')])
            for m in re.finditer(r'\("([^"]+)", new\[\] \{ ([\d, ]+) \}\)', section('SabotageTable ='))]
CHALLENGE = [(m.group(1), m.group(2), m.group(3), m.group(4), int(m.group(5)))
             for m in re.finditer(r'\((\d+), "([^"]+)", "([^"]+)", "(\w+)", (\d+),', section('ChallengeTable ='))]
assert len(MAPTABLE) == 32 and len(SURV) == 55 and ENDLESS and SABOTAGE and len(CHALLENGE) == 23, (len(MAPTABLE), len(SURV))

# ---------------------------------------------------------------- live map record keys (Dashboard_en.txt)
RANGES = {1: ['1-3', '4-6', '7-10'], 2: ['11-16', '17-20', '21-25'], 3: ['26-32', '33-39', '40-45'], 4: ['46-55', '56-65', '66-75']}
def sub_range(level):
    for b, rs in RANGES.items():
        for r in rs:
            lo, hi = map(int, r.split('-'))
            if lo <= level <= hi: return r
# Live Survival record per (map, bucket): its MapNames.<key> is the map and its MapSubBucketSuggestedLevelRange.<key> is
# the sub-range that holds the battleground's enemy level (every one of the 55 checks below).
SURV_KEY = {
    ('The Baths', 1): 'PvE_Baths_Lvl1', ('Eventide Ramparts', 1): 'PvE_NorthClan_B1', ('Banquet Hall', 1): 'PvE_Banquet_Lvl4',
    ('Cliffside Clash', 1): 'PvE_2Lane_Lvl1', ('Throne Room', 1): 'PvE_ThroneRoom_Lvl2', ('Water Garden', 1): 'PvE_WaterGarden_Lvl7',
    ('Unchained Fortress', 1): 'PvE_UF_Lvl2', ('Highlands', 1): 'PvE_Highlands_Lvl4', ('Training Grounds', 1): 'PvE_TrainingGrounds_Lvl6',
    ('Eventide Ramparts', 2): 'PvE_NorthClan_B2', ('Temple Graveyard', 2): 'PvE_Mausoleum_Lvl13', ('Banquet Hall', 2): 'PvE_Banquet_Lvl28',
    ('Gates of Thuricvod', 2): 'PvE_Corridors_Lvl15', ('The Wall', 2): 'PvE_TheWall_Lvl8', ('Midnight Market', 2): 'PvE_MidnightMarket_Lvl17',
    ('Training Grounds', 2): 'PvE_TrainingGrounds_Lvl32', ('Thuricvod Village', 2): 'PvE_Gap_Lvl19', ('Throne Room', 2): 'PvE_ThroneRoom_Lvl22',
    ('Crogon Keep', 2): 'PvE_CrogonKeep_Lvl26', ('Shark Island', 2): 'PvE_SharkIsle_Lvl16', ('Stables at Eventide', 2): 'PvE_Jungle_Lvl24',
    ('Highlands', 2): 'PvE_Highlands_Lvl10', ('Restricted Section', 2): 'PvE_RestrictedSection_Lvl25',
    ('Cliffside Clash', 3): 'PvE_2Lane_Lvl6', ('The Falling Folly', 3): 'PvE_Towering_Lvl27', ('Frostbite', 3): 'PvE_Frostbite_Lvl12',
    ('Orcatraz', 3): 'PvE_Orcatraz_Lvl30', ('Unchained Fortress', 3): 'PvE_UF_Lvl42', ('Water Garden', 3): 'PvE_WaterGarden_Lvl33',
    ('Training Grounds', 3): 'PvE_TrainingGrounds_Lvl58', ('Storm Drain', 3): 'PvE_Flushed_Lvl36', ('Stables at Eventide', 3): 'PvE_Jungle_Lvl37',
    ('The Wall', 3): 'PvE_TheWall_Lvl24', ('Avalanche', 3): 'PvE_Avalanche_Lvl20', ('Castle Gates', 3): 'PvE_ASN_CastleGates_Lvl41',
    ('Docks at Eventide', 3): 'PvE_SUR_Pirates_Lvl42', ('Crogon Keep', 3): 'PvE_CrogonKeep_Lvl36', ('Orcri-La', 3): 'PvE_OrcTemple_Lvl44',
    ('Shark Island', 3): 'PvE_SharkIsle_Lvl20',
    ('The Baths', 4): 'PvE_Baths_Lvl30', ('Maximum Security', 4): 'PvE_AcademyDungeon_Lvl48', ('Throne Room', 4): 'PvE_ThroneRoom_B4',
    ('Restricted Section', 4): 'PvE_RestrictedSection_Lvl52', ('Midnight Market', 4): 'PvE_MidnightMarket_Lvl53', ('Banquet Hall', 4): 'PvE_Banquet_B4',
    ('Confluence', 4): 'PvE_AcademyCanals_Lvl57', ('Frostbite', 4): 'PvE_Frostbite_Lvl18', ('Gates of Thuricvod', 4): 'PvE_Corridors_Lvl62',
    ('Temple Graveyard', 4): 'PvE_Mausoleum_Lvl63', ('Highlands', 4): 'PvE_Highlands_Lvl52', ('Avalanche', 4): 'PvE_Avalanche_Lvl100',
    ('Castle Gates', 4): 'PvE_ASN_CastleGates_Lvl67', ('Academy Sewers', 4): 'PvE_Sewers_Lvl68', ('Crogon Keep', 4): 'PvE_CrogonKeep_Lvl100',
    ('Eventide Fortress', 4): 'PvE_Surrounded_Lvl100',
}
ENDLESS_KEY = {'The Baths': 'PvE_Baths_Endless', 'Throne Room': 'PvE_ThroneRoom_Endless', 'Castle Gates': 'PvE_CastleGates_Endless',
               'Crogon Keep': 'PvE_CrogonKeep_Endless', 'The Wall': 'PvE_TheWall_Endless'}
SAB_NAME = {'The Falling Folly': 'Towering', 'Restricted Section': 'RestrictedSection', 'Banquet Hall': 'BanquetHall',
            'Throne Room': 'ThroneRoom', 'Orcri-La': 'OrcTemple', 'The Baths': 'Baths', 'Academy Sewers': 'AcademySewers',
            'Stables at Eventide': 'Jungle', 'Temple Graveyard': 'Mausoleum', 'Midnight Market': 'MidnightMarket',
            'Castle Gates': 'CastleGates', 'Training Grounds': 'TrainingGrounds', 'Eventide Ramparts': 'EventideRamparts',
            'Thuricvod Village': 'TheGap', 'The Wall': 'TheWall', 'Gates of Thuricvod': 'Corridors', 'Maximum Security': 'AcademyDungeon'}
SAB_RANGE = {1: '1-10', 2: '11-25', 3: '26-45', 4: '46-100'}
def norm(s): return re.sub(r'[^a-z0-9]', '', s.lower())
WC_KEY = {}
for k, v in LOC.items():
    if k.startswith('MapNames.WC_') and k[len('MapNames.'):] + '' and ('MapDescriptions.' + k[9:]) in LOC:
        WC_KEY.setdefault(norm(v), k[len('MapNames.'):])

def rng(key): return LOC.get('MapSubBucketSuggestedLevelRange.' + key)
def has_desc(key): return ('MapDescriptions.' + key) in LOC and 'DEACTIVATED' not in LOC['MapDescriptions.' + key]

# ---------------------------------------------------------------- per-entry display data
# "Notable Enemies" (live evidence: Eventide Ramparts Apprentice, 1.6-era let's-play frame, shows exactly 2 icons:
# Gnoll Hunter (blue frame) then Bulgod the Armored Ogre (red boss frame), although its waves also send Light / Medium /
# Heavy Orcs, Crossbow Orcs, Ogres and Kobold Runners). Rule reproducing it: the map's bosses plus its special minions,
# i.e. everything except each faction's line troops (light / medium / heavy infantry, plain archers, the ogre-class brute,
# runners), in order of first appearance (Gnoll Hunter wave 1, Bulgod wave 8). One row only: the details panel's
# MinionDisplayGrid is a UIGrid with maxPerLine 7 (cell 56x54) and the Special Conditions block starts one row below it
# (level8: MinionRoot y -80, SpecialConditionsRoot y -184), so at most 7; when more qualify, bosses are kept first.
# A map with no boss and no special minion shows its toughest line enemy, so the panel is never empty (GUESS).
NOTABLE_MAX = 7
CORE = {   # line troops (pawn keys, lower case): never "notable" on their own
    # Unchained
    'spitfiregame.raipawnorclight', 'spitfiregame.raipawnorcmedium', 'spitfiregame.raipawnorcheavy',
    'spitfiregame.raipawnorcarcher', 'spitfiregame.raipawnogre', 'spitfiregame.raipawnkoboldrunner',
    'spitfiregame.raipawnkoboldpup', 'spitfiregame.raipawnkoboldpup_inf',
    # Frost Clan skins
    'spitfiregame.raipawnorclightice', 'spitfiregame.raipawnorcmediumice', 'spitfiregame.raipawnorcheavyice',
    'spitfiregame.raipawnorcarcherice', 'spitfiregame.raipawnogrefrost', 'spitfiregame.raipawnkoboldice',
    # Pirate skins
    'spitfiregame.raipawnorcpiratelight', 'spitfiregame.raipawnorcpiratemedium', 'spitfiregame.raipawnorcpirateheavy',
    'spitfiregame.raipawnogrepirate',
    # Fire fiend skins
    'spitfiregame.raipawnfirefiendlight', 'spitfiregame.raipawnfirefiendmedium', 'spitfiregame.raipawnfirefiendheavy',
    'spitfiregame.raipawnogrefire', 'spitfiregame.raipawnfirefiendrunner',
    # Order
    'spitfiregame.raipawnsoldierlight', 'spitfiregame.raipawnsoldiermedium', 'spitfiregame.raipawnsoldierheavy',
    'spitfiregame.raipawncrossbowman', 'spitfiregame.raipawngrizzly', 'spitfiregame.raipawnsatyrrunner',
    'spitfiregame.raipawnsatyrrunner_inf',
    # Northmun skins
    'spitfiregame.raipawnsoldierlightice', 'spitfiregame.raipawnsoldiermediumice', 'spitfiregame.raipawnsoldierheavyice',
    'spitfiregame.raipawncrossbowmanice', 'spitfiregame.raipawngrizzlyice',
    # Wu Xing
    'pawn_asn_soldier_lt.pawn_asn_soldier_lt', 'pawn_asn_soldier_med.pawn_asn_soldier_med',
    'pawn_asn_soldier_hvy.pawn_asn_soldier_hvy', 'pawn_asn_archer.pawn_asn_archer', 'pawn_asn_bear.pawn_asn_bear',
}
def notable(first, order):
    """first: pawn -> (wave index, discovery index) of its first appearance; order: pawns in discovery order."""
    guid = lambda p: PAWN[p]['guid']
    bosses = [p for p in order if PAWN[p]['boss']]
    special = [p for p in order if not PAWN[p]['boss'] and p not in CORE]
    keep = []
    for p in bosses + special:   # bosses have priority for the 7 slots
        if guid(p) not in [guid(q) for q in keep] and len(keep) < NOTABLE_MAX: keep.append(p)
    if not keep:
        core = sorted([p for p in order if p in CORE], key=lambda p: (-PAWN[p]['hp'], first[p]))
        keep = core[:1]
    return [guid(p) for p in sorted(keep, key=lambda p: first[p])]

def display(onslaught, n_waves, **kw):
    first = {}; order = []; bots = False; rifts = False; counts = {}
    runs = [simulate(onslaught, players=p, **kw) for p in (1, 4)]
    for wl in runs:
        for wi, w in enumerate(wl[:n_waves]):
            bots |= w['bots'] > 0
            rifts |= bool(w['rifts'])
            for cls in w['classes'] + [r for r in w['rifts'] if r]:
                for pk, n in wave_pawns(cls):
                    if pk.startswith(MERC): bots = True; continue
                    f = faction(pk); counts[f] = counts.get(f, 0) + n
                    if pk in PAWN:
                        if pk not in first: order.append(pk)
                        first[pk] = min(first.get(pk, (wi, len(order))), (wi, order.index(pk)))
    flags = set()
    if bots: flags.add('Bots')
    if rifts: flags.add('Rifts')
    sub = {f for f in counts if f in ('NorthernClan', 'Barbarian', 'FireFiends', 'Pirate', 'Chinese')}
    flags |= sub
    base = {f: c for f, c in counts.items() if f in ('Order', 'Unchained')}
    if base: flags.add(max(base, key=base.get))
    return notable(first, order), sorted(flags)

entries = []   # (key, splash, descKey, rangeKeyOrText, mobs, flags, chinese, notes)
def splash(umap, variant): return f"customgame_map_{ART[umap]}_{variant:02d}" if umap in ART else ''
for name, b in sorted(SURV, key=lambda k: (k[1], SURV[k][0])):
    umap = UMAP[name]; level, nw = SURV[(name, b)]
    key = SURV_KEY[(name, b)]
    assert rng(key) == f'Level Range ({sub_range(level)})', (name, b, key, rng(key), level)
    assert LOC['MapNames.' + key].replace('Water Gardens', 'Water Garden').replace('Stables of', 'Stables at') == name, (key, name)
    survb = [x for (u, n, s) in MAPTABLE if n == name for x in s]
    mobs, flags = display(ONSLAUGHT[umap], nw, level=level)
    entries.append((f'Survival|{umap}|{b}', splash(umap, survb.index(b) + 1), 'MapDescriptions.' + key,
                    'MapSubBucketSuggestedLevelRange.' + key, mobs, flags, umap.startswith('PvE_ASN_')))
for name, b, r, lvl in ENDLESS:
    umap = UMAP[name]; key = ENDLESS_KEY[name]
    assert rng(key) == f'Level Range ({r})', (key, rng(key))
    mobs, flags = display(ONSLAUGHT[umap], 25, level=lvl, endless=True)
    entries.append((f'Rift|{umap}|{b}', splash(umap, 1), 'MapDescriptions.' + key, 'MapSubBucketSuggestedLevelRange.' + key,
                    mobs, flags, umap.startswith('PvE_ASN_')))
for name, bs in SABOTAGE:
    umap = UMAP[name]; sab = SAB_NAME[name]
    keys = sorted(k[len('MapNames.'):] for k in LOC if k.startswith(f'MapNames.SAB_{sab}_Lvl') and has_desc(k[len('MapNames.'):]))
    for b in bs:
        exact = [k for k in keys if rng(k) and rng(k).endswith(f'({SAB_RANGE[b]})')]
        desc = ('MapDescriptions.' + (exact or keys)[0]) if (exact or keys) else ''
        lr = ('MapSubBucketSuggestedLevelRange.' + exact[0]) if exact else f'Level Range ({SAB_RANGE[b]})'
        h2h = {1: 5, 2: 18, 3: 35, 4: 60}[b]
        mobs, flags = display(ONSLAUGHT[umap], 6 if b <= 2 else 8, h2h=h2h)
        entries.append((f'Sabotage|{umap}|{b}', splash(umap, 1), desc, lr, mobs, flags, umap.startswith('PvE_ASN_')))
for cid, title, name, code, nw in CHALLENGE:
    umap = UMAP[name]
    wc = WC_KEY.get(norm(title))
    mobs, flags = display(ONSLAUGHT[umap], nw, level=30, weekly=code)
    entries.append((f'Challenge|{code}|{cid}', splash(umap, 1), '', ('MapSubBucketSuggestedLevelRange.' + wc) if wc and rng(wc) else '',
                    mobs, flags, umap.startswith('PvE_ASN_')))

# ---------------------------------------------------------------- checks + outputs
for e in entries:
    if e[1]:
        assert e[1].lower() + '_camp_med' in MED, e
    assert not e[2] or e[2] in LOC, e
    assert e[3] and (e[3] in LOC or e[3].startswith('Level Range')), e

def cs(s): return '"' + s.replace('\\', '\\\\').replace('"', '\\"') + '"'
out = []
w = out.append
w('// <auto-generated> by tools/maps/gen_map_display.py from the game\'s own files (Dashboard_en.txt map records, DataMap.xml,')
w('// CardDatabase.xml, resources.assets sprite/texture names, ROnslaught*/RWave* wave scripts). Regenerate instead of editing.')
w('using System.Collections.Generic;')
w('namespace OmduServer;')
w('public static partial class ConfigData')
w('{')
w('    // key "Survival|<umap>|<bucket>", "Rift|<umap>|<bucket>", "Sabotage|<umap>|<bucket>", "Challenge|<code>|<id>" ->')
w('    // SplashImage, MapDescription (loc key, "" = keep), SubBucketSuggestedLevelRange (loc key or text), Mobs, flags, Chinese style.')
w('    private static Dictionary<string, MapDisplay> _mapDisplayTable;')
w('    public static Dictionary<string, MapDisplay> MapDisplayTable => _mapDisplayTable ??= new()')
w('    {')
for key, spl, desc, lr, mobs, flags, chinese in entries:
    names = ', '.join(next(v['name'] for v in PAWN.values() if v['guid'] == g) for g in mobs)
    w(f'        [{cs(key)}] = new({cs(spl)}, {cs(desc)}, {cs(lr)}, new ulong[] {{ {", ".join(map(str, mobs))} }},')
    w(f'            MapCondition.{" | MapCondition.".join(flags) if flags else "None"}, {"true" if chinese else "false"}),   // {names}')
w('    };')
w('}')
open(os.path.join(SRV, 'ConfigData.MapDisplay.gen.cs'), 'w', encoding='utf-8').write('\n'.join(out) + '\n')

assets = os.path.join(SRV, 'data', 'client-assets'); os.makedirs(assets, exist_ok=True)
with open(os.path.join(assets, 'map-display-assets.txt'), 'w', encoding='utf-8') as f:
    f.write('# Names the menu client has (SpitfireDashboard_Data/resources.assets, StreamingAssets/Localization/en), for the\n')
    f.write('# map display test. Generated by tools/maps/gen_map_display.py. "sprite" = NGUI atlas sprite (exact case),\n')
    f.write('# "texture" = Resources texture (case-insensitive), "loc" = Dashboard_en.txt key, "mob" = GameMap.Mobs GUID with an icon.\n')
    for s in sorted(set(MAP_ATLAS)): f.write(f'sprite {s}\n')
    for s in sorted({x for x in ICON_ATLAS if x.startswith('Ico_') and x in {v["icon"] for v in PAWN.values()}}): f.write(f'sprite {s}\n')
    for s in sorted(MED): f.write(f'texture MapImages/{s}\n')
    for s in sorted({t.lower() for t in TEXTURES if t.lower().startswith('minimap_')}): f.write(f'texture MiniMaps/{s}\n')
    for k in sorted({e[2] for e in entries if e[2]} | {e[3] for e in entries if e[3] in LOC}): f.write(f'loc {k}\n')
    for g, icon in sorted({(v['guid'], v['icon']) for v in PAWN.values()}): f.write(f'mob {g} {icon}\n')
print(len(entries), 'entries;', sum(1 for e in entries if not e[4]), 'without mobs')
