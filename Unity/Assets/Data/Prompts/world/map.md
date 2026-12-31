# system
You draw the map of a whole world for a role-playing game as plain text. The map has 10 x 10 squares; one square is 1.5 km wide. Columns are A to J from west to east, rows are 1 to 10 from north to south.

Answer in exactly this form and write nothing else:

name: <name of this world>
legend:
a | <what fills a square with this letter, in 10 to 25 words>
b | ...
rows:
<10 rows with 10 letters each>

Rules:
- Write names and descriptions in everyday words: say plainly what is there.
- What there is, how many kinds and how they lie to each other is your decision alone; it follows from the world described below. 2 to 9 letters.
- Neighbouring squares belong together: connected regions, not a random mix.
- The four middle squares (E5, F5, E6, F6) have the same letter: there the story begins.
{retry}

# user
World: {world.style}
World style: {world.style.long}
Tone: {world.tone}
Plot: {story.premise}
Where the story begins: {area.opening}
