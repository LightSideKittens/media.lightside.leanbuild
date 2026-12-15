### LightSide Lean {{version}} — build size and package patches

Package `media.lightside.lean`, files at `{{root}}`; every setting, its saving and its cost are in `{{root}}/README.md`.

- Project Settings > LightSide > Lean holds Strip UI Toolkit, Strip Managed Symbols, Trim LightSide Code and package patches. The settings live in `ProjectSettings/LightSideLean.asset`, which must be committed: a build machine without it builds at full size without a warning.
- With Strip UI Toolkit on, players cannot use UI Toolkit: player code that touches it fails to compile, which is the intended list of work, and a `UIDocument` in a scene draws nothing. Lean owns the `LIGHTSIDE_NO_UITOOLKIT` scripting define while the setting is on; do not add or remove it by hand.
- With Trim LightSide Code on, a LightSide type a player meets only inside a plain AssetBundle is stripped unless a `link.xml` keeps it.
- A fix to a file inside another package's folder is lost when Unity re-resolves packages. Keep it as a Lean patch: edit the file in place, drag it onto Build Patches (applied only while a player builds) or Permanent Patches on the settings page, then press `↺` to restore the package. The archives live in `ProjectSettings/LightSideLeanPatches` and `ProjectSettings/LightSideLeanPermanentPatches` and belong in version control. Embedded and local packages are edited directly instead.
