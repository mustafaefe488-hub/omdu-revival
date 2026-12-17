# OMDU Revival

**Orcs Must Die! Unchained'i resmi sunucular kapandıktan sonra (Nisan 2019) orijinal haliyle yeniden oynanabilir yapan bir fan projesi.**
Oyunun kendi istemcisi, kendi menüsü ve son yamadaki ilerleme sistemi, sıfırdan yazılmış bir sunucu emülatörüyle çalışır.

*A fan project that makes Orcs Must Die! Unchained playable again after the official servers shut down in April 2019:
the original client and menu, with live-patch progression, running against a server emulator written from scratch.*

> Bu repo oyunun hiçbir dosyasını içermez. Oyunu Steam'den (ücretsiz, app 427270) kendin kurman gerekir.
> Robot Entertainment ile bir bağlantısı yoktur; resmi değildir.
>
> *This repository contains none of the game's files. Install the game yourself from Steam (free, app 427270).
> Not affiliated with or endorsed by Robot Entertainment.*

## Neler var / What's inside

| Klasör | Ne yapar |
|---|---|
| [`omdu-server/`](omdu-server) | C# .NET 8 sunucu emülatörü. Menünün TCP protokolü (RSA + AES), giriş, hesap ve ilerleme, kart ve tuzak destesi, mağaza, görevler, başarımlar, günlük giriş, parti ve lobi, Survival / Endless / Chaos Trials / Sabotage maçları, maç sonu ödülleri. |
| [`omdu-hook/`](omdu-hook) | C++ `X3DAudio1_7.dll` proxy hook'u (MinHook). Lobi sahibinin oyununu listen server yapar, oyuncu desteklerini uygular, wave/par süresi/yıldız/keystone ayarlarını yapar ve maç sonucunu sunucuya bildirir. |
| [`omdu-installer/`](omdu-installer) | Windows kurulum programı (`OMDU-Kurulum.exe`): oyunu bulur, yedek alır, hook'u ve sunucuyu kurar, güvenlik duvarı kurallarını ekler, onarır ve kaldırır. |
| [`omdu-tests/`](omdu-tests) | Menünün gerçek istemci koduyla çalışan simüle istemci: girişten maç sonuna kadar ~700 paketlik uçtan uca test. |
| [`graphics/`](graphics) | ReShade ayar dosyaları ve HD doku araçları (UE3 paketlerinden doku çıkarma/geri yazma). |
| [`tools/game-code/`](tools/game-code) | Oyunun kodundan türeyen kaynakları senin kurulumundan üreten script. |

## Derleme / Building

Gerekenler: .NET 8 SDK, git, bash (Windows'ta Git Bash), hook için MinGW-w64 (`x86_64-w64-mingw32-g++`).

1. **Oyun kodundan türeyen kaynakları üret.** Sunucu ve testler, menünün ağ mesaj sınıflarını kullanır. Bunlar oyunun
   kodu olduğu için repoda yok; kendi kurulumundan ILSpy ile çıkarılır:

   ```bash
   tools/game-code/extract.sh "/c/Program Files (x86)/Steam/steamapps/common/OrcsMustDieUnchained"
   ```

2. **Sunucu:** `cd omdu-server && dotnet build -c Release`
3. **Hook:** `cd omdu-hook && ./build.sh` (çıktı `build/X3DAudio1_7.dll`)
4. **Testler:** `OMDU_CLIENT_DATA="<oyun>/Dashboard/Bin/SpitfireDashboard_Data" omdu-tests/run-tests.sh`
5. **Kurulum paketi:** `omdu-installer/build.sh` (çıktı `release/OMDU-Kurulum.zip`)

## Kurulum ve oynama / Install and play

Kurulum ve arkadaşla oynama (Radmin VPN ile) adımları: [`omdu-installer/docs/Kurulum.txt`](omdu-installer/docs/Kurulum.txt).

## Durum / Status

Gerçek oyunda doğrulananlar: giriş, prologue, menü, Survival maçları (wave sayısı, par süresi, solo hasar bonusu,
yıldızlar, ödüller). Henüz oyunda denenmeyenler: Sabotage, arkadaşla co-op, Chaos Trials. Ayrıntılı liste:
[`omdu-server/docs/feature-coverage.md`](omdu-server/docs/feature-coverage.md).

## Lisans / License

Bu repodaki kod MIT lisanslıdır ([`LICENSE`](LICENSE)). `omdu-hook/third_party/minhook` kendi lisansıyla gelir.
Orcs Must Die! Unchained ve tüm oyun içeriği Robot Entertainment'a aittir.

*Code in this repository is MIT licensed. MinHook keeps its own license. Orcs Must Die! Unchained and all game content
belong to Robot Entertainment.*
