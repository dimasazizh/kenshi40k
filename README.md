# Kenshi40K

Kenshi40K gives handheld crossbows automatic fire at three shots per simulation second once aimed and uses the supplied Lasgun shot sound. Stock crossbow bolts retain their flight and damage with the bolt mesh hidden. The Lasgun resolves hits in the firing tick and flashes the full red beam along the shot path. The beam narrows and dims over two seconds. Ammunition, targeting and line-of-fire checks still apply. Effective Crossbows skill has a floor at the character's trained value, while bonuses can still raise it. This applies to NPCs as well as players.

## Build and install

The standalone Lasgun uses the supplied OBJ, converted to an Ogre mesh with its base-color texture. It loads six shots per cell and prefers the standard Lasgun Power Cell. The draft Lasgun Overcharge Cell deals 25% more damage at 20% shorter range. Find all three items in the Meitou debug item catalog. Vendor stock and crafting recipes are pending.

To build on GitHub, open **Actions → Build Kenshi40K → Run workflow**. Leave the version blank to use `mod/meitou.json`, or enter a three-part version for the package. Download `Kenshi40K-<version>.zip` from the run's **Artifacts** section and extract its `Kenshi40K` folder into Kenshi's `mods` folder.

### Local build

1. With the .NET 11 SDK, run `dotnet build -c Release`. The project uses the MeitouClient 0.27.0 reference package.
2. Create a folder named `Kenshi40K` inside Kenshi's `mods` folder. Copy `Kenshi40K.dll` and the contents of the repository's `mod` folder into it, preserving the `Lasgun` folder. The FCS data file lets the launcher recognize the code mod, which registers the items at startup.
3. Enable Kenshi40K in Meitou Launcher and launch MeitouClient 0.27.0.

For a smoke test, equip a stock crossbow and its normal bolts, enable Ranged, and attack a target at medium range at normal game speed. Check the cadence with a clear line of fire and verify that running out of bolts stops fire. Compare the effective Crossbows skill with and without gear that penalizes it.

For the Lasgun, give a character the weapon and one Power Cell through the debug item catalog. Verify that the beam appears at full length and ends on the target, an obstruction, or the weapon's range. Confirm that the beam fades after the hit and the weapon stops after six shots. Repeat with an Overcharge Cell by itself.

To regenerate the packaged assets from `references/lasgun`, run `py tools/convert_lasgun.py` with Pillow installed. The converter contains the model scale and grip offset.

### Credits
Lasgun - "Lasgun" (https://skfb.ly/6VCDq) by D3 is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).
Bolter - "bolter sketchfab" (https://skfb.ly/6WGPE) by kevin lauretta is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).
Stillpiercer - "Stillpiercer" (https://skfb.ly/6xRIV) by Artem Goyko is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).
Warhammer 40K Lasgun - "WARHAMMER 40K LASGUN" (https://skfb.ly/pHAYC) by leoxx300 is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).