# Generated GLB import (Built-in Render Pipeline, Unity 6)

Runtime assembly `EchoCradle.CharacterPreview` (the name predates its current use):
importing generated, self-contained GLB 2.0 models with glTFast. The game's
`SceneAssetLibrary` uses it for every generated scene asset.

- `EmbeddedGlbImport`: container validation (rejects external file/network
  resources), `LoadAsync` (legacy animation import) and `InstantiateAsync`
  (meshes only, plus legacy `Animation` when requested; no lights, cameras or
  colliders). `EmbeddedOnlyDownloadProvider` refuses any non-embedded resource.
- `GlbTemplate`: one decoded GLB under an inactive holder; `Spawn` clones it
  synchronously and clones share its meshes, materials, textures and animation
  clips. `includeAnimation: true` keeps the clips of a rigged character (Idle /
  Walk / Run / Jump / Attack from `animate_3d`) and measures skinned meshes in
  bind pose. Dispose only after every clone is gone.

Call everything on Unity's main thread and await the tasks normally.

## Verified dependency (2026-10-24)

- Official anonymous registry: <https://packages.unity.com/com.unity.cloud.gltfast>
- Exact pin: **com.unity.cloud.gltfast 6.20.0**, registry minimum Unity **6000.0**;
  project version **6000.6.3f1**.
- Apache-2.0 license (commercial/worldwide grant; retain license/notices):
  <https://docs.unity3d.com/Packages/com.unity.cloud.gltfast@6.20/license/LICENSE.html>.
  No cloud AI, accounts, model downloads, Draco/KTX or ShaderGraph added.
- Required transitive registry dependencies: Burst 1.8.30, Collections 2.6.8,
  Mathematics 1.3.3, JSONSerialize and UnityWebRequest modules.
- Explicit built-in modules: Animation, ImageConversion, UnityWebRequestTexture
  (for glTFast's embedded PNG/JPEG texture loader).

Resources contains three placeholder materials referencing the exact package
Built-in shader GUIDs so the shader assets are included in players. They retain
base variants, **not every possible runtime keyword combination**. Before shipping
arbitrary normal/alpha/UV-transform material combinations, capture their shader
variants and include a ShaderVariantCollection per the official setup guide.
