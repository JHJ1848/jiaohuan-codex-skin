# Create a skin

A skin is a directory under `skins/`. Its folder name must match the lowercase `id` in `skin.json`. A renderer is a set of C# partial classes under `src/Renderers/`. Several skins can use the same renderer.

## Start with Ember

From the project root, choose a new unused ID and copy the example.

```powershell
Copy-Item -Recurse -LiteralPath .\skins\ember -Destination .\skins\cinder
```

Edit `skins/cinder/skin.json` in UTF-8.

```json
{
  "id": "cinder",
  "name": "Cinder",
  "renderer": "ember",
  "accent": "#F89E75"
}
```

- **id** names the skin directory and build output. Use lowercase ASCII letters, digits and hyphens, starting with a letter.
- **name** appears in tray labels and shortcuts. Use up to 24 letters, digits, spaces, underscores or hyphens.
- **renderer** selects the C# renderer compiled into this build.
- **accent** sets the quick-phrase menu accent. Ember's lightning and flame colors are controlled by the renderer.

Replace `oxide.png` with a transparent edge texture. Edit `theme.txt` for the optional Codex color preset. Keep `flame.bin.gz` unless you have a compatible replacement. It is a gzip-compressed, indexed 390-frame atlas, not a renamed video. The loader lives in `src/Renderers/ember/Fire.cs`.

```powershell
.\build.ps1 -Skin cinder -Test -Package
```

Run the generated portable launcher after exiting other overlays. Only one overlay can be active. The installer uses the existing CodexObsidian installation directory and refuses to overwrite different binaries. Use portable builds to compare skins.

## Change the rendering behavior

Copy `src/Renderers/ember/` to a new renderer directory, then update the manifest's `renderer` field. Keep the partial `Arc` methods used by `src/Overlay/` and the runtime asset filenames expected by the build. A new asset format requires corresponding loader and packaging changes. There is no runtime plugin loader.

## Local-only artwork

The default build excludes the optional animated backdrop. To test an existing compatible pack you have rights to use, place it under `local/<id>/reference.bin` and build with `-LocalArt -Test`. The loader expects 57 PNG frames at 512 × 512 in the format read by `src/Overlay/Backdrop.cs`. The local directory is ignored by Git. **Combining `-LocalArt` with `-Package` includes the artwork in a separate local ZIP.** Review its distribution rights before sharing.

Before submitting a skin, check scrolling, folder collapse, resizing, idle and busy transitions, and tray exit. Do not commit real conversation captures or personal settings.
