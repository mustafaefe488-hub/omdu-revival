# graphics

- `reshade-presets/`: ReShade 6 presets for the game's DX9 renderer (`OMDU-Grafik.ini` default, `-Ultra`, `-Hafif`
  for weaker PCs) and the `ReShade.ini` they were made with. Copy them next to `SpitfireGame.exe` in
  `Binaries\Win64` after installing ReShade (DirectX 9) there yourself. The shaders they use (iMMERSE MXAO/SOLARIS,
  qUINT, SweetFX CAS, Glamayre) come from their own authors and are not included here. Turkish notes: `OMDU-GRAFIK-OKU.txt`.
- `hd-textures/`: tools to export textures from the game's UE3 packages, upscale them and write them back
  (`tools/omdu_tex.py`, see its README), with a Windows pipeline (`pipeline/`) that keeps backups and can restore.
