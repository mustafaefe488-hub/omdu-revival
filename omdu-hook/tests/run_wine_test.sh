#!/bin/sh
# Loads build/X3DAudio1_7.dll into a stand-in exe under wine with a host launch command line and a mock server.
set -e
cd "$(dirname "$0")/.."
G=/mnt/user-data/uploads/SteamLibrary--steamapps--common--OrcsMustDieUnchained
T=$(mktemp -d)
mkdir -p $T/Binaries/Win64 $T/SpitfireGame/Config
cp $G/SpitfireGame/Config/DefaultCharacterData.ini $G/SpitfireGame/Config/DefaultGame.ini $T/SpitfireGame/Config/
chmod u+w $T/SpitfireGame/Config/*
x86_64-w64-mingw32-g++ -O1 -o $T/Binaries/Win64/SpitfireGame.exe tests/test_host.cpp build/X3DAudio1_7.dll -static
cp build/X3DAudio1_7.dll $T/Binaries/Win64/
python3 -I tests/mock_server.py 18081 > $T/server.log 2>&1 &
SP=$!
sleep 1
export WINEDEBUG=-all WINEPREFIX=$T/prefix TEST_HOLD_MS=${TEST_HOLD_MS:-5000}
(cd $T/Binaries/Win64 && /usr/lib/wine/wine64 SpitfireGame.exe '127.0.0.1:7777?PlayerGUID=123456789' -seekfreeloadingpcconsole -writepid -PatchIsGo -Language=INT \
   -omdumatch=0123456789abcdef0123456789abcdef -omdumap=PvE_Sewers.umap -omdumode=1 -omduplayers=2 \
   -omduresults=http://127.0.0.1:18081/match -omduhost --net_mode=ListenServer -log) || true
kill $SP
echo "== server"; cat $T/server.log
echo "== omdu_hook.log"; cat $T/Binaries/Win64/omdu_hook.log
echo "== DefaultCharacterData.ini (tail)"; iconv -f utf-16 -t utf-8 $T/SpitfireGame/Config/DefaultCharacterData.ini | tail -22
echo "== DefaultGame.ini [RGameReplicationInfo]"; grep -A14 "RGameReplicationInfo\]" $T/SpitfireGame/Config/DefaultGame.ini; grep -B2 -A3 "DebugBotPlayerIDs" $T/SpitfireGame/Config/DefaultGame.ini
echo "== bytes"; od -A x -t x1 -N 4 $T/SpitfireGame/Config/DefaultCharacterData.ini; ls $T/SpitfireGame/Config/
echo "tmp: $T"
