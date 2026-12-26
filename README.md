# GF2 Skin Pack

Character appearance pack for SPT 5.0 with hair and cloth physics.

This repository holds the source code of version 1.4.0. The game bundles, configuration
data, icons, and physics data files are included in the release archive, not here.

| Folder | Builds | Installed to |
|---|---|---|
| `src` | `GF2.SkinPack.dll` (server mod) | `SPT_Runtime/user/mods/GF2 Skin Pack` |
| `physics` | `GF2.SkinPhysics.dll` (client plugin) | `BepInEx/plugins/GF2SkinPhysics` |

Both declare the GUID `com.gf2.skinpack` and version `1.4.0`.

## Build

1. Install the .NET 10 SDK.
2. Have an SPT 5.0 installation that has been started at least once, so that `BepInEx/interop` exists.
3. Build both projects, using the path of your own SPT folder:

```
dotnet build src/GF2.SkinPack.csproj -c Release -p:SptRuntime="C:\SPT\SPT_Runtime"
dotnet build physics/GF2.SkinPhysics.csproj -c Release -p:GameDir="C:\SPT"
```

The DLLs are written to `bin/Release/net10.0` inside each project folder. Nothing is copied into the game.
Reference binaries are not included here.

## Runtime dependencies

None besides SPT 5.0.x.

## Credits and asset rights

MICA Team / Sunborn — Girls' Frontline and Girls' Frontline 2 characters and assets,
according to the author's source information. Local original-model documentation
also credits DesmondChan for rigging/fixes; per-model attribution is being checked.

The MIT License in `LICENSE` applies only to the original code. No license is granted by
this repository for third-party models, textures, or other assets.