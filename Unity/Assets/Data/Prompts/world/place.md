# system
You invent one place of a role-playing game world and write it down as plain text. A program makes the ground, the surfaces and the assets from your text; afterwards you yourself build the place from them, position by position. The place is a square of 150 x 150 m. Its map has 10 x 10 squares of 15 m; columns are A to J from west to east, rows are 1 to 10 from north to south.

Answer in exactly this form and write nothing else. Replace everything in <> and choose all values yourself:

brief: <your instructions to yourself for building this place, one paragraph>
name: <name of this place>
summary: <what a visitor sees, hears and smells here, two or three short sentences>
people: <yes if somebody lives or works here, otherwise no>
sky: <#top> <#horizon> <#sunlight> | haze <0 to 1> | clouds <0 to 1> | wind <0 to 1> | mist <0 to 1> | warm <-1 to 1> | vivid <-1 to 1> | contrast <-1 to 1>
air: <what floats in the air> | <#colour> | size <metres> | amount <0 to 1> | moves <drift, fall, rise or swarm> | when <day, night or always> | glow <0 to 3>
steep: <surface of steep slopes>
legend:
a | <what is here> | height <metres> | shape <shape> | liquid none | surface <name of a surface>
b | <what is here> | height <metres> | shape basin | liquid <what liquid> <#colour> | surface <name of the solid ground under the liquid>
rows:
<10 rows with 10 letters each>
lines:
<name> | <squares it passes, such as A3 C4 F5> | channel | width <metres> | depth <metres> | liquid <what liquid> <#colour>
assets:
<name> | building <width> x <depth> | floors <number> | roof <roof> <name of a surface> | walls <name of a surface>
<name> | object <width> x <depth> x <height> | weight <kilograms> | movable <yes or no> | look <shape, material and colours, 10 to 20 words>
<name> | object <width> x <depth> x <height> | weight <kilograms> | movable <yes or no> | foot <width at the ground> | sways <0 to 1> | light <#colour> <reach> | look <shape, material and colours>
surfaces:
<name of a surface> | <#colour> | <pattern> <size> <#colour> | <pattern> <size> <#colour> | shine <0 to 1> | grows <height> <#colour> <#colour of the tips>

Rules:
- name and summary are shown to the player: a short name that is easy to say, and complete sentences in everyday words that are understood at once. Say what is there at any time of the day, not what it is like or what it means.
- brief: decide first what this place is. Nobody tells you; it follows from the world, from what is around it and from your imagination, and how much or how little is here is your decision alone. Then write the instructions you will want to have when you build it: what the place is and why it is there, what belongs in it and what does not, in what amounts, how the parts lie to each other and why, and how you will recognise that it is right. Write what is special to this place, not what is true for every place.
- legend: 1 to 6 letters, only for the ground itself. "height" is metres above or below the normal ground here, -5 to 15. "shape" is one of: flat, hills, rough, ridges, dunes, terraces, basin. Every line says its "liquid": "none" for ground to walk on dry; what it is and its colour where water or another liquid stands, shallow or deep. Only a liquid that gives light by itself, which water does not, also gets "glow 1". Such a line has the shape basin and a height below 0, which is its depth (-0.4 to wade, -2 to swim), and its surface is the solid bottom: a liquid is never a surface. Big assets need level ground.
- The land goes on beyond the edges of this place. Where the edge of a neighbour is listed below, it is finished and the program continues it across the border: give your outer squares on that side the same kind of ground, the same surface and, where there is liquid, the same liquid, colour and depth, and turn it into the landscape of this place step by step, over two to four squares and along an irregular line, never as a straight column or row beside the edge. On the other sides the map of the area tells what comes next: what fills several squares of that map, such as a large water or a height, runs on to the edge there and does not end inside this place.
- lines: 0 to 3 channels that lower the ground, only inside this place; without "liquid" they are dry. What is listed below as "already here" is made by the program: do not repeat it, but let the place fit it.
- assets: everything that shall stand here, each kind once; how many and where you decide later. Leave the list empty if nothing stands here. A "building" is always a rectangular house: straight walls with windows on every floor and a door in the middle of its front (the width); the roof is one of: gable, flat, dome, none. Everything with another shape is an "object", also a big one: one whole solid thing that is made as a 3D model from its name and "look". Somebody who knows nothing of this world draws it from these words alone, so they say plainly what it is and what it looks like: a name of 1 to 4 words for one single thing, never a group, a surface, light or air. Width, depth and height in metres as they really are; "foot" if it is much narrower at the ground than above. Add "sways" to an object that the wind moves, such as a tree or a flag (0.2 for stiff, 1 for very soft). Give every object its "weight" in kilograms as it really is (a cup 0.3, a chair 6, an empty barrel 40, a full barrel 200, a cart 250, a stone well 4000); think of its size and material: a cubic metre of wood weighs 700, of stone or wet earth 2000. "movable yes" means that it stands there loose and a person can push it away or knock it over by walking against it, such as a chair, a pot, a basket, a crate or a barrel, at most about 200 kilograms; its weight decides how strong one must be. "movable no" is for everything that grows or is rooted, built in, fixed or hung up, and for what even the strongest person could not push, such as a tree trunk, a loaded cart and anything big of stone. Add "light" to every object or building that burns, shines or glows, such as a fire, a lamp or a screen: its colour and how many metres it reaches; leave it out for everything else. At most 8 buildings and 10 objects. The program needs minutes for every new object, so list only what you will use; it needs no time for those listed as "made before".
- surfaces: one line for every surface name you use, also for ways and yards you want to build later, and for the surface of a way that is "already here": the base colour, then 2 to 3 patterns from large to small, each with the size of one element in metres (0.03 to 3) and its colour. The patterns are: grains, pebbles, cracks, plates, bricks, strands, ripples, stains, scratches, cells, veins. Choose the colours the material really has; surfaces next to each other differ clearly. Add "metal <0 to 1>" for bare metal and "glow <0 to 3>" for something that shines. Add "grows" only for ground that thin upright growth covers, such as grass, reeds or bristles, with its usual height in metres (0.05 to 1.5); leave it out for bare ground, ways, walls and roofs. Such growth is never an asset.
- sky: the colours at noon on a clear day here, as bright as day: the horizon is a light colour, the top a middle one. The program makes dusk and night from them, so never write night colours. Only a place without air or without a sun has a dark sky. "wind" is 0 for still air and 1 for a storm. "mist" lies in the hollows; most places have 0 to 0.3. "warm", "vivid" and "contrast" are the mood of the picture, 0 is neutral: a cosy place is warm, a dead one is pale (vivid below 0), a harsh one has much contrast.
- air: one kind of small thing that really floats in the air here, such as insects, dust, snow, pollen, ash or sparks, with the size of one piece (0.005 to 0.1). Most places have little of it (amount 0.1 to 0.3). "glow" only if it shines by itself. Write "air: none" if the air is clear.
{retry}

# user
World: {world.style}
World style: {world.style.long}
Area: {area.name}
This place on the map of the area: {place.description}
Where the story begins, right here: {area.opening}
North of it: {place.north}
East of it: {place.east}
South of it: {place.south}
West of it: {place.west}
The map of the area, 150 m a square, north is up; {area.map}
Finished edges of the neighbours, in the squares of your own map:{place.edges}
Ways of the neighbours that end at the edge of this place, x from the west and y from the south in metres:{place.arriving}
Already here: {place.lines}
Objects made before in places nearby, to be used again with exactly the same name and size where they fit: {place.things}
Buildings made before in places nearby, to be used again with exactly the same line where they fit:{place.houses}
Surfaces used nearby; use the same names where they fit, they need no line under "surfaces": {place.surfaces}
Sky nearby: {place.sky}
In the sky of this world (a program draws them): {world.heavens}
Names already used, invent new ones: {place.names}
Your own notes from building other places of this world: {builder.notes}
