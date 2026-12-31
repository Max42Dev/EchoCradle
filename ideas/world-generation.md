# World generation: nested maps, landscape and structures

**Summary:** Qwen4 draws nested 10 x 10 maps (world, area, place) as plain text. Seeded code turns them
into ground, water, ways, bridges, buildings, surfaces and sky. Dust makes the things that stand
around. Nothing in it knows a setting: a river valley, a spaceport and an alien planet use the same code.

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

## 1. Who makes what

| Who | Creates |
| --- | --- |
| **Qwen4** | The maps: names, descriptions, heights, lines, buildings, surface recipes, sky colours. Then people and story |
| **Our code** (seeded) | Heights, rivers, ways, bridges, building shapes, surface textures, sky, positions, collision, repair of bad maps |
| **Dust** | Everything a map scatters (plants, rocks, crates) and single objects (well, statue) |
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
2. Fade into the area's height at the outer edge. A place never depends on whether its neighbour
   exists yet, and borders always fit.
3. Lines: `channel` lowers the ground, `path` smooths it. Rivers and ways of the area map cross places
   at points fixed by the area map. Where a way crosses a channel there is a bridge.
4. Level the building sites, fill basins and channels with liquid, scatter things, never on ways, in
   liquid or inside buildings.

Not possible with one height per point: caves, overhangs, floating islands.

## 4. Look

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

## 5. Walking and the background work

- The current place lies at the Unity origin. Crossing a border moves everything by 150 m in one
  frame; the player does not notice.
- One background loop serves the 8 squares. First all maps (about 20 s each), so the land appears early;
  then the models, places that only reuse known things first. It writes nothing while the player talks.
- Qwen4 stays loaded and gives graphics memory back step by step while models are made. If that is not
  enough, background models wait. When the player pushes against a closed border, that square comes first.
- A square opens when all of that is done. If its models fail twice, it opens without them.
- The player walks on the land, on bridges and into buildings, slower uphill and in deep water; cliffs
  and walls block.

**Reuse:** `WorldAtlas` keeps every scattered thing and surface with the square it first appeared in.
A new place is offered those that are close (chance falls with distance, zero far away) and Qwen4
takes what fits. A thing keeps its first square when it is used again, so nothing spreads endlessly.

## 6. LayerProcGen: tried and dropped

It orders the work of generators whose pieces need their neighbours' results. Version 0.5.0 does not
compile in Unity 6000.6, and our places do not need their neighbours (section 3, point 2), so a
simple background loop does the same job.

## 7. Open

- Compare recipe surfaces with pictures from the picture model; keep only the better method.
- Settlements are single buildings beside ways; there are no street networks yet.
- Nothing of the far land is visible.

## Sources

- [LayerProcGen](https://runevision.github.io/LayerProcGen/)
- [WorldClaw](https://huggingface.co/papers/2608.05248): blended regions with shape operators
- [Feature curves (Hnaidi et al.)](https://hal.archives-ouvertes.fr/hal-01381590): lines that shape terrain
- [mapgen4](https://www.redblobgames.com/maps/mapgen4): painted maps as input
- [Hex-tiling (Mikkelsen)](https://jcgt.org/published/0011/03/05/paper.pdf): tiling without repetition
