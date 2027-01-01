# Multiplayer: one world, shared AI work

**Summary:** Several players walk in one world. Every player's PC runs a ModelOrchestrator, and the host's
orchestrator gives jobs (texts, pictures, 3D models, animations) to the PC that fits best.

**Status:** built. Tested on one PC only: two games in one world, the host with the real models and
the friend with stand-in models. See [What was tested](#what-was-tested). Not tested: two real PCs, the
internet, more than one friend with real games.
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

**The larger saving is in the game, not in the orchestrator:** before, all 3D work started only after the
last text, and the inhabitants were written last, after the building steps. Now they are written right after
the place map, and models may be made while Qwen4 still builds. For A that is roughly 12 instead of 20
minutes with a helper (rough estimate, not measured). On one PC the two compete for memory. So the order
depends on the PCs: see [The whole job list first](#the-whole-job-list-first).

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
the sword would be given twice. The player then gets a clear message and can try again, see
[No scripted answers](#no-scripted-answers).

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

**The standard way: the host is always right.** The host's game runs the world. The other players send
what they want to do, the host decides, and everybody receives the result.

| Data | How | Example |
| --- | --- | --- |
| State that lasts | copied automatically; who joins later gets the current value | position, health, door open |
| Things that happen once | message to everybody | a blow, a sound, a spoken line |
| The world when somebody joins | the save files | places, characters, story so far |
| Made models and pictures | sent once in pieces, recognised by their SHA-256, then kept on that PC | 0.7 MB per model |

The connection itself is [Netcode for GameObjects](https://docs.unity3d.com/Packages/com.unity.netcode.gameobjects@2.8/manual/learn/rpcvnetvar.html)
on Unity Transport. Unity [recommends it for small co-op games](https://unity.com/blog/games/how-to-choose-the-right-netcode-for-your-game).
We use it only for connections and messages. Its automatic copying of values works on Unity objects, but our
world is plain data that is saved and generated, so that part is our own (`Assets/Scripts/Rpg/Multiplayer/`).

| Part | File |
| --- | --- |
| What a player does is a command; the host carries it out | `PlayerCommand`, `WorldActions` |
| The host's side: friends, changes of the world, files | `HostSession` |
| A friend's side: a copy of the world in memory, nothing is saved there | `FriendSession` |
| Movement, 10 times per second | `MotionFrame` |
| Big things in pieces, urgent ones first | `GameStream` |

- **Who moves the people of a place?** The PC of one player who is there. The others show the same.
- **Who is "the player" in a prompt?** The one who acts or talks. Prompts use names. An NPC remembers what
  other players told it, and keeps the conversations apart.
- **Characters stay.** Who comes back with the same name gets the same character, bag and place.

Models are made once and sent, never made again on each PC: the same seed can look slightly different on
another graphics card.

## The whole job list first

The game hands over its tasks and what each one needs (`POST /v1/plans`), then starts. The orchestrator
decides the order, the PC and the models to load.

1. **Only real dependencies.** The inhabitants need the place map, not the finished buildings. So they are
   requested beside the building steps. If one of them talks about a building that found no room, they are
   written again.
2. **A task can depend on an answer.** The picture of an inhabitant depends on the text that describes it. It
   is in the list from the start, and the game submits the job when the answer is there.
3. **Unknown numbers are estimates** and are corrected when the real number is known.
4. What the player does comes at any time and goes first.
5. Up to four unwritten places around the player are announced too.

The game sends the same list on every PC. It does not know how much memory or how many PCs there are.
What the orchestrator would typically make of it:

| PCs | Likely plan |
| --- | --- |
| One, Qwen4 and the 3D models do not fit together | all texts first, then unload Qwen4 once, then pictures and 3D |
| One, everything fits together | 3D starts while Qwen4 still builds |
| Two | one keeps Qwen4, the other makes pictures and 3D from the first description on |
| Three or more | each keeps its models: one writes, one makes pictures, the others make 3D and animations |

These are examples, not fixed rules.

## PCs with only some models

- A PC may take part with only some models, for example only pictures or only 3D.
- **Unloading is avoided.** It counts with its full price: loading the other model now and this one again
  later. So a job rather waits a little for a PC that has the model, and the PCs specialise by themselves.
- Together the PCs need every kind of model.

## No scripted answers

NPCs, narrator, god mode and the interview say only what a model wrote. If no model answers, the game says
so ("Model not found", "Try again") and puts the player's text back into the input line. The small decision
model (System 1) stays. If it does not answer, the NPC goes on with what it is doing.

## Connection over the internet

- Friends connect **to the host** with address and port. Only the host opens one port, standard 5020. Jobs,
  files and the game all go through it.
- **Safe:** TLS 1.3 with a secret code. The invitation is one line with address, port and code. Without the
  code nobody gets in.
- That port knows only jobs, files and the game. The port of the own game stays closed to the outside.
- **At home:** Windows asks once whether the orchestrator (Python) may be reached from the network. Allow it for
  private networks. The invitation already has the home address.
- **Over the internet:** the host forwards the port (TCP 5020) in the router to the own PC and gives friends the
  public address instead of the home address. Some providers do not allow that; then a VPN is needed.

**Known risk, accepted for now:** Dust's programs run unchecked. A malicious host could send a picture made to
trick Dust into writing harmful code on a friend's PC.

## Play together

Host: load a world, press **F6**, open it to friends, send them the invitation. Friend: **Join a friend's game**
in the main menu, paste the invitation, choose a name and a character.

**Two games on one PC** need two orchestrators, because each one has one role. The second one can be a
stand-in without models (from `orchestrator/`, each in its own terminal):

```powershell
../.venv/Scripts/python.exe -m orchestrator.service --standalone --port 5010 --config-path ../Unity/Assets/Data/OrchestratorGame.json
```

```powershell
../.venv/Scripts/python.exe tests/placeholder_service.py --port 5011 --store-root $env:TEMP/store-friend
```

Then start the game twice, with `--orchestrator 127.0.0.1:5010` and `--orchestrator 127.0.0.1:5011`.

`--multiplayer-smoke host|friend` plays a short automatic check (`MultiplayerSmokeDriver.cs`).

## What was tested

On 2027-01-01, everything on one PC:

- **Automatic tests** of the game and of the orchestrator, among them two orchestrators that share work through the
  encrypted port (wrong code, lost connection, a PC that leaves in the middle, tools that never run twice).
- **Two real games in one world**, through the encrypted port: both players see each other walk, text arrives, the friend
  picks up an item and owns it, an NPC answers the friend by name, the friend leaves while the host still makes
  models for them, and the character stays in the world. The host had the real models.
- **Two real orchestrators**, the second without a language model: pictures and 3D models of the friend's place were
  given to it, text was not.

Not tested, because it needs more PCs: the internet, a slow line, more than two real games at once, and how much time
sharing saves. On one graphics card an NPC's answer took about a minute while 3D models were being made; that says nothing about
two PCs. Shortly after loading, a game can pause for some seconds while it builds the neighbouring place; the host's game
does it at the same spot, so it does not come from playing together.

## Next steps

1. **Real test on two PCs** (there is no second PC for now). The same world alone and with a helper. Done when
   the 3D part is at least 25 % shorter and pulling the network cable in the middle still gives a complete world.
2. **During play:** nobody's game stutters and nobody's speech is slower.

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
| 11 | Scripted texts of the narrator, god mode and the interview? | None: a clear message and "try again". |
