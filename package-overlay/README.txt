VRoid Avatar for Monster Hunter: World (Steam) - CUSTOM RENDERER version
========================================================================

Plays as your own VRoid / VRM avatar in place of your hunter, the way the Monster Hunter Rise
"VRoid Avatar" mod does it: the mod draws the avatar itself, with its own shaders, and hides
your hunter. The avatar copies your hunter's animations every frame but keeps its own
proportions: it is scaled as a whole to your hunter's height, not stretched onto the hunter's
skeleton. It is NOT an armour replacer: your armour, save and equipment are untouched.

Shading follows the game:
  - the game's sun direction and colour and its sky / ground light (or a manual sun),
  - wet: darker, glossier surfaces when your hunter is wet (water, rain),
  - snow: snow settles on upward-facing surfaces when your hunter collects snow,
  - optionally (experimental, off by default) the avatar hides behind scenery using the
    game's depth buffer.
How much each material reacts to water and snow comes from its surface type (skin, hair,
cloth, leather, metal...).

There is a second version of this mod, "native model", where the game itself draws the avatar
with copies of its own hunter materials. INSTALL ONLY ONE OF THE TWO.


IS IT SAFE? (ban risk)
----------------------
Everything happens on your PC only:
  - the mod only draws an extra picture into the frame and hides your hunter's parts on
    your screen; no network traffic is read, changed or sent, and other players see your
    normal hunter;
  - nothing is written to your save, and no game file is replaced or added.
Visual-only client mods for Monster Hunter: World (model swaps, ReShade, plugin-loader
plugins) have been in wide use for years, and bans for them are not known. Still, Capcom
gives no official guarantee for any mod.


REQUIREMENTS
------------
1. Monster Hunter: World on Steam (Iceborne), current version, in DIRECTX 11 mode
   (Options > Display > Advanced Graphics Settings > DirectX 12 API: Off).
2. SharpPluginLoader 3.0 or newer (built against 3.1.0)
     https://github.com/Fexty12573/SharpPluginLoader/releases
   Extract its zip into the game folder (next to MonsterHunterWorld.exe). Afterwards
   winmm.dll sits next to the exe and nativePC\plugins\CSharp exists.
3. The .NET 11 Desktop Runtime, x64 (SharpPluginLoader needs it):
     https://dotnet.microsoft.com/download/dotnet/11.0  > ".NET Desktop Runtime" > Windows x64
   (On Linux / Steam Deck follow SharpPluginLoader's Proton instructions.)
Stracker's Loader is not needed (it does no harm if you already use it).


INSTALL
-------
Copy the "nativePC" folder from this zip into your game folder
(Steam > Monster Hunter: World > Manage > Browse local files), merging with what is there.
Then copy your .vrm (exported from VRoid Studio, VRM 0.x or 1.0) into
   <game folder>\nativePC\plugins\CSharp\VRoidAvatarOverlay\avatars\


FIRST RUN
---------
1. Start the game and load your save. The mod waits until the game has finished loading (your hunter is
   moving and the area has not changed for a few seconds) before it touches anything.
   It learns your hunter's files the first time they
   load after it is running: if nothing happens, change area once (or go back to the title
   screen and load the save again). The mod reads your hunter's skeleton as the game loads
   it (to measure the hunter's height and pose), then loads the avatar in the background.
2. The avatar appears in place of your hunter. Your hunter's parts are hidden on your screen
   only.
3. F7 turns the avatar on and off at any time.
The menu: press F9 (SharpPluginLoader's menu) and open "VRoid Avatar (custom renderer)".
F7 only turns the avatar on and off; it does not open a menu.


IN-GAME MENU
------------
Avatar               pick an avatar; "Apply changes" reloads it with new size / material settings.
Size & position      size (1 = the hunter's height), raise / lower, forward / back, left / right.
Lighting             use the game's sun and sky light (or set a sun by hand), brightness,
                     ambient light, toon shading, rim light, hide behind scenery (experimental).
Materials            surface type per part: Skin, Face, Hair, Cloth, Thin cloth, Leather, Metal,
                     Glossy, Fur, Eye, Unlit, Hidden ("Auto" guesses from VRoid Studio's names),
                     roughness and glow.
Physics              VRoid spring bones (hair, skirt...): stiffness, gravity, damping, wind,
                     body collision, joints per chain.
Water & snow         follow the hunter's wetness / snow, extra wetness / snow, drying speed.
Hunter               which hunter parts to hide (helm, body, arms, waist, legs, face, hair,
                     weapon).
Troubleshooting      depth direction (Auto / Normal / Reversed), status of the hunter, the
                     renderer, the scenery depth and the sun, bone mapping, load log.


LIMITATIONS
-----------
- DirectX 11 only. In DirectX 12 mode the menu says so and nothing is drawn.
- By default the avatar is drawn in front of scenery (walls, rocks and monsters between the
  camera and your hunter do not hide it). "Hide behind scenery (experimental)" uses the
  game's depth buffer instead; turn it off again if the game becomes unstable.
- The avatar is drawn when the frame is finished, so it is drawn over the game's HUD where
  the two overlap (the same as most overlay renderers). It does not cast shadows onto the
  world and does not get the game's post-processing (depth of field, motion blur).
- Weapons are not replaced (the Rise version's FBX weapon models are not part of this version).
- JPEG textures inside a .vrm are not supported (VRoid Studio exports PNG).


NO MENU?
--------
- Press F9 in game (not F7). If F9 shows nothing at all, SharpPluginLoader is not running:
  check that winmm.dll is next to MonsterHunterWorld.exe and that the .NET 11 Desktop
  Runtime x64 is installed. Older SharpPluginLoader versions (0.0.x, .NET 8) cannot load
  this mod: update to 3.x.
- If the F9 menu opens but "VRoid Avatar (custom renderer)" is missing, check that the file is at
  nativePC\plugins\CSharp\VRoidAvatarOverlay\VRoidAvatarOverlay.dll and look at SharpPluginLoader's
  console / log for lines starting with "[VRoidAvatar".
- If the entry says "The mod could not start", please report the text shown there.

GAME CRASHES?
-------------
Remove (or rename) nativePC\plugins\CSharp\VRoidAvatarOverlay to play without the mod, and send
nativePC\plugins\CSharp\VRoidAvatarOverlay\steps.log: the mod writes each risky step there before
doing it, so its last line names the step the game crashed in. (steps.prev.log is the run
before.) Please also send startup.log and last-phase.txt from the same folder (startup.log
shows how far the mod's own start got, even if the game crashed before steps.log was
written): it names what the mod was
doing at that moment, including work it repeats every frame.

NOT TESTED IN THE GAME
----------------------
This mod was written and unit-tested without running Monster Hunter: World. The skeleton
fitting, the posing and the physics are tested; the parts that talk to the running game are
untested, in particular:
  - reading the hunter's joints every frame,
  - the experimental scenery option: finding the game's depth buffer and its depth direction
    (if the avatar is hidden or shows through walls, set Troubleshooting > Depth direction by
    hand, or untick "Hide behind scenery"),
  - the front-face direction, which the mod measures from the camera every few seconds,
  - reading the game's sun / sky light and the hunter's wetness / snow.
The Troubleshooting section shows what the mod found. If something looks wrong, press F7 and
report what the Troubleshooting section says.


FILES
-----
  nativePC\plugins\CSharp\VRoidAvatarOverlay\VRoidAvatarOverlay.dll   the mod
  ...\VRoidAvatarOverlay\avatars\                                     your .vrm files
  ...\VRoidAvatarOverlay\cache\                                       copies of your hunter's model files (safe to delete)
  ...\VRoidAvatarOverlay\settings.json                                your settings
