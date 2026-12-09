# Kenshi40K

Kenshi40K gives handheld crossbows automatic fire at three shots per simulation second once aimed, a long red laser tracer and a custom shot sound. Stock ammunition, targeting and line-of-fire checks still apply. Effective Crossbows skill has a floor at the character's trained value, while bonuses can still raise it. This applies to NPCs as well as players. Very short flights can have no visible tracer. The shot sound uses the supplied short lasgun clip.

## Build and install

To build on GitHub, open **Actions → Build Kenshi40K → Run workflow**. Leave the version blank to use `mod/meitou.json`, or enter a three-part version for the package. Download `Kenshi40K-<version>.zip` from the run's **Artifacts** section and extract its `Kenshi40K` folder into Kenshi's `mods` folder.

### Local build

1. With the .NET 11 SDK, run `dotnet build -c Release`. The project uses the MeitouClient 0.27.0 reference package.
2. Create a folder named `Kenshi40K` inside Kenshi's `mods` folder. Copy `Kenshi40K.dll`, `Kenshi40K.mod`, `meitou.json` and `lasgun-shot.wav` from `bin/Release/net11.0` into that folder. The empty FCS data file lets the launcher recognize the code mod.
3. Enable Kenshi40K in Meitou Launcher and launch MeitouClient 0.27.0.

For a smoke test, equip a stock crossbow and its normal bolts, enable Ranged, and attack a target at medium range at normal game speed. Check the cadence with a clear line of fire and verify that running out of bolts stops fire. Compare the effective Crossbows skill with and without gear that penalizes it.
