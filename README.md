# VRoid Avatar for Monster Hunter: World

A SharpPluginLoader plugin for the Steam version of Monster Hunter: World that replaces the player's armour
with a VRoid Studio avatar (`.vrm`). It is the MH World counterpart of the *VRoid Avatar* mod for Monster
Hunter Rise, with one deliberate difference:

* **Rise version:** draws the avatar with its own renderer on top of the game and imitates the game's lighting.
* **This version:** converts the avatar into a **native game model** (`.mod3`, `.mrl3`, `.tex`, `.ctc`,
  `.ccl`) whose materials are **copies of the game's own hunter materials**. The game renders it like
  armour, so it responds to the environment exactly as armour does: wet in water and rain, snow in cold
  areas, plus the game's lighting, shadows and reflections.

End-user instructions are in [`package/README.txt`](package/README.txt).

## How it works

1. **Capture** (`ResourceCapture`): the plugin hooks `LoadFrom(stream)` of the resource classes for
   `.mod3/.mrl3/.tex/.ctc/.ccl` and keeps a copy of the bytes of the player's files (`pl\...`) in
   `nativePC/plugins/CSharp/VRoidAvatar/templates`. Nothing the game loads is changed. No game files ship
   with the mod.
2. **Detect** the player's equipment: the first `pl\[fm]_equip\...\mod\*.mod3` path of each part loaded after
   choosing a save.
3. **Build** (`AvatarBuilder`, in the background):
   * `HunterSkeleton` merges the captured skeletons by bone function id. Armour physics bones (150–246) are dropped.
   * `Retargeter` fits the VRM onto the hunter skeleton. Every humanoid bone gets an affine map from the VRM
     bone frame to the hunter bone frame, stretched along the bone to match its length. Vertices are blended
     by their skin weights and then skinned to the hunter bones. The hunter skeleton is never changed, so all
     game animations play on the avatar. Helper bones (twist bones, sleeves) follow the closest limb segment.
   * `MaterialBuilder` classifies the captured materials by the constant buffer their shader reads
     (`CBMhMaterialPLLocal` armour, `CBMhMaterialPLSkinLocal` skin, `CBMhMaterialPLHairLocal` hair). It clones
     one per VRM material and repoints `tAlbedoMap`, `tNormalMap`, `tRMTMap`, `tEmissiveMap` and `tAlphaMap`
     to textures generated from the VRM: BC7 colour, BC5 normals with green flipped to DirectX convention, RMT
     values from the chosen surface preset. Every other binding stays as the game had it, including
     `CBMhMaterialGlobal` (`fMaterialWetBlend`, `fMaterialWetRoughness`) and the PL local snow parameters
     (`fSnowControl`, `fMaterialSnowBlendA/B`). Those parameters are why wetness and snow work.
   * `PhysicsBuilder` turns VRM spring-bone chains into new bones and `.ctc` chains, and VRM colliders into
     `.ccl` capsules on the hunter's body bones.
4. **Redirect** (`OnPreResourceLoad`): the player's body piece loads `nativePC\vroid\<avatar>\body.*`. The other
   pieces, and optionally the face and hair, load an empty model. Changes apply when the game reloads the
   hunter (area change or re-equip).

## Layout

| Path | What |
|---|---|
| `src/VRoidAvatar.Core` | Converter library, no dependencies: glTF/VRM reader, PNG decoder, BC1/4/5/7 encoders, mod3/mrl3/tex/ctc/ccl formats, conversion |
| `src/VRoidAvatar.Plugin` | SharpPluginLoader plugin. It compiles the core sources into a single `VRoidAvatar.dll`, because SPL tries to load every dll in the plugin folder as a plugin |
| `tools/VRoidAvatar.Cli` | `vroid-mhw build/preview/inspect`: builds from captured templates outside the game, renders a fit preview, dumps game files |
| `tests/VRoidAvatar.Tests` | xUnit tests: format round trips, codecs, and the whole pipeline on a generated VRM with a synthetic hunter template |
| `package/` | Files of the release zip; `build-package.sh` assembles `out/VRoidAvatar_MHW.zip` |

```bash
dotnet test tests/VRoidAvatar.Tests
VRM_SAMPLE=/path/to/avatar.vrm dotnet test tests/VRoidAvatar.Tests   # also converts a real VRM
dotnet run --project tools/VRoidAvatar.Cli -- preview avatar.vrm --png fit.png
./build-package.sh
```

## Status: what is and is not verified

Verified here (Linux, no game):

* The converter runs end to end on a real VRoid Studio export: a 50k-vertex model with 13 materials and
  spring bones converts in about 20 s.
* The written files read back identically (byte-exact round trips for mrl3/ctc/ccl).
* Codecs decode within tolerance.
* The fit preview shows the avatar posed on the hunter skeleton.
* The plugin compiles against SharpPluginLoader.Core 3.1.0.

**Not verified in game.** Everything below follows the community's file-format research, but has not been
run in Monster Hunter: World yet:

* `.tex` format codes and header: defaults from the research, overridden by codes learned from the captured textures.
* Mesh-part flags: copied from the captured body model.
* The left/right bone-function table: a check against the hunter's feet swaps it if needed.
* Whether the game requests `.ctc/.ccl` for every armour piece.
* Whether an empty ctc and a one-triangle model are accepted.
* That the player's equipment detection after choosing a save is right in every situation.

The status panel and build log in the in-game menu are meant to make these easy to diagnose.

**Not included from the Rise version:** FBX weapon models.

## Credits

File formats implemented from public community research:

* AsteriskAmpersand: Mod3 importer, CrAs-T material editor, CTC/CCL research
* TheCrazyT: MHW-Research templates, shader structures
* MHVuze: material name hashing (JAMCRC), WorldChunkTool
* The [MonsterHunterWorldModding wiki](https://github.com/Ezekial711/MonsterHunterWorldModding/wiki)
* Fexty: [SharpPluginLoader](https://github.com/Fexty12573/SharpPluginLoader)

MIT licensed, see `package/LICENSE.txt`.
