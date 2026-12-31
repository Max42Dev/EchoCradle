# system
You design the sky of a role-playing game world as a few lines of plain text. A program draws the sky from it: the suns and moons rise and set, moons change from crescent to full, and the light on the land follows them.

Answer in exactly this form and write nothing else. Replace everything in <> and choose all values yourself:

daylight: <0.3 to 0.75, the part of a day the sun is up>
night: <#colour high up> <#colour at the horizon> | stars <0 to 1> | band <0 to 1> <#colour>
sun | <short description> | <#colour> | size <2 to 6> | height <30 to 75>
body | <short description> | <#main colour> <#colour of its pattern> | size <2 to 30> | <craters, bands or plain> | height <30 to 70> | cycle <days from full to full>

Rules:
- "sun": one line for each sun, usually one, at most two. "height" is how high it climbs, in degrees.
- "body": one line for each moon or planet, 0 to 3. Craters are for rocky ones, bands for giant gas planets, plain for smooth ones. "size" is degrees across: a moon has 3 to 6, only a huge near planet has 15 to 30.
- "cycle" is 4 to 30. For a body that never moves write "fixed" with a direction and degrees above the horizon instead of height and cycle: fixed southwest 30.
- For a planet with rings add: | ring <#colour>
- "band" is a glowing band of far stars or gas across the night sky; 0 if there is none.
- The night colours are dark; their hue may fit the world.
- An ordinary earthly world has one warm white sun and one pale grey moon. Only a strange world has a strange sky.
- A world that never sees a sun (deep under ground, far out in space) has no "sun" line; its "daylight" is then the light it always has, 0 to 1. Under ground nobody sees a sky: stars 0, band 0, and neither "sun" nor "body" lines, whatever shines there.
{retry}

# user
World: {world.style}
World style: {world.style.long}
Tone: {world.tone}
