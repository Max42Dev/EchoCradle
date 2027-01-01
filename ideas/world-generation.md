# World generation: nested maps, landscape and structures

**Summary:** Qwen4 draws nested 10 x 10 maps (world, area, place) as plain text. Seeded code turns them
into ground, water, surfaces and sky. Qwen4 then builds every place itself: it writes a brief, gives the
positions of ways, buildings and things as commands, looks at a map from above and corrects. Dust makes
the things. Nothing in it knows a setting: a river valley, a spaceport and an alien planet use the same code.

**Status:** in the game (`Unity/Assets/Scripts/Rpg/World/`, `EchoCradleGameController.Places.cs`).

**Decided by the owner (2026-12-25):**

- Squares, nested maps.
- Distant land is not shown for now; fog hides it. World and area maps need no keywords.
- No gates: the player walks from place to place without a break.
- The 8 places around the player's place are generated in the background.
- A place cannot be entered until it is generated; a small debug message says so.
- Assets are stored by square position. A place may create new assets or reuse existing ones, and the
  closer an asset's square is, the more likely it is reused.
- People and story items are never reused.
- Where two surfaces meet at a border, they mix in an irregular strip about 10 m wide, painted once
  both places exist. Only the painting changes, not the ground's shape.

**Decided by the owner (2026-12-31):**

- An agent gives the positions; the program only checks and never moves a deliberate thing.
- Everything about the content comes from Qwen4: whether a place is empty land, a way or a village, what stands
  there and where. No hints in the prompts. General help is fine, and Qwen4 refines its own instructions.
- The place of the player is built completely, the neighbours in the background.

## 1. Who makes what

| Who | Creates |
| --- | --- |
| **Qwen4** | The maps: names, descriptions, heights, lines, surface recipes, sky colours, the list of assets with sizes. Its own brief for the place. Then the position of everything, step by step. Then people and story |
| **Our code** (seeded) | Heights, rivers, ways, bridges, building shapes, surface textures, sky, checking of positions, wild growth, collision, repair of bad maps |
| **Dust** | Every object of a place that is not a building |
| **TripoSG** | Creatures and people, as before |

## 2. The three maps

| Level | Whole map | One square | Made when | Prompt |
| --- | --- | --- | --- | --- |
| World | 15 km | 1.5 km | Once, at the start of a new game | `world/map` |
| Area | 1.5 km | 150 m | With the first place inside it | `world/area` |
| Place | 150 m | 15 m | When it becomes a neighbour of the player's place | `world/place` |

A **place** is what the save calls a region: it holds people, items and story. The story starts in the
middle of the world. Places where nobody lives (`people no` in the area map) get no people and no story.

Examples of all three forms: `Unity/Assets/Tests/Maps/` (`written*.txt` are real Qwen4 answers).
`GridMapReader` reads the text and repairs it: missing rows or letters, forgotten words, unknown
surfaces, values out of range. After two unreadable answers a neutral map from `Assets/Data/Maps/` is
used, turned by the seed. Maps are saved with the game and never asked for again.

## 3. From map to ground (`PlaceGroundBuilder`)

One height per metre, computed off the main thread, the same for the same maps and seed:

1. Blend the squares' heights with bent borders and add the noise of each `shape` word (flat, hills,
   rough, ridges, dunes, terraces, basin).
2. Fade into the border (`PlaceEdge`). The place that is written first decides its ten squares along each border
   (`WorldAtlas.Edges`, saved); both places compute land and liquid on it from that alone. So heights always fit, and a
   lake or a hill goes on across it with one water level. At the corners every border is the plain land of the area.
3. Lines: `channel` lowers the ground, `path` smooths it. Rivers and ways of the area map cross places
   at points fixed by the area map. Where a way crosses a channel there is a bridge.
4. Fill basins and channels with liquid. A basin is as deep as its height in the map says (-0.4 to wade, -2 to swim),
   and ground with a liquid always becomes a basin. A lake has one flat surface just below the lowest land it covers
   (`LiquidLevel`), or the level it has at a finished border; the land slopes gently to its shore (`Banks`).
5. What was built on it (section 4): paint areas and ways, level the ground under big things.

Not possible with one height per point: caves, overhangs, floating islands.

## 4. Building a place

`PlaceBuildingAgent` runs the talk, `PlacePlan` reads the commands, `PlaceBuilder` carries them out,
`PlaceCheck` names the problems, `PlaceTopView` draws the map.

1. With the map (`world/place`) Qwen4 writes a **brief**: instructions to itself for this one place.
2. It answers with commands (`world/build`), one step per answer: `way`, `area`, `put`, `row`, `fill`, `spread`,
   `move`, `remove`. Positions are metres in the place, or metres along a side of another thing ("hall 1 front").
3. The program answers: what was done, every problem (overlaps, on a way, a house in liquid, on a slope, floating, a door
   that is blocked or cannot be reached) and a picture from above. Nothing is moved; only `spread` finds its own positions.
   A thing that exists once needs no number, and a rectangle for `spread` may lie inside an area.
4. Qwen4 corrects, may rewrite its brief, and says `done` when it is satisfied, at most 12 steps.
5. With `done` it rewrites its **notes** about building in this world. The next place gets them.

The commands are saved with the map and repeated when the place is loaded: same commands, same place.
Qwen4 says how big an object is before its model exists; the model is fitted to that size later.

## 5. Look

- **Surfaces** are recipes from Qwen4: a base colour and 2-3 patterns (grains, pebbles, cracks, plates,
  bricks, strands, ripples, stains, scratches, cells, veins), each with size and colour. `SurfaceBaker`
  computes colour, bumps and shine from them; the ground shader turns and shifts the tiles so that the
  repetition does not show.
- **Buildings** (`BuildingBuilder`): footprint, floors, roof (gable, flat, dome, none), wall and roof
  surface, windows and a real door opening.
- **Liquids, sky, light and fog** come from colours in the place map.
- **Day and night**: the sky of a world (suns, moons, planets, stars, night colours) is written once by Qwen4 (`world/heavens`)
  and saved with the maps; a place only has its own air (noon colours, haze, clouds). Everything stands where the saved game
  time and the seed put it. Moon phases follow from the direction of the sun.
- **Shadows without flicker**: two lights fade into each other once per game minute; a light only moves while it is dark (`SkyView`).
- **Renderer**: Universal Render Pipeline, HDR, linear colours, 4x MSAA. `GraphicsSetup` writes the settings, so they
  are never set by hand. Fixed shaders draw everything; the local AI shapes the look only with data:

| Written by Qwen4 (all optional) | What the program makes of it |
| --- | --- |
| `sky:` wind, mist | waves, swaying grass and leaves; fog in the hollows with beams of sunlight (`Mist`) |
| `sky:` warm, vivid, contrast | colour grading of the picture (`SceneLook`) |
| `air:` what, colour, size, amount, moves, when, glow | up to 2600 specks around the viewer: fireflies, snow, ash (`AirMotes`) |
| surface: `grows` height, colours | blades drawn by the graphics card, bent by wind and feet (`PlaceGrowth`) |
| asset: `sways`, `light` colour and reach | movement in the wind; a lamp, the 12 nearest shine (`LampLights`); lit windows at night |
| shine, metal, glow of a sand3d material | surface and glow pictures in the GLB (`dust_build.py`) |

- **Always on**: soft corner shadows, bloom, waves with foam, light nets on the ground under water, reflections of what is
  on the screen, footprints in soft ground (`GroundTracks`).
- **Feel** (`EchoCradleGameController.Feel.cs`): a jump still works 0.12 s after the edge or before the landing, bodies give way
  on landings and blows, 0.07 s stop on a hit, the background gets soft while somebody talks with the player.
- **Tried and left out**: Unity's bounced light (Surface Cache GI) costs 1.1-1.4 ms at 1280x720 on an L4, needs a hidden compile
  switch and a "Meta" pass in every shader, and was hardly visible outdoors. Loose hair and cloth need extra bones that
  the rigging does not make.
- **Pictures without playing**: `WorldPreview.Run` (example maps) and `LookPreview.Run -save <folder> -out <folder>` (a saved world
  with its models, `-speed` measures).
- **Quick test worlds**: start the game with `--without-people`; nobody is invented, so no people texts and models are made.

## 6. Walking and the background work

- The current place lies at the Unity origin. Crossing a border moves everything by 150 m in one
  frame; the player does not notice.
- Three loops serve the 8 squares side by side, the nearest first: one shows what is finished, one invents and builds the
  next square, one makes models. Things come first for every square, because they fit beside Qwen4; people and creatures
  last, and while they only wait for memory they step aside for new things. Nothing is written while the player talks.
- Qwen4 stays loaded and gives graphics memory back step by step while models are made. If that is not
  enough, background models wait. When the player pushes against a closed border, that square comes first.
- A square opens when all of that is done. If its models fail twice, it opens without them.
- The player walks on the land, on bridges and into buildings, slower uphill and in deep water; cliffs
  and walls block.

**Neighbours** (`PlaceSurroundings`): a new square is shown the map of its area, the finished edges of its neighbours in its own
squares, and where their ways arrive. A finished square never changes, so the program makes
the new one fit: the ground of the neighbour reaches one to three squares into it, irregularly, so the landscape changes gradually (`WorldAtlas.ContinueEdges`); its ways
cross a finished border only where one arrives; and every arriving way goes on (`PlaceExits`). If Qwen4 does not
lead it on, the program lays a way around houses and liquids to the nearest way and saves it as one more step.
Toward squares that do not exist yet a way that ends less than 8 m from the border is led on to it.

**Reuse:** `WorldAtlas` keeps every thing, house and surface with the square it first appeared in.
A new place is offered those that are close (chance falls with distance, zero far away) and Qwen4
takes what fits. A thing keeps its first square when it is used again, so nothing spreads endlessly.

## 7. LayerProcGen: tried and dropped

It orders the work of generators whose pieces need their neighbours' results. Version 0.5.0 does not
compile in Unity 6000.6, and our places need of a neighbour only its saved edge (section 3, point 2), so
simple background loops do the same job.

## 8. Open

- Compare recipe surfaces with pictures from the picture model; keep only the better method.
- A place with many different new objects takes long, because every model does.
- Nothing of the far land is visible.

## Sources

- [LayerProcGen](https://runevision.github.io/LayerProcGen/)
- [WorldClaw](https://huggingface.co/papers/2608.05248): blended regions with shape operators
- [Feature curves (Hnaidi et al.)](https://hal.archives-ouvertes.fr/hal-01381590): lines that shape terrain
- [mapgen4](https://www.redblobgames.com/maps/mapgen4): painted maps as input
- [Hex-tiling (Mikkelsen)](https://jcgt.org/published/0011/03/05/paper.pdf): tiling without repetition
