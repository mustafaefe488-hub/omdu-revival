# omdu_tex.py: OMDU texture export/inject

This is a single-file tool for Orcs Must Die! Unchained (UE3 package FileVersion 870, Licensee 0, Engine 20430, Cooker 136).
It needs Python 3.8 or later (tested on 3.13; the target is the embeddable 3.12 x64 build).

- **Required for speed:** `python-lzo` (a `cp312-win_amd64` wheel is on PyPI).
  If python-lzo is missing, a built-in pure-Python LZO1X is used instead. It decompresses about 25 MB/s on real packages. When it writes, it stores the data without compressing it.
- **Optional:** `numpy`, which decodes DXT about 8x faster. A pure-Python decoder is built in.
- **Embeddable Python setup:** a `.whl` file is a zip archive. Unzip it next to `python.exe` (or into a folder listed in `python312._pth`).

`<gamedir>` is the folder that contains `SpitfireGame\` and `Binaries\`.

```
python -I omdu_tex.py list    <gamedir>\SpitfireGame\CookedPCConsole\PvE_Baths_Geo.upk
python -I omdu_tex.py export  <gamedir> PvE_Baths_Geo PvE_Baths --out work\export --scan-duplicates
python -I omdu_tex.py inject  <gamedir> --manifest work\export\manifest.json --dds-dir work\dds --backup-dir work\backup
python -I omdu_tex.py restore <gamedir> --backup-dir work\backup
```

- **`export`:**
  - Exports only `Texture2D` objects that are at least 128 px.
  - Skips these LOD groups: UI, Lightmap, Shadowmap, Effects*, RenderTarget, ColorLookupTable, MobileFlattened.
  - Decodes the largest mip that actually holds data (DXT1/3/5, A8R8G8B8 and G8) to an RGBA PNG.
  - Use `--all` to export every package.
  - Use `--scan-duplicates` to also find copies of the same object in all other `.upk` files. Seekfree cooking duplicates textures, and every copy has to be patched. **Always use this flag before injecting.**
  - Re-running `export` merges into the existing `manifest.json`. Use `--fresh` to start a new one.
- **`inject`:**
  1. Refuses to run while `SpitfireGame.exe` is running.
  2. Restores everything from `--backup-dir` first, so every run starts from the originals.
  3. Backs up each package it is about to change, plus `PCConsoleTOC.txt`.
  4. Writes the new top mips to `SpitfireGame\CookedPCConsole\OMDU_HD.tfc` and saves the patched packages uncompressed.
  5. Updates the size and md5 in `PCConsoleTOC.txt` and adds a line for `OMDU_HD.tfc`.

  An `inject` run with no DDS files is the same as `restore`. Use `--only REGEX` to limit the run to matching object paths.

## Interface for the upscaling pipeline

### manifest.json

The manifest is `{"tool": "omdu_tex", "version": 1, "textures": [entry, ...]}`. There is one entry per unique object path (case-insensitive):

| field | meaning |
|---|---|
| `object_path` | full UE object path, for example `GroundTextures.Texture.Grass4_df` (this is the key) |
| `package`, `export_name` | first package where the texture was found, and the export's name |
| `packages` | **every** package that contains this object; inject patches all of them |
| `instances` | per-package details: `package`, `export_name`, `export_index`, and so on |
| `format` | `PF_DXT1`, `PF_DXT5`, `PF_A8R8G8B8` or `PF_G8` |
| `width`, `height` | size of the exported PNG (the largest mip that exists) |
| `size_x`, `size_y` | the texture's declared `SizeX`/`SizeY`. This can be larger than the PNG when the cook stripped the top mips. |
| `lodgroup` | for example `TEXTUREGROUP_World` |
| `is_normal_map` | the name ends in `_n`, `_nm`, `_norm` or `_normal`, or the LOD group contains `NormalMap` |
| `has_alpha` | at least one decoded pixel has alpha < 255 |
| `srgb` | the texture's SRGB flag |
| `png` | PNG path relative to the manifest folder, `png/<sanitized object_path>.png` |
| `dds_name` | **the file name inject expects**: `<sanitized object_path>.dds` |
| `dds_format` | the DDS format to produce: `BC1_UNORM` (for PF_DXT1), `BC3_UNORM` (for PF_DXT5), `B8G8R8A8_UNORM` or `R8_UNORM` |

### DDS naming and requirements

- **File location and name:** `<dds-dir>/<dds_name>`.
  - `dds_name` is the object path with every character outside `[A-Za-z0-9._-]` replaced by `_`, plus `.dds`.
  - If the first part of the name is a Windows device name (CON, PRN, AUX, NUL, COM1-9 or LPT1-9), a `_` is added in front.
  - Always use the `dds_name` field from the manifest rather than building the name yourself.
  - Example: `GroundTextures.Texture.Grass4_df.dds`.
- **Format:** must match `dds_format`. The `_SRGB` variants are also accepted. Both legacy (DXT1/DXT5 FourCC) and DX10 headers are accepted. Cube, array and volume DDS files are not.
- **Size:** width and height must be powers of two. Any size larger than 64 px works; 2x the PNG is typical.
- **Mips:** the file must contain the full mip chain down to 1x1 (`texconv -m 0`, which is the default).
  - Mips larger than the original inline tail (64 px) go into `OMDU_HD.tfc` as LZO chunks with bulk flags 0x11.
  - Mips of 64 px or smaller are stored inline in the package, the same way the original was.
- **texconv example:**
  ```
  texconv -nologo -y -m 0 -f BC1_UNORM -o <dds-dir> <name>.png
  ```
  - The PNG must be named `<dds_name without .dds>.png` so that texconv's output name matches.
  - For BC1 textures with `has_alpha`, add `-at 0.5`.
- **Not supported yet:** `PF_V8U8` and other formats are skipped at export. A8R8G8B8 and G8 injection is implemented but has not been tested.

### Game settings

`DefaultSystemSettings.ini` sets `MaxLODSize=1024` for the World, Character, Weapon and Vehicle groups. Textures larger than 1024 are therefore dropped to 1024 at runtime unless `MaxLODSize` is raised to 2048 or more in the user's `SpitfireSystemSettings.ini`.

## UE3 v870 package summary fields used, in file order

| field | type |
|---|---|
| Tag `0x9E2A83C1` | u32 |
| FileVersion \| (LicenseeVersion << 16) | u32 |
| TotalHeaderSize | i32 |
| FolderName | FString |
| PackageFlags | u32 |
| NameCount, NameOffset, ExportCount, ExportOffset, ImportCount, ImportOffset, DependsOffset, ImportExportGuidsOffset, ImportGuidsCount, ExportGuidsCount, ThumbnailTableOffset | i32 each |
| Guid | 16 bytes |
| Generations | count, then {ExportCount, NameCount, NetObjectCount} per entry |
| EngineVersion, CookerVersion | i32 each |
| CompressionFlags | u32 |
| CompressedChunks | count, then {UncompressedOffset, UncompressedSize, CompressedOffset, CompressedSize} per entry |
| PackageSource | u32 |
| AdditionalPackagesToCook | TArray<FString> |
| TextureAllocations | TArray of {SizeX, SizeY, NumMips, Format, TexCreateFlags, TArray<i32> ExportIndices} |

The other tables use these layouts:

- **Name entry:** FString + u64 flags.
- **Import entry:** ClassPackage FName (8 bytes), ClassName FName (8), Outer i32, ObjectName FName (8).
- **Export entry:**
  - Class, Super, Outer: i32 each
  - ObjectName: FName
  - Archetype: i32
  - ObjectFlags: u64
  - SerialSize, SerialOffset: i32 each
  - ExportFlags: u32
  - NetObjects: TArray<i32>
  - PackageGuid: 16 bytes
  - PackageFlags: u32
- **Layout:** summary, names, imports, exports, depends (and import/export GUIDs) up to TotalHeaderSize, then export data.
- **Compressed packages:** all offsets are positions in the uncompressed stream, which assumes an empty chunk table. Rewriting an unchanged package uncompressed therefore gives exactly `summary(no chunks) + decompressed stream`.
- **Bulk data:** a header of {u32 flags, i32 count, i32 sizeOnDisk, i32 offsetInFile}.
  - Inline payloads store their **absolute file position** in offsetInFile.
  - When exports move (because the name table grows or a texture changes size), the tool relocates these offsets in every export. It finds them by scanning for an int32 equal to its own position + 4 that follows a plausible bulk header.
- **Texture2D export layout:**
  - NetIndex i32
  - tagged properties up to `None`
  - SourceArt bulk (empty)
  - Mips: TArray of {bulk, SizeX, SizeY}
  - 16-byte GUID
  - 32 trailing bytes (3 empty arrays + an unused bulk with flags 0x21 + 4 bytes), kept as they are
- **Patching rules:**
  - `MipTailBaseIdx` = NumMips-1.
  - `FirstResourceMemMip` = the first inline mip.
  - `TextureAllocations` entries describe the resident inline mips. They do not change if the 64 px tail is kept; otherwise the tool moves the export to a matching entry.
  - On save, the tool clears `PKG_StoreCompressed` (0x02000000), sets CompressionFlags to 0 and empties the chunk table. It keeps the GUID, Generations, PackageSource and AdditionalPackagesToCook unchanged.
