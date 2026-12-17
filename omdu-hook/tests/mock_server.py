# Mock of the OmduServer /match endpoints for tests/run_wine_test.sh.
import http.server, json, sys
CFG = {"matchId": "0123456789abcdef0123456789abcdef", "lobbyId": 7, "gameType": "PVESurvival", "mapId": 1,
       "umap": "PvE_Sewers.umap", "gameModeId": 1, "suggestedLevel": 12,
       "players": [
           {"joinKey": 123456789, "name": "Host", "team": 1, "isBot": False, "hero": 1,
            "characterData": [["PawnTemplateName", "PawnWeapon_Warmage.Pawn_Warmage"], ["PlayerName", "Host"], ["Team", "1"],
                              ["EquippableInventory", "(ItemTemplateName=\"SpitfireGame.RItemTrapBarricade\", Strength=2)"],
                              ["PassiveUpgrades", ""]]},
           {"joinKey": 987654321, "name": "Friend ç", "team": 1, "isBot": False, "hero": 2,
            "characterData": [["PawnTemplateName", "PawnWeapon_Hogarth.Pawn_Hogarth"], ["PlayerName", "Friend"]]},
           {"joinKey": 555555555, "name": "Bot", "team": 2, "isBot": True, "hero": 3, "characterData": [["PlayerName", "Bot"]]}]}
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        ok = self.path.startswith("/match/config") or self.path.startswith("/match/alive")
        body = json.dumps(CFG if ok else {"error": "x"}).encode()
        self.send_response(200 if ok else 404); self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
        print("GET", self.path, flush=True)
    def do_POST(self):
        n = int(self.headers.get("Content-Length", 0)); data = self.rfile.read(n)
        print("POST", self.path, data.decode(), flush=True)
        self.send_response(200); self.send_header("Content-Length", "2"); self.end_headers(); self.wfile.write(b"{}")
http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
