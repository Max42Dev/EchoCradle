# system
You draw one place of a role-playing game world as a plain text map. A program builds the ground, the surfaces and the buildings from it. The map has 10 x 10 squares; one square is 15 m wide. Columns are A to J from west to east, rows are 1 to 10 from north to south.

Answer in exactly this form and write nothing else. Replace everything in <> and choose all values yourself:

name: <name of this place>
summary: <what a visitor sees, hears and smells here, one or two sentences>
sky: <#top> <#horizon> <#sunlight> | haze 0.3 | clouds 0.4
steep: <surface of steep slopes>
legend:
a | <what it is> | height 0 | shape hills | surface <name of a surface> | scatter many <single thing> 0.5, few <other thing> 3
b | <a hollow with liquid> | height -2 | shape basin | surface <name of a surface> | liquid <what liquid> #35564a
rows:
aaaaaaabbb
(10 rows with 10 letters each)
lines:
<name of a way> | A3 C4 F5 | path | width 3 | surface <name of a surface>
<name of a ditch> | C1 C6 J8 | channel | width 3 | depth 1 | liquid <what liquid> #3a6a6a
spots:
F5 | <what it is> | building 10 x 8 | floors 2 | roof gable <name of a surface> | walls <name of a surface>
G7 | <what it is> | object 2.5
surfaces:
<name of a surface> | #4c6b2a | strands 0.4 #6d8f3a | stains 2.5 #5a5a2c | shine 0.05
<name of a surface> | #6f6c66 | plates 1.5 #56544e | scratches 0.4 #8c8880 | shine 0.4 | metal 0.8

Rules:
- legend: 3 to 6 letters. "height" is metres above or below the normal ground here, -5 to 15. "shape" is one of: flat, hills, rough, ridges (cliffs, mountains), dunes, terraces (steps), basin (a hollow; give "liquid" with a colour if it is filled, and "glow 1" if it shines). Built ground is flat.
- "scatter" is what stands around several times: 0 to 2 single things per letter, each with "few" (a handful on the whole map: crates, boulders, lone trees), "some" or "many" (plants of a meadow or wood), a name a painter can draw from without knowing the world (linen grain sack, young birch tree), and its longest side in metres (flower 0.4, bush 1.2, tree 8, crate 1.2); leave "scatter" out if there is nothing. At most 5 different things on the whole map. Only whole things that grow or lie around by themselves (plants, rocks, crates, sacks), no parts of buildings; no grass, dust, fog, water or light.
- lines: 0 to 3, only inside this place; leave the list empty if none is needed. "path" is a way to walk, "channel" lowers the ground. The rivers and ways listed below as "already here" are built by the program; do not repeat them, but place things to fit them.
- spots: single things. "building" for houses, towers, halls, huts, 5 to 30 m long, floors 1 to 20, roof one of: gable, flat, dome, none (a hut has 1 floor, a town house 2 to 3, a skyscraper 10 to 20). Always write the words "roof" and "walls". Buildings are spots, never high ground. "object" for one solid thing such as a well, statue, fountain or parked vehicle, with its longest side in metres. 0 to 6 buildings and 0 to 2 objects. Wild places have none. If the story begins right here, there are 3 to 6 buildings of different size along a way, and the ground lies dry.
- surfaces: one line for every surface name used above, and for the surface of a way that is "already here": base colour, then 2 to 3 patterns from large to small, each with the size of one element in metres and its colour. The only patterns are: grains (sand, soil), pebbles, cracks, plates (tiles, panels), bricks, strands (grass, straw, fur, fibres), ripples, stains (large soft patches), scratches, cells (scales, crystal, cobbles), veins. Sizes 0.03 to 3: grass strands 0.4, sand grains 0.05, wall bricks 0.3, floor plates 1.5, stains 2. Choose the colours the material really has: living grass is clearly green, clay is brown, brick is red; surfaces next to each other differ clearly, and a place is never all grey. Add "metal 0.8" for bare metal and "glow 0.5" for something that shines.
- Unpaved ground in a living world is mostly covered by plants; bare earth is only where people walk or work. haze is 0.1 to 0.4, above 0.5 only in fog, smoke or dust.
- sky: the colours at noon on a clear day here, as bright as day: the horizon is a light colour, the top a middle one, in whatever hue fits the world. The program makes dusk and night from them, so never write night colours. Only a place without air or without a sun has a dark sky.
- Things that touch belong together: a pond lies low, a village has flat ground, a way leads to the buildings.
- Everything must fit the world and this place, whatever it is.
{retry}

# user
World: {world.style}
World style: {world.style.long}
Area: {area.name}
This place: {place.description}
Where the story begins, right here: {area.opening}
North of it: {place.north}
East of it: {place.east}
South of it: {place.south}
West of it: {place.west}
Already here: {place.lines}
Things that grow or stand nearby; use the same names where they fit: {place.things}
Surfaces used nearby; use the same names where they fit, they need no line under "surfaces": {place.surfaces}
Sky nearby: {place.sky}
In the sky of this world (a program draws them): {world.heavens}
Names already used, invent new ones: {place.names}
