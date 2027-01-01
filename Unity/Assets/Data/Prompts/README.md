# Prompts

Every text the game sends to a model is a file here. An edited file is used by the next call; no code
change or restart is needed.

| File | Used for |
| --- | --- |
| `npc/talk` + `.tools` | A character answers the player |
| `npc/greeting` | What the player says when starting a talk |
| `npc/decide` + `.words` | What an NPC or monster knows when it decides what to do next, every few seconds (the fast decision model, not Qwen4). `.words.json` has the question, the options and the short texts the situation is put together from |
| `npc/approach` | An NPC walks up to the player and speaks first |
| `npc/chat` + `.schema` | Two NPCs talk with each other |
| `narrator/action` + `.tools` | The player types a free action |
| `director/beat` + `.tools` | The world reacts to what the player did |
| `god/command` + `.tools` | God Mode |
| `world/foundation`, `world/region` + `.schema`, `_retry` | New world, the people and the story of a place |
| `world/map`, `world/area`, `world/place`, `map_retry` | The maps: world (15 km), area (1.5 km), place (150 m) with its assets and the brief Qwen4 writes for itself |
| `world/build` | Qwen4 builds a place from its assets with commands, step by step |
| `world/heavens`, `heavens_retry` | The sky of a world: suns, moons, planets, stars and night |
| `interview/turn` + `.tools`, `questions.json` | The interview before a new game |
| `storyteller/wake` | Loads the language model back after picture and 3D work |
| `text/shorten` | Makes the short versions |
| `image/art_style` | Qwen4 decides once per world how all its pictures are drawn |
| `image/object`, `character`, `creature` | Pictures the 3D models are made from; `object` is every item and thing. At most 77 word pieces reach the picture model |
| `image/menu_look` | Qwen4 says what a menu frame of this world is made of (`self.appearance` of the next two) |
| `image/menu_panel`, `image/menu_button` | The frames of the menus, once per world. The drawn shape they start from is in `orchestrator/visual_workers/menu_frames.py` |

The words for the `size` and `weight` of a new item in `world/region.schema` and `god/command.tools` must be the
ones in `Scripts/Rpg/RpgModels.cs` (`ItemSize`, `ItemWeight`); a test checks it. `Scripts/Rpg/ItemMeasures.cs`
turns them into bag squares and kilos.

The service's own texts are in `orchestrator/orchestrator/prompts/`.

## How a file works

- `# system`, `# user`, `# assistant` start a chat message. `# history` is where the latest turns go.
  `# text` and `# negative` are plain texts (pictures, greeting).
- `{name}` is replaced by a value. An unknown name is an error; a test checks every file.
- A line is left out when **all** its placeholders are empty, so give a value that may be empty its own
  line. There is no `if` or loop; lists arrive as finished text that starts on a new line.
- Keep text that never changes at the top and changing values below `# history`: the model then reuses
  what it already read and answers faster.
- Changing the `# text` part of an `image/*` file makes all pictures and 3D models new, also in old saves.

## Values

Read from the save when used (`Scripts/Rpg/GameStore.cs`).

| Name | Meaning |
| --- | --- |
| `player.name`, `player.concept`, `player.items` | The player this is about: who talks, acts or is walked up to. With friends in the game it is not always the same one, so write `{player.name}`, not "the player" |
| `player.story` | Why the player is here and what they carry. Characters do not know it: not for `npc/*` |
| `players.names` | Everybody who plays now: "Aldric and Mira" |
| `players.about` | The same as a list, with who they are and why they are here. Only for texts characters do not read |
| `players.others` | The others who play now, and where they are; empty when alone |
| `companion.name` | The narrator's name |
| `date` | Date and time in the game (`../World.json` sets how many real minutes a day has) |
| `world.style` | The requested world in the player's words |
| `world.style.long` | What exists in this world and looks how, in a paragraph. For texts, never for pictures |
| `world.art_style` | How its pictures are drawn, in a few words. Only for `image/*` |
| `world.tone`, `world.skills`, `world.survival_pool`, `world.visited` | Tone, rules, visited places |
| `story.premise` | The plot hook everyone knows |
| `story.short` | Short version of the story so far (older part) |
| `story.recent` | What happened since then, one line each, without dice and God Mode edits |
| `story.revealed` | Everything the player experienced, in full |
| `story.situations` | Open situations the player knows |
| `story.hidden` | Created in the background, not yet told. Only for `director/*` and `world/region` |
| `region.name`, `.summary`, `.characters`, `.props`, `.items` | Where the player is |

`self.*` is the character the prompt is about: `name`, `role`, `description`, `personality`, `goals`,
`mood`, `inventory`, `relationships`, `nearby`, `region.name`, `region.summary`, `memories.summary`,
`memories.recent`, `conversation.summary` (with this player), `talks.others` (with other players; empty when there are none). For pictures it is the thing shown: `name`, `appearance`.

Some files get extra values from their caller: `npc.*` (what an NPC sees, does and noticed just now), `other.*` (whom it talks with), `input`, `events.new`, `god.world`, `area.*`, `place.*`, `builder.notes`, `world.heavens`, `retry`,
`recorded`, `missing`, `question`, `opening`, `text`, `words`.

Memories, events and the player's lines in `# history` start with a mark made by the game, for example
`Day 3, 14:05, Old Mill`.

## Language and kinds of text

Players need not be native speakers. Every prompt that writes text for them asks for everyday words, complete sentences
and one thought per sentence, and gives a long thought more sentences instead of pressing it together. Length limits in
the `.schema` and `.tools` files leave room for that; do not lower them to make texts shorter.

Each text has one job, named at the start of its field description:

| Kind | Fields | Tells |
| --- | --- | --- |
| Story | `premise`, `hidden_story`, `situation` | What happened, in order, who did it and why |
| Background | `player_story` | Who the player character is and why they are here |
| Description | `style_long`, `opening_area_brief`, `summary`, things and items | What something is and looks like, no events |
| Goal | `goal` | What somebody wants, and why |
| Summary | `text/shorten` | What happened, shorter, nothing new |

`ideas` in `world/foundation.schema` and `plan` in `world/region.schema` are notes the model writes for itself: it finds four
different stories before it tells one, and decides what really happened before it writes about it. The game does not
read them. If stories resemble each other, change how ideas are chosen; do not forbid single motifs.

## No hints about content

The `world/*` map and building files explain forms, measures, limits and a way of working. They never say what a
place, an area or a world should contain, how many buildings it has or what stands beside what: that is only
Qwen4's decision. It writes its own instructions instead: `brief` for one place (it may rewrite it while it builds)
and `builder.notes`, which it rewrites after every place and gets again for the next one.

## What is saved

Full texts are never shortened or deleted in a save; a short version is stored beside them:
`conversations/*.ndjson` (every word with each character, the narrator, God Mode and the interview),
`knowledge/*.ndjson`, `summaries.json` (the short versions of both), `events/`, `story.json` (hidden story, story so far), `removed.ndjson` (used up or
deleted things). Every line of a talk has its game time and place. The game saves after every action, and
writes only what changed: new lines are added to the `.ndjson` lists (`SaveFiles`). Where people are is saved
every few seconds. A restore point (`snapshots/`, a full copy) is made for a new world, on arrival, after a rest, when saving by hand
and when leaving; none is ever deleted. Earlier texts of a situation stay inside the situation.
