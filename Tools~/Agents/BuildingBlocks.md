# LightSide Lean: building blocks for authors

Its members are internal and no other package sees them; it references no LightSide package.

| You need | Use | Contract to respect |
| --- | --- | --- |
| Validate and apply a patch archive | `PackagePatch.Read`, `CanPatch`, `Safe`, `Apply` | Request a snapshot only for the settings page. Temporary writes pass the build's undo callback. |
| Take an engine module out of a player | `ModuleInclusion` | |
