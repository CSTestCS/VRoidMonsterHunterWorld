VRoid Avatar for Monster Hunter: World (Steam)
==============================================

Plays as your own VRoid / VRM avatar instead of your hunter's armour.

Unlike the Monster Hunter Rise version, the avatar is not drawn on top of the game: it is
converted into a real game model that replaces your armour. The game animates it with every
hunter animation, lights and shadows it, and - the important part - its materials are copies of
the game's own hunter materials (the armour, skin and hair shaders your hunter already uses).
Those shaders read the game's weather and surface state, so the avatar:
  - darkens and turns glossy when wet (wading through water, rain),
  - collects snow in the Hoarfrost Reach and other snowy places,
  - gets the same lighting, shadows and reflections as armour.
Hair, skirts and accessories keep their VRoid physics, converted to the game's own cloth physics.


REQUIREMENTS
------------
1. Monster Hunter: World on Steam (Iceborne), current version.
2. Stracker's Loader  https://www.nexusmods.com/monsterhunterworld/mods/1982
3. SharpPluginLoader  https://github.com/Fexty12573/SharpPluginLoader/releases
   (follow its install steps; it adds the in-game menu used below)


INSTALL
-------
Copy the "nativePC" folder from this zip into your game folder
(Steam > Monster Hunter: World > Manage > Browse local files), merging with what is there.
Then copy your .vrm (exported from VRoid Studio, VRM 0.x or 1.0) into
   <game folder>\nativePC\plugins\CSharp\VRoidAvatar\avatars\


FIRST RUN
---------
The mod builds the avatar from your own hunter's files, which it reads as the game loads them.
1. Start the game and load your save. Walk around Astera / Seliana for a moment.
   (Behind the scenes the mod saves copies of your hunter's model and materials into
    nativePC\plugins\CSharp\VRoidAvatar\templates and builds the avatar - a few seconds to
    a minute, depending on the avatar's textures.)
2. Open the SharpPluginLoader menu > "VRoid Avatar". The status line says "Built ...".
3. Change area (or change armour, or go on a quest). Your hunter now appears as the avatar.
After that the avatar is ready every time you start the game.


IN-GAME MENU
------------
Avatar               pick an avatar from the folder; "Build / rebuild avatar" applies changes.
F7                   turn the avatar on / off (takes effect at the next area change or re-equip).
Size & proportions   head size, body thickness, raise / lower. The avatar is fitted to your
                     hunter's skeleton, so it is as tall as your hunter.
Materials            every part of the avatar picks the game material it borrows:
                       Skin / Face   the game's hunter skin shader (subsurface, wet skin)
                       Hair          the game's hair shader (transparent strands, wet hair)
                       Cloth, Thin cloth, Leather, Metal, Glossy, Fur, Eye
                                     the game's armour shader with matching roughness/metal
                       Unlit         glows with its own colour
                       Hidden        not shown
                     "Auto" guesses from VRoid Studio's material names.
Physics              stiffness, gravity, damping, wind, body collision, joints per chain.
Hunter parts         hide helm / arms / waist / legs / face / hair of your hunter.
Status               captured files, your detected equipment, build log.

After changing anything press "Build / rebuild avatar", then change area.


GOOD TO KNOW
------------
- The avatar replaces your body armour piece; your other armour pieces are hidden.
  With layered armour the mod follows whichever pieces it detects being loaded for you.
- Face and hair models are shared between hunters. "Hide face" / "Hide hair" also hide them on
  other hunters with the same face or hairstyle (online, Handler...). Untick them if that bothers you.
- Online, other players see your normal hunter (the avatar is local only). If another player
  wears exactly the same armour pieces as you, they show as your avatar on your screen.
- VRoid avatars use many hair bones; the game allows about 97 physics bones per piece. Long chains
  are thinned ("Max joints per chain"); if bones still run out, some hair strands stay rigid
  (the build log says so).
- Very large textures take longer to build. "Max texture size" (default 2048) keeps it quick.
- JPEG textures inside a .vrm are not supported yet (VRoid Studio exports PNG).
- Weapons are not replaced (the Rise version's FBX weapon models are not part of this version).


TROUBLESHOOTING
---------------
"No hunter body model has been captured yet"
    Load into a hub with your hunter visible, with the mod's "Enabled" ticked, then rebuild.
    If your hunter was already showing the avatar from an earlier build, that is fine.
Avatar does not appear
    Change area after building. Check Status > "Your equipment": if the parts listed are not
    yours, press "Detect my equipment again", go back to the title screen and load the save.
    "Replace every hunter's armour" always works when playing alone.
Hunter is invisible / crash when loading an area
    Untick "Enabled" (or delete nativePC\vroid) and report the build log from the Status section.
Colours look washed out or too dark
    Try another surface preset for that part under "Materials".

Files:
  nativePC\plugins\CSharp\VRoidAvatar\VRoidAvatar.dll   the plugin (converter included)
  ...\VRoidAvatar\avatars\                              your .vrm files
  ...\VRoidAvatar\templates\                            copies of your hunter's files (safe to delete)
  ...\VRoidAvatar\settings.json                         your settings
  nativePC\vroid\                                       the generated avatar files (safe to delete)
