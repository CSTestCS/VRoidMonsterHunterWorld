# VRoid Avatar for Monster Hunter: World

Two SharpPluginLoader mods for the Steam version of Monster Hunter: World. Each lets you play as a
VRoid Studio avatar (`.vrm`) in place of your hunter, like the *VRoid Avatar* mod for Monster Hunter
Rise. Both share these properties:

* **Not an armour replacer.** The hunter, armour, save and equipment are untouched. The avatar is a separate
  model, and the hunter's parts are hidden on your screen only.
* **The avatar inherits the hunter's animations and keeps its own proportions.** It is scaled uniformly
  to the hunter's height. Every frame, the rotations of the hunter's joints are transferred to the avatar's
  own skeleton. The hips move by the ratio of the leg lengths.
* **VRoid spring physics** (hair, skirts), simulated by the mod as in UniVRM, with the VRM colliders.
* **Clientside only.** No network or save access, no hooks on game logic, no replaced game files.
* **F7** toggles the avatar.

| | Native model (`VRoidAvatarNative`) | Custom renderer (`VRoidAvatarOverlay`) |
|---|---|---|
| Who draws the avatar | the game: a native model spawned next to the hunter | the mod: D3D11, its own shaders, hooked on `Present` |
| Materials | copies of the game's hunter `.mrl3` materials (armour / skin / hair shaders) | its own PBR / toon shader with per-surface presets |
| Light and shadow | the game's, including shadows and post-processing | imitates the game's sun and sky light (read from the light units); no shadows cast |
| Water / snow | the hunter's wet value copied onto the model; the game shaders' snow parameters | wet darkening and gloss; snow on upward-facing surfaces, following the hunter |
| Occlusion | the game's | none by default; experimental option uses the game's depth buffer |
| Limits | 255 bones per model (hair chains are thinned first) | DirectX 11 only; drawn over the HUD where they overlap |
| Files written | `nativePC\vroid\<build>\avatar.*` (new files only) | none |

Requirements: SharpPluginLoader 3.x and the .NET 11 Desktop Runtime (x64). The menu is SharpPluginLoader's (F9).
Install **one** of the two. Each warns in the log if it finds the other.
End-user instructions are in [`package-native/README.txt`](package-native/README.txt) and
[`package-overlay/README.txt`](package-overlay/README.txt).

## How it works

### Shared

* **Hunter rest skeleton** (`ResourceCapture`, `HunterSkeleton`): the mods keep a copy of the player's
  `pl\...mod3` files as the game loads them. The resource class `LoadFrom` is hooked and only read. The
  merged skeleton gives the hunter's rest pose and height.
* **`AvatarRig`** (core): picks the bones used (humanoid, weighted and spring bones plus their ancestors) and
  maps VRM humanoid bones to hunter bone function ids.
  * Axis mapping: VRM left / up / forward to hunter left / up / forward.
  * Scale = hunter height / avatar height × the size setting.
  * A per-bone correction aligns each avatar bone's frame with the hunter bone's rest frame, built from the
    bone direction plus a secondary axis. The live rotation is then `correction × hunter rotation`.
  * Positions come from the avatar's own bone offsets. That is how the proportions are kept.
  * Helper bones (twist, sleeves) follow the nearest humanoid bone.
* **`SpringBones`**: UniVRM-style verlet in world space, with sphere and capsule colliders.
* **Game access** (`src/VRoidAvatar.Game`, linked into both mods): reads the player's model joints through the
  engine's class information (`uModel::getJointFromIndexForProp`, joint `mQuat` / `mTrans`). The world
  matrix offset is found at runtime by comparing parent × local. The hunter's parts are hidden with
  `Unit.Draw = false`. Wetness and snow are read from float properties named `*wet*` / `*snow*`.

### Native model

`NativeModelBuilder` writes `avatar.mod3` with the avatar's own skeleton. Humanoid bones carry the hunter's
function ids. The `.mrl3` clones the captured hunter materials, as in `MaterialBuilder`. BC7 / BC5 textures
are written as well.

At runtime:

* The plugin loads it as an `rModel` and spawns a `uModel` unit on the player's unit line.
* After the player's animation update (`OnEntityAnimationUpdate`), it writes the posed joints.
* It copies `mWetRate`.
* If the game overwrites the joints, the plugin notices and switches to writing the world matrices.

### Custom renderer

* `PresentHook` gets the `Present` / `ResizeBuffers` addresses from a throw-away swap chain. With the experimental
  scenery option it also hooks `ClearDepthStencilView` to keep a reference to the full-resolution depth
  buffer and its clear value (reversed or normal Z).
* `AvatarRenderer` skins on the GPU (structured buffer of bone matrices), draws opaque parts before blended
  ones, and saves and restores the game's pipeline state.
* `GameLights` reads `InfiniteLight` (`InfiniteData.mDir/mColor/mIntensity`) and `HemiSphereLight`.
* The front-face winding is measured from the camera by projecting camera-facing triangles.

## Layout

| Path | What |
|---|---|
| `src/VRoidAvatar.Core` | No dependencies: glTF/VRM reader, PNG decoder, BC encoders, mod3/mrl3/tex formats, the rig, spring bones, mesh and material preparation, the native model builder |
| `src/VRoidAvatar.Game` | Runtime code shared by both mods (not a project; linked into each) |
| `src/VRoidAvatar.Native` | Native-model mod → `VRoidAvatarNative.dll` |
| `src/VRoidAvatar.Overlay` | Custom-renderer mod → `VRoidAvatarOverlay.dll` |
| `tools/VRoidAvatar.Cli` | `vroid-mhw build/preview/inspect`. `preview --pose test` renders the avatar posed by the hunter skeleton |
| `tests/VRoidAvatar.Tests` | xUnit: formats, codecs, rig (height match, own proportions, rotation transfer with arbitrary joint frames, hips), springs, native build, materials |
| `package-native/`, `package-overlay/` | Release zip contents. `build-package.sh` builds `out/VRoidAvatar_MHW_NativeModel.zip` and `out/VRoidAvatar_MHW_CustomRenderer.zip` |

Each mod compiles the core sources in, because SharpPluginLoader tries to load every dll in the plugins
folder as a plugin.

```bash
dotnet test tests/VRoidAvatar.Tests
VRM_SAMPLE=/path/to/avatar.vrm dotnet test tests/VRoidAvatar.Tests   # also runs a real VRM
dotnet run --project tools/VRoidAvatar.Cli -- preview avatar.vrm --pose test --png pose.png
./build-package.sh
```

## Status

Verified here (Linux, no game):

* Both mods compile against SharpPluginLoader.Core 3.1.0.
* The tests pass, including a real VRoid export (25k vertices, 154 bones).
* The preview shows the avatar taking the hunter's pose with its own proportions.

**Not verified in game.** These parts depend on the running game and have not been run in Monster Hunter:
World:

* joint access through the class information and the joint world-matrix offset;
* spawning and driving the extra model (native);
* the depth buffer choice, the depth direction and the front-face direction (overlay; the menu has
  overrides);
* reading the light units and the wet / snow values;
* hiding the hunter's parts.

Each mod's Troubleshooting menu shows what it found, to make these easy to diagnose.

**Not included from the Rise version:** FBX weapon models.

## Credits

* File formats are implemented from public community research: AsteriskAmpersand (Mod3, CrAs-T, CTC/CCL),
  TheCrazyT (MHW-Research), MHVuze (JAMCRC, WorldChunkTool), the
  [MonsterHunterWorldModding wiki](https://github.com/Ezekial711/MonsterHunterWorldModding/wiki).
* Class layouts: [Andoryuuta/MHW-DTI-Dumps](https://github.com/Andoryuuta/MHW-DTI-Dumps).
* Fexty: [SharpPluginLoader](https://github.com/Fexty12573/SharpPluginLoader).

MIT licensed, see `package-native/LICENSE.txt`.
