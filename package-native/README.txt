VRoid Avatar for Monster Hunter: World (Steam) - NATIVE MODEL version
=====================================================================

Plays as your own VRoid / VRM avatar in place of your hunter, like the Monster Hunter Rise
"VRoid Avatar" mod. The avatar copies your hunter's animations every frame but keeps its own
proportions: it is scaled as a whole to your hunter's height, not stretched onto the
hunter's skeleton. It is NOT an armour replacer: your armour, save and equipment are untouched.

What is special about this version: the avatar is a real game model that the game itself
draws, next to your (hidden) hunter. Its materials are copies of the game's own hunter
materials (the armour, skin and hair shaders your hunter uses). The game lights and shadows
it like armour, and the mod copies the hunter's wetness onto it, so it darkens and turns
glossy in water and rain. Snow uses the same shader parameters as hunter armour (see
"Not tested" below).

There is a second version of this mod, "custom renderer", that draws the avatar with its own
shaders like the Rise mod does. INSTALL ONLY ONE OF THE TWO.


IS IT SAFE? (ban risk)
----------------------
Everything happens on your PC only:
  - no network traffic is read, changed or sent; other players see your normal hunter;
  - nothing is written to your save;
  - no game file is replaced; the mod only adds its own files under nativePC\vroid and
    nativePC\plugins\CSharp\VRoidAvatarNative.
Visual-only client mods for Monster Hunter: World (model swaps, ReShade, plugin-loader
plugins) have been in wide use for years, and bans for them are not known. Still, Capcom
gives no official guarantee for any mod.


REQUIREMENTS
------------
1. Monster Hunter: World on Steam (Iceborne), current version.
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
   <game folder>\nativePC\plugins\CSharp\VRoidAvatarNative\avatars\


FIRST RUN
---------
1. Start the game and load your save. The mod waits until the game has finished loading (your hunter is
   moving and the area has not changed for a few seconds) before it touches anything.
   It learns your hunter's files the first time they
   load after it is running: if nothing happens, change area once (or go back to the title
   screen and load the save again). The mod reads your hunter's skeleton as the game loads
   it (to measure the hunter's height and pose), then converts the avatar in the background
   (a few seconds up to a minute, depending on the avatar's textures).
2. The avatar appears in place of your hunter. Your hunter's parts are hidden on your
   screen only.
3. F7 turns the avatar on and off at any time.
The menu: press F9 (SharpPluginLoader's menu) and open "VRoid Avatar (native model)".
F7 only turns the avatar on and off; it does not open a menu.


IN-GAME MENU
------------
Avatar               pick an avatar; "Apply changes (rebuild)" applies material / size changes.
Size & position      size (1 = the hunter's height), raise / lower, forward / back, left / right.
Materials            each part of the avatar picks the game material it borrows:
                       Skin / Face   the game's hunter skin shader
                       Hair          the game's hair shader
                       Cloth, Thin cloth, Leather, Metal, Glossy, Fur, Eye
                                     the game's armour shader with matching roughness / metal
                       Unlit         glows with its own colour
                       Hidden        not shown
                     "Auto" guesses from VRoid Studio's material names.
Physics              VRoid spring bones (hair, skirt...): stiffness, gravity, damping, wind,
                     body collision, joints per chain.
Water & snow         follow the hunter's wetness / snow, extra wetness / snow, drying speed.
Hunter               which hunter parts to hide (helm, body, arms, waist, legs, face, hair,
                     weapon). Hiding only affects your screen. The game shares one
                     model per armour piece, so another hunter wearing the same
                     piece also loses it on your screen while it is hidden.
Troubleshooting      status, scale, bone mapping, build log.


GOOD TO KNOW
------------
- The game allows 255 bones per model; avatars with more lose some hair joints (long chains
  are thinned first). The build log says so.
- Weapons are not replaced (the Rise version's FBX weapon models are not part of this version).
- JPEG textures inside a .vrm are not supported (VRoid Studio exports PNG).


NO MENU?
--------
- Press F9 in game (not F7). If F9 shows nothing at all, SharpPluginLoader is not running:
  check that winmm.dll is next to MonsterHunterWorld.exe and that the .NET 11 Desktop
  Runtime x64 is installed. Older SharpPluginLoader versions (0.0.x, .NET 8) cannot load
  this mod: update to 3.x.
- If the F9 menu opens but "VRoid Avatar (native model)" is missing, check that the file is at
  nativePC\plugins\CSharp\VRoidAvatarNative\VRoidAvatarNative.dll and look at SharpPluginLoader's
  console / log for lines starting with "[VRoidAvatar".
- If the entry says "The mod could not start", please report the text shown there.

GAME CRASHES?
-------------
Remove (or rename) nativePC\plugins\CSharp\VRoidAvatarNative to play without the mod, and send
nativePC\plugins\CSharp\VRoidAvatarNative\steps.log: the mod writes each risky step there before
doing it, so its last line names the step the game crashed in. (steps.prev.log is the run
before.) Please also send startup.log and last-phase.txt from the same folder (startup.log
shows how far the mod's own start got, even if the game crashed before steps.log was
written): it names what the mod was
doing at that moment, including work it repeats every frame.

NOT TESTED IN THE GAME
----------------------
This mod was written and unit-tested without running Monster Hunter: World. The conversion,
the skeleton fitting and the physics are tested; the parts that talk to the running game are
built on the game's published class information but are untested, in particular:
  - spawning the extra model and driving its joints every frame,
  - copying the wetness value, and whether the game adds snow to the extra model by itself,
  - hiding the hunter's parts.
The Troubleshooting section shows what the mod found. If the avatar does not show or moves
wrongly, press F7 to turn it off and report what the Troubleshooting section says.


FILES
-----
  nativePC\plugins\CSharp\VRoidAvatarNative\VRoidAvatarNative.dll   the mod
  ...\VRoidAvatarNative\avatars\                                    your .vrm files
  ...\VRoidAvatarNative\cache\                                      copies of your hunter's model files (safe to delete)
  ...\VRoidAvatarNative\settings.json                               your settings
  nativePC\vroid\                                                   the generated avatar model (safe to delete)
