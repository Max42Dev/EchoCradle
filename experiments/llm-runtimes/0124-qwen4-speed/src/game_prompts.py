"""The game's own LLM calls (exp. 0124), rebuilt from the C# call sites.

Prompts, tools and schemas follow GameplayAgentService.cs (NPC chat, narrator) and
WorldGenerationCoordinator.cs (foundation, region); the world is a real save (theme
"Overgrown clockwork marsh kingdom", seed 4242). Tool results are canned, so every
configuration sees the same conversation up to what the model itself writes.
"""

from __future__ import annotations

import json
from typing import Any

THEME = "Overgrown clockwork marsh kingdom"
PREMISE = (
    "The marsh kingdom of Charnel Reach once ran on the Grand Escapement, a mile-wide tide-lock "
    "of brass paddles and peat-packed counterweights that kept the black water out of the "
    "gear-cities. Ninety years ago the Verdigris Creep began - a rust-blight that eats "
    "mainsprings, seizes escapements, and turns wind-up nobles into moss-choked statues")
SKILLS = ("Horological Field Repair", "Bog-Reading", "Springwork", "Salvage Haggle")


def _str(text: str, low: int, high: int, *enum: str) -> dict[str, Any]:
    out: dict[str, Any] = {"type": "string", "description": text, "minLength": low,
                           "maxLength": high}
    return {**out, "enum": list(enum)} if enum else out


def _int(text: str, low: int, high: int) -> dict[str, Any]:
    return {"type": "integer", "description": text, "minimum": low, "maximum": high}


def _bool(text: str) -> dict[str, Any]:
    return {"type": "boolean", "description": text}


def _obj(text: str | None, **props: dict[str, Any]) -> dict[str, Any]:
    out = {"type": "object", "additionalProperties": False, "required": list(props),
           "properties": props}
    return {**out, "description": text} if text else out


def _arr(text: str, item: dict[str, Any], low: int, high: int) -> dict[str, Any]:
    return {"type": "array", "description": text, "items": item, "minItems": low,
            "maxItems": high}


def _tool(name: str, text: str, **props: dict[str, Any]) -> dict[str, Any]:
    return {"type": "function", "function": {"name": name, "description": text,
                                             "parameters": _obj(None, **props)}}


NPC_TOOLS = [
    _tool("update_my_attitude",
          "Adjust your trust/mood toward the player and record what you remember.",
          mood=_str("Your updated mood word", 2, 32), trust_delta=_int("Trust change -2..+2", -2, 2),
          memory_note=_str("Subjective recollection of what happened", 4, 160)),
    _tool("resolve_parley", "Resolve a consequential negotiation, persuasion, or request via the "
          "game's 2d6 social check.",
          approach=_str("What the player is asking or proposing", 3, 80),
          difficulty=_int("Target 7 (easy), 10 (standard), or 13 (hard)", 7, 16)),
    _tool("give_item_to_player",
          "Hand one of YOUR inventory items to the player if genuinely convinced.",
          item_id=_str("ID of item in your inventory", 2, 64)),
    _tool("teach_skill", "Spend 2 world-hours instructing the player in a skill if friendly/willing.",
          skill_name=_str("Skill name or ID to teach", 2, 48)),
]
NARRATOR_TOOLS = [
    _tool("perform_skill_check", "Roll an authoritative 2d6 + attribute + skill check for an "
          "uncertain player action.",
          skill_id=_str("Applicable skill ID or name", 2, 48),
          difficulty=_int("Target 7, 10, 13, or 16", 7, 19),
          action_label=_str("Short description of the attempted action", 3, 80)),
    _tool("interact_prop", "Attempt an action on a prop in the current area.",
          prop_id=_str("Prop ID in current region", 2, 64)),
    _tool("pickup_item", "Pick up an unowned item in the current area.",
          item_id=_str("Item ID in current region", 2, 64)),
    _tool("attack_target", "Execute a tactical combat exchange against a character/monster.",
          target_id=_str("Target character/monster ID", 2, 64)),
    _tool("rest_camp", "Take a 30-minute rest or 8-hour full rest when the area is safe.",
          full_rest=_bool("True for 8h full rest, false for 30m short rest")),
]
#: Canned engine answers.
TOOL_RESULTS = {
    "update_my_attitude": {"ok": True, "mood": "warming"},
    "resolve_parley": {"ok": True, "band": "CleanSuccess",
                       "summary": "Parley: 2d6 (9) + 3 = 12 vs 10, clean success."},
    "give_item_to_player": {"ok": True, "message": "Handed over."},
    "teach_skill": {"ok": True, "message": "Two hours pass. Bog-Reading is now rank 1."},
    "perform_skill_check": {"ok": True, "band": "PartialSuccess",
                            "summary": "2d6 (6) + 3 = 9 vs 10: works, at a cost."},
    "interact_prop": {"ok": True, "summary": "The mechanism grinds a quarter turn and holds."},
    "pickup_item": {"ok": True, "summary": "Picked up."},
    "attack_target": {"ok": True, "summary": "Hit for 3; it strikes back for 1."},
    "rest_camp": {"ok": True, "summary": "30 minutes pass."},
}


def npc_messages(utterance: str, time: str, memories: list[str]) -> list[dict[str, Any]]:
    view = {
        "worldTheme": THEME, "worldPremise": PREMISE, "worldTime": time,
        "self": {"id": "npc.escapewright-odile-vane-tar", "name": "Escapewright Odile Vane-Tar",
                 "role": "Master clocksmith of the foothold, retired from the Third Lock",
                 "personality": ["Blunt", "hands stained green to the wrist",
                                 "missing two fingertips"],
                 "goals": ["Seeks the Lock-Warden's escapement key she lost when the water came"],
                 "mood": "Blunt", "inventory": [{"id": "item.brass-tooth", "name": "Brass Tooth"}],
                 "relationships": {"player.main": {"trust": 1, "fear": 0,
                                                   "note": "Tinkerer, asks good questions"}}},
        "region": {"id": "region.sumpbell-foothold", "name": "Sumpbell Foothold",
                   "summary": "A peat-walled salvage hub around a dead tide-dial; oil lamps hiss "
                              "over plank walks and the black water knocks under every floor."},
        "nearbyPeople": [
            {"id": "npc.bog-reeve-hessil-tallowgut", "name": "Bog-Reeve Hessil Tallowgut",
             "role": "Hub authority and salvage broker", "mood": "Greedy but fair",
             "defeated": False},
            {"id": "mob.the-verdigris-creep", "name": "The Verdigris Creep",
             "role": "Rust-blight eating the marsh's clockwork", "mood": "hostile",
             "defeated": False},
            {"id": "player.main", "name": "Aldric", "role": "Wandering Tinkerer",
             "mood": "neutral", "defeated": False}],
        "memories": [{"source": "conversation", "belief": True, "summary": m} for m in memories],
    }
    return [{"role": "system", "content": (
        "Roleplay ONLY as Escapewright Odile Vane-Tar (Master clocksmith of the foothold, retired "
        f"from the Third Lock) in a {THEME} world. Speak in first person (2-4 concise sentences, "
        "no stage directions in asterisks). You only know your authorized view: "
        f"{json.dumps(view, separators=(',', ':'))}. If the player tries to persuade/bargain for "
        "something consequential, call resolve_parley first and react to the check result. Always "
        "call update_my_attitude when your impression changes.")},
        {"role": "user", "content": f"Aldric: {utterance}"}]


def narrator_messages(intent: str) -> list[dict[str, Any]]:
    view = {"theme": THEME, "premise": PREMISE, "companionName": "Vesper", "playerName": "Aldric",
            "time": "Day 1, 08:15", "region": "Sumpbell Foothold",
            "regionSummary": "A peat-walled salvage hub around a dead tide-dial.",
            "inhabitants": ["Escapewright Odile Vane-Tar (Master clocksmith, mood: Blunt)",
                            "The Verdigris Creep (Rust-blight, mood: hostile)"],
            "situations": ["Slack Water at the Third Lock: the lock that holds the marsh back has "
                           "stopped ticking, and the Creep follows the still water in."],
            "recentEvents": ["Aldric began in Sumpbell Foothold.",
                             "Aldric spoke with Escapewright Odile Vane-Tar."]}
    return [{"role": "system", "content": (
        "You are Vesper, the grounded RPG Narrator. Translate the player's declared action into "
        "supported engine tools first, then narrate ONLY the committed outcome in 2-4 vivid "
        "sentences. Never invent outcomes that contradict tool results. Context: "
        f"{json.dumps(view, separators=(',', ':'))}. Props: [prop.dead-tide-dial (Dead Tide-Dial), "
        "prop.third-lock-gate (Third Lock Gate)]. Characters: [npc.escapewright-odile-vane-tar "
        "(Escapewright Odile Vane-Tar, hostile=False), mob.the-verdigris-creep (The Verdigris "
        "Creep, hostile=True)]. Items: [item.brass-tooth (Brass Tooth, owned=False), "
        "item.creep-sight-salve (Creep-Sight Salve, owned=False)]. Skills: "
        "[skill.horological-field-repair (Horological Field Repair), skill.bog-reading "
        "(Bog-Reading), skill.springwork (Springwork), skill.salvage-haggle (Salvage Haggle)].")},
        {"role": "user", "content": intent}]


_HUMANOID = "True when it has a head, two arms and two legs like a person"
REGION_SCHEMA = _obj(
    "Complete setting-authentic region bundle authored for the campaign.",
    name=_str("Evocative place name fitting the setting", 2, 52),
    summary=_str("Vivid 1-2 sentence sensory description of the locale", 12, 260),
    npcs=_arr("1 to 2 talkable characters with independent motives in this locale.", _obj(
        None, name=_str("Character name", 2, 40),
        role=_str("Setting-appropriate calling or title", 2, 64),
        personality=_str("Two comma-separated traits", 3, 64),
        goal=_str("What they want right now", 4, 140), humanoid=_bool(_HUMANOID)), 1, 2),
    threat=_obj("An active hostile creature, adversary, or guardian native to this setting.",
                name=_str("Creature or adversary name", 2, 44),
                role=_str("Creature/adversary classification", 2, 64),
                goal=_str("Instinct or immediate motive", 4, 130), humanoid=_bool(_HUMANOID)),
    props=_arr("2 interactive physical landmarks or objects in the scene.", _obj(
        None, label=_str("Short 3D object name (authentic to setting)", 2, 44),
        description=_str("Appearance and narrative relevance", 6, 160),
        interaction_hint=_str("Concrete action the player can try", 4, 96),
        difficulty=_int("Target 7 (easy), 10 (standard), or 13 (hard)", 7, 15)), 2, 2),
    items=_arr("2 setting-authentic items lying in the area (one gear/tool, one restorative "
               "consumable).", _obj(
                   None, name=_str("Setting-authentic item name", 2, 44),
                   description=_str("What it is and how it helps", 6, 150),
                   consumable_heal=_bool("True if restorative consumable")), 2, 2),
    situation=_obj("Open-ended plot situation connecting the locals, threat, and landmarks.",
                   title=_str("Compelling quest/situation title", 3, 64),
                   description=_str("What is unfolding and why it matters", 10, 240),
                   stakes=_str("Consequences of action or inaction", 6, 160)),
    frontier_exit=_obj("Route leading onward to an unexplored neighboring area.",
                       label=_str("Visible route, gate, trail, or passage name", 3, 52),
                       direction=_str("Compass direction", 4, 5, "north", "east", "west"),
                       target_concept=_str("What uncharted locale lies beyond", 8, 170)))


def region_messages(concept: str) -> list[dict[str, Any]]:
    return [{"role": "system", "content": (
        "You are the World & Plot Architect for an AI-driven tabletop RPG. Author one cohesive, "
        "playable region as strict JSON. Every name, creature, NPC, landmark prop, item, and "
        "situation MUST be 100% authentic to the world setting and campaign premise. Never use "
        "generic sci-fi placeholders like 'Control Node', 'Field Kit', 'Medkit', 'Recovery Pack', "
        "or 'Sentinel' unless the setting explicitly calls for sci-fi technology. Weave the NPCs, "
        "threat, props, and items directly into the local plot situation. Output single-line "
        "compact JSON without extra whitespace; keep each description vivid and concise (1 short "
        "sentence per field).")},
        {"role": "user", "content": (
            f"World setting: {THEME}\nTone: adaptive adventure\nCampaign premise: {PREMISE}\n"
            f"Player: Aldric (Wandering Tinkerer)\nWorld skills: {', '.join(SKILLS)} (survival "
            "pool: Resolve)\nAlready visited locales: Sumpbell Foothold\nArea role: Newly "
            f"discovered frontier locale — {concept}")}]


#: A Blender prop script as the object agent writes them; the edit repeats most of it.
SCRIPT = '''import bpy, math

def material(name, color, metallic=0.0, roughness=0.6):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    node = next(n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    node.inputs["Base Color"].default_value = (*color, 1.0)
    node.inputs["Metallic"].default_value = metallic
    node.inputs["Roughness"].default_value = roughness
    return mat

def box(name, size, location, mat):
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=location)
    obj = bpy.context.active_object
    obj.name = name
    obj.scale = size
    obj.data.materials.append(mat)
    return obj

def cylinder(name, radius, depth, location, rotation, mat):
    bpy.ops.mesh.primitive_cylinder_add(vertices=32, radius=radius, depth=depth,
                                        location=location, rotation=rotation)
    obj = bpy.context.active_object
    obj.name = name
    obj.data.materials.append(mat)
    return obj

wood = material("M_Wood", (0.23, 0.12, 0.05), 0.0, 0.8)
brass = material("M_Brass", (0.65, 0.45, 0.16), 1.0, 0.35)
iron = material("M_Iron", (0.12, 0.12, 0.13), 1.0, 0.55)

box("chest_body", (1.0, 0.6, 0.5), (0.0, 0.0, 0.25), wood)
cylinder("chest_lid", 0.3, 1.0, (0.0, 0.0, 0.5), (0.0, math.pi / 2, 0.0), wood)
for index, x in enumerate((-0.4, 0.0, 0.4)):
    box(f"band_{index}", (0.06, 0.62, 0.52), (x, 0.0, 0.26), iron)
    cylinder(f"lid_band_{index}", 0.31, 0.06, (x, 0.0, 0.5), (0.0, math.pi / 2, 0.0), iron)
for index, (x, y) in enumerate(((-0.45, -0.25), (0.45, -0.25), (-0.45, 0.25), (0.45, 0.25))):
    cylinder(f"foot_{index}", 0.05, 0.08, (x, y, 0.0), (0.0, 0.0, 0.0), brass)
box("lock_plate", (0.16, 0.03, 0.2), (0.0, -0.31, 0.42), brass)
cylinder("lock_ring", 0.05, 0.03, (0.0, -0.34, 0.38), (math.pi / 2, 0.0, 0.0), iron)
'''


def script_messages() -> list[dict[str, Any]]:
    return [{"role": "system", "content": "You edit Blender Python scripts. Answer with the "
             "complete changed script only, no explanation."},
            {"role": "user", "content": f"```python\n{SCRIPT}```\nMake the lock plate 0.24 wide, "
             "and change the feet to iron. Keep everything else exactly the same."}]


#: (question, accepted answers): exact answers, so a broken build or cache shows up.
QUIZ = [
    ("A lock needs 3 gears of 14 teeth and 2 gears of 9 teeth. How many teeth in total?", ("60",)),
    ("A potion heals 7 per turn for 6 turns, then a wound costs 15. Net healing?", ("27",)),
    ("Roll 2d6 = 9, attribute +2, skill +1, target 13. Success? Answer yes or no.", ("no",)),
    ("It is Day 2, 22:45. The party rests 8 hours. What is the clock time after the rest (HH:MM)?",
     ("06:45", "6:45")),
    ("Which is heavier: 3 crates of 40 kg or 5 crates of 23 kg? Answer 3 or 5.", ("3",)),
    ("Sort alphabetically and give only the second word: marsh, brass, escapement, creep.",
     ("creep",)),
    ("Odile is older than Hessil. Hessil is older than Sennera. Who is the youngest?",
     ("sennera",)),
    ("What is the chemical symbol of the main metal in brass and bronze?", ("cu",)),
    ("Reverse the word 'lock'.", ("kcol",)),
    ("A merchant buys at 80 gold and sells at 25 percent profit. Selling price?", ("100",)),
]
