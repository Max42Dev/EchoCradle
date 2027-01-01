# Sharing AI work between players' PCs

**Summary:** In a multiplayer game every player's PC runs a ModelOrchestrator. The host's orchestrator
gives jobs (texts, pictures, 3D models, animations) to the other PCs, so worlds load faster and the
language model is free more often.

**Status:** the sharing works between two orchestrators on one PC, tested with stand-in models only
(no graphics card). Not done: real models, two real PCs, encryption, and the multiplayer game itself.
The owner's [decisions](#decisions) of 2027-01-01 are written down but **not built yet**. Where they differ
from what is built, the text says so.
**Written:** 2027-01-01
**Related:** [modelorchestrator.md](modelorchestrator.md),
[service and scheduler](../../docs/ORCHESTRATOR_SERVICE.md#job-graphs-priorities-and-scheduling-implemented-2026-11-29)

*Host* = the PC of the player who opened the game. *Helper* or *peer* = any other player's PC.

## What it brings

Measured in the service logs of two world creations on one PC (NVIDIA L4, 22.5 GiB):

| World creation | Qwen4 writes the world | Pictures, 3D, animation | Together |
| --- | --- | --- | --- |
| A, 2026-12-31 23:13 (13 things, 3 animated) | 504 s | 675 s | 19.7 min |
| B, 2027-01-01 15:25 (10 things, 3 animated) | 490 s | 503 s | 16.6 min |

A small simulation with the logged run times gives the second part on several equal PCs. For one PC
it gives 674 s and 509 s, close to what was logged. It is an estimate, not a test:

| PCs | Second part, A / B | Whole loading, A / B | Saved |
| --- | --- | --- | --- |
| 1 | 674 / 509 s | 19.6 / 16.7 min | |
| 2 | 474 / 346 s | 16.3 / 13.9 min | about 17 % |
| 3 | 409 / 306 s | 15.2 / 13.3 min | about 21 % |
| 4 to 8 | 409 / 306 s | same as 3 | no more |

Two things stop it from getting faster:

1. **Writing is one chain.** World map, area map, place map, building steps and inhabitants each need
   the answer before them. More PCs do not shorten that.
2. **One character is one chain.** Picture, 3D model, animation take 5 to 7 minutes in a row. The logged
   times were measured while jobs shared one GPU, so a PC with only one character may be faster.

**The larger saving is in the game, not in the orchestrator:** today all 3D work starts only after the
last text. The inhabitants are written last, after the building steps. That request uses only one thing
from the building steps: which buildings were placed. If it used the buildings planned in the place map
instead, the inhabitants could be written right after that map, and their models could be made while
Qwen4 still builds. For A that is roughly 12 instead of 20 minutes with a helper (rough estimate). On one
PC the two compete for memory. So the order must depend on the PCs: see
[The whole job list first](#the-whole-job-list-first-decided-not-built).

**During play** sharing helps more than the table shows:

- 3D work pushes Qwen4 out of the host's memory less often. Loading it again took 30 to 80 s in the
  recent logs, and 200 to 300 s on a slow disk.
- Two PCs can hold Qwen4, so NPC talks and world writing no longer wait for each other.
- Neighbouring places get ready in the background. On a 30.8 GB PC their 3D models currently wait
  for memory as long as Qwen4 is loaded.

## How it works

```text
Host PC                                             Helper PC
 Game ──► Orchestrator ── job, input file ──►  Orchestrator (the same program)
  ▲         one queue   ◄── text, file ──────    its own queue, memory rules, models
  │            ▲        ◄── tool call ───────
  └─ tool call ┘        ─── tool result ────►
```

1. **No new protocol.** The host's orchestrator is an ordinary client of the other one. It uses the same
   API and the same `ServiceClient` as the game and the experiments.
2. **The game notices nothing.** It sends its jobs to its own orchestrator as before. Results, also those
   from other PCs, are fetched there.
3. **Every job carries all it needs:** the whole conversation, pictures, the input model. A helper keeps
   nothing, so any helper can run the next job.
4. **A job travels one step at most** (`local_only`), also when two PCs help each other.

### Who gets a job

The order stays as it is (priority, then longest remaining chain). New is only the choice of the PC:

- The PC that is expected to **finish first**: the learned run time of this kind of job there, times the
  jobs already running there, plus loading the model if it is not loaded.
- A **conversation stays on its PC**, because that PC still has the text in its cache. If its model was
  unloaded meanwhile, the conversation may move.
- The last Qwen4 place of each PC stays free for a player, as today.
- A helper gets only kinds of work for which it has **the same model** as the host. So everything in a
  world has the same style.
- Without helpers everything behaves as before.

There are no settings for this.

### What may run where

| Work | Where |
| --- | --- |
| Pictures, 3D models, animation | any PC |
| World writing, NPC talks, narrator, with or without tools | any PC that has Qwen4 |
| Quick decisions of NPCs (System 1) | host: they take 130 ms, and the host runs the world |
| Speech to text, voices | each player's own PC |

### The language model on another PC, and its tool calls

This is not a problem, because **the model never changes the world itself**. It only writes "call
`give_item` with `sword`". The game checks that and does it. This is the usual way for tool calls
everywhere ([explanation](https://www.martinfowler.com/articles/function-call-LLM.html)), and the game
works like this already.

1. The helper's Qwen4 asks for a tool.
2. The helper's orchestrator sends the call to the host's orchestrator, as to any client.
3. The host's orchestrator passes it to the host's game, as if the model ran there.
4. The game does it or refuses it. The answer goes back the same way.

So there is one world, on the host, wherever the model runs. The world can change while a model thinks.
That is so in single player too, and the game already handles it by checking each call when it arrives.

If a helper disappears **after** the game has run a tool or shown text, the job is not repeated, because
the sword would be given twice. Today the game then uses a scripted answer. Decided instead: another PC
continues the same turn, see [No scripted NPC answers](#no-scripted-npc-answers-decided-not-built).

### When something goes wrong

| Case | What happens |
| --- | --- |
| Helper leaves, crashes or is silent for 10 s | its jobs go back to their old place in the queue |
| Helper does not start a job within 15 s | the job is taken back if another PC can do it |
| A job fails on a helper | another PC tries it; the failed one does not get it again |
| The mistake is in the job itself (too long, invalid) | it fails at once |
| The game cancels a job | it is cancelled on the helper too |
| The host's service is gone | the helper cancels its jobs after 60 s |

## Ready-made solutions

| Tool | What it does | For us |
| --- | --- | --- |
| [AI Horde](https://github.com/Haidra-Org/horde-worker-reGen) | one queue, volunteers' PCs fetch jobs | same idea; made for public servers and its own models |
| [Paddler](https://github.com/distantmagic/paddler), [Olla](https://github.com/asya-ai/olla) | share language model requests between servers | text only; they know nothing of our 3D chains and memory rules |
| [Ray](https://discuss.ray.io/t/ray-core-x-windows-support/7877) | runs Python programs on many PCs | several Windows PCs were called untested there (an older post) |

None of them fits pictures, 3D, text and the memory rules together. Our orchestrator already had the hard
parts (queue, order, memory, files, tool calls), so the new part is one file of about 400 lines.

## How game data is synchronised

This needs nothing of our own either. It is a separate step and is not built yet.

**The standard way: the host is always right.** The host's game runs the world. The other players send
what they want to do, the host decides, and everybody receives the result.

| Data | How | Example |
| --- | --- | --- |
| State that lasts | copied automatically; who joins later gets the current value | position, health, door open |
| Things that happen once | message to everybody | a blow, a sound, a spoken line |
| The world when somebody joins | the save files | places, characters, story so far |
| Made models and pictures | sent once in pieces, recognised by their SHA-256, then kept on that PC | 0.7 MB per model |

**Ready-made for Unity:** [Netcode for GameObjects](https://docs.unity3d.com/Packages/com.unity.netcode.gameobjects@2.8/manual/learn/rpcvnetvar.html)
by Unity has the first two built in and a
[hook for joining players](https://docs.unity3d.com/Packages/com.unity.netcode.gameobjects@2.8/manual/components/core/networkbehaviour-synchronize.html).
Unity [recommends it for small co-op games](https://unity.com/blog/games/how-to-choose-the-right-netcode-for-your-game).
[Mirror](https://github.com/MirrorNetworking/Mirror) is the free alternative (MIT licence). Large files
[must be cut into pieces](https://discussions.unity.com/t/max-payload-size-unity-transport/886535/2) in any case.

Models are made once and sent, never made again on each PC: the same seed can look slightly different on
another graphics card.

## What is built

| File | Part |
| --- | --- |
| `orchestrator/peers.py` (new) | connection to other orchestrators; runs one job there |
| `scheduler.py` | chooses the PC for each job |
| `service.py` | `POST /v1/peers`, `DELETE /v1/peers/{name}`, list in `/v1/capabilities`; each job tells its `place` |
| `timeline.py` | shows `@127.0.0.1:5012` behind jobs that ran elsewhere |
| `tests/placeholder_service.py`, `tests/test_peers.py` (new) | two real service processes with stand-in models |
| `Npc.json`: `decisionsAtOnce` 4, `talksAtOnce` 2 | several NPCs ask at the same time; before, one after the other |

The decision model still answers one question at a time (about 130 ms each), so four NPCs wait about half a
second together. Letting it answer several at once needs more graphics memory and must be measured first.

**Try it with stand-in models** (from `orchestrator/`, each in its own terminal):

```powershell
../.venv/Scripts/python.exe tests/placeholder_service.py --port 5011 --store-root $env:TEMP/store-a
```

```powershell
../.venv/Scripts/python.exe tests/placeholder_service.py --port 5012 --store-root $env:TEMP/store-b
```

Then let 5012 help 5011:

```powershell
../.venv/Scripts/python.exe -c "import httpx; from orchestrator.service_token import read_token as t; print(httpx.post('http://127.0.0.1:5011/v1/peers', json={'port': 5012}, headers={'Authorization': 'Bearer ' + t(5011)}, trust_env=False).json())"
```

Two *real* orchestrators on one PC would need two copies of the models and twice the memory. That makes no sense on
this PC.

## The whole job list first (decided, not built)

Today the game decides the order: it writes all texts, then sends the pictures and 3D models as one batch.
The orchestrator cannot plan ahead, because it does not know what comes later.

**Decided:** the game first hands over all its tasks and what each one needs, then says "go". The
orchestrator decides the order, the PC and the models to load.

1. **The game lists only real dependencies.** The inhabitants need the place map, not the finished
   buildings. The building steps need the place map too. Neither waits for the other.
2. **A task can depend on the answer of another one.** The picture of an inhabitant depends on the text job
   that describes it. It is in the list from the start, but runs only when that answer is there. The answer
   is then turned into the input of the picture job. The game does this step, because it checks the
   answer and knows how to build the picture's prompt.
3. **Unknown numbers are estimates,** for example "1 to 2 people and one opponent" or "up to 12 building
   steps". The list is corrected as soon as the real number is known.
4. **"Go" does not close the list.** What the player does, for example talking to somebody, is added at any
   time and comes first, as today.
5. **The plan is made again** when a task ends, a PC joins or leaves, or the free memory changes.

The game sends the same list on every PC. It does not know how much memory or how many PCs there are.
What the orchestrator would typically make of it:

| PCs | Likely plan |
| --- | --- |
| One, Qwen4 and the 3D models do not fit together | all texts first, then unload Qwen4 once, then pictures and 3D (as today) |
| One, everything fits together | 3D of the inhabitants starts while Qwen4 still builds |
| Two | one keeps Qwen4, the other makes pictures and 3D from the first description on |
| Three or more | each keeps its models: one writes, one makes pictures, the others make 3D and animations |

These are examples, not fixed rules. **Best** means: the player can start as early as possible. The planner
needs what the scheduler already learns (run time of each kind of job on each PC) and also the real
loading times. Planning by "longest remaining chain" and "PC that finishes first" is a well-known method
for unequal computers (HEFT) and is what the scheduler already does for the jobs it knows.

To check when it is built: if a planned building cannot be placed, no inhabitant may talk about it. A batch
holds at most 32 jobs today, which is too few for a whole world.

## PCs with only some models (decided, not built)

- A PC may take part with only some models, for example only pictures or only 3D. Today a service starts
  only with a complete set.
- **Unloading is avoided.** A job goes to a PC that has the model loaded. Unloading counts with its full
  price: loading the other model now and this one again later. Today the scheduler counts a fixed 30 s and
  may unload Qwen4 in the loading screen although a helper could do the job a little later.
- Together the PCs need every kind of model. If the only PC with Qwen4 leaves, another one loads it.
- With one or two PCs some unloading remains.

All PCs share the work while everybody plays, the host too. In the loading screen a PC may use all its
memory; during play only what its own game leaves free. A faster PC does more jobs.

## No scripted NPC answers (decided, not built)

NPCs say only what the language model wrote. Today a scripted text appears when the model fails or is
missing (`BuildFallbackNpcReply` in `GameplayAgentService`).

| Case | Instead |
| --- | --- |
| The model is busy or still loading | the NPC visibly thinks; the player can wait or walk away |
| The PC that was writing the answer leaves | another PC writes it |
| That PC leaves after a tool has run | another PC continues the turn with the tool's result. The tool does not run again. |
| No PC can answer | the NPC says nothing, and the game shows that the language model is not available |

The quick decisions (System 1) **stay as they are**: the small decision model chooses what an NPC does next.
Only its stand-in is in question: when that model does not answer, a fixed rule in the code chooses instead
(`NpcChoice.Scripted`).

Golden Rule 6 asks for "scripted fallbacks" and must be changed for NPCs when this is built.

## Connection over the internet (decided, not built)

- Players connect with **IP and port**, at home and over the internet.
- **The friends connect to the host,** and the host sends jobs through that connection. So only the host opens
  a port. What is built works the other way round (the host calls the helper) and must be turned.
- **Safe:** encrypted with TLS. Together with IP and port the host passes on a secret code and the
  fingerprint of its certificate, as one line to copy. Without the code nobody gets in, because strangers
  scan the internet for open ports.
- That port knows only jobs, files and tool calls. The port for the own game stays closed to the outside.
- Some internet providers do not allow open ports. Those players need a VPN or a relay service, later.

**Known risk, accepted for now:** Dust's programs run unchecked. A malicious host could send a picture made to
trick Dust into writing harmful code on a friend's PC. The owner decided: no checking of these programs yet.

## Next steps

Not started. The owner gives the go-ahead.

1. **PCs with only some models, and avoid unloading.**
2. **The whole job list first,** with the inhabitants right after the place map. Helps single player too where
   the memory is large enough. Done when the same list gives a different, sensible plan for one small PC, one
   large PC and two PCs, tested with stand-in models.
3. **No scripted NPC answers.**
4. **Connection over the internet.**
5. **Real test on two PCs** (later: there is no second PC for now, so until then only stand-in models).
   The same world alone and with a helper. Done when the 3D part is at least
   25 % shorter and pulling the network cable in the middle still gives a complete world.
6. **During play.** Done when nobody's game stutters and nobody's speech is slower.
7. **The multiplayer game** with Netcode for GameObjects. The game then also opens and closes the
   connection between the orchestrators.

## Decisions

Made by the owner on 2027-01-01:

| # | Question | Decision |
| --- | --- | --- |
| 1 | Home network or internet? | Both. For now with IP and port, and it must be safe. |
| 2 | May other players' PCs see prompts and the hidden story? | Yes, cheating is fine. The game itself shows it only in god mode. |
| 3 | Who shares the load? | Everybody, the host too, also while playing. |
| 4 | Write the inhabitants earlier? | Yes, when it is the best order for the PCs and memory at hand. The orchestrator decides that. |
| 5 | How does it know? | The game hands over all tasks and dependencies first, then says "go". |
| 6 | Golden Rule 1, "Everything runs locally"? | Other players' PCs count as local. |
| 7 | PCs that cannot load every model? | Welcome. Unloading is avoided, and PCs may specialise. |
| 8 | Scripted answers of NPCs? | None. |
| 9 | Check Dust's programs before they run? | Not yet. |
| 10 | Real test on two PCs? | Not yet, no second PC can be rented. |

Open:

| # | Question | Recommendation |
| --- | --- | --- |
| 1 | The decision model does not answer: may a fixed rule choose for the NPC? | No: the NPC goes on with what it is doing. The decision model itself stays. |
| 2 | Do scripted texts of the narrator, god mode and the interview go too? | Yes, with a clear message and "try again" instead. |
