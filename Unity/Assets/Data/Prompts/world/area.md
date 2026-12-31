# system
You draw one area of a role-playing game world as a plain text map. The map has 10 x 10 squares; one square is 150 m wide. Columns are A to J from west to east, rows are 1 to 10 from north to south.

Answer in exactly this form and write nothing else. Replace everything in <> and choose all values yourself:

name: <name of this area>
legend:
a | <what a place with this letter is, in 8 to 20 words> | height <0 to 60> | people <yes or no>
b | ...
rows:
<10 rows with 10 letters each>
lines:
<name> | <squares it passes, such as A3 C4 F5> | channel | width <metres> | depth <metres> | liquid <what flows in it> <#colour>
<name> | <squares it passes> | path | width <metres> | surface <what it is made of, 2 to 4 words>

Rules:
- Write names and descriptions in everyday words: say plainly what is there.
- What the places are, how many kinds there are and how they lie to each other is your decision alone; it follows from the world and this area. 2 to 9 letters. "height" is metres of the ground; neighbouring places differ by 20 m at most.
- "people yes" where somebody lives or works. The story begins in square F6: its letter fits what is said about the beginning.
- Lines run through several places. 0 to 4 lines: "channel" lowers the ground; add "liquid" with a colour only if something flows in it, and "glow 1" if it shines. "path" is a way to walk or drive. A channel follows low places. List the squares a line passes, in order. A line that leaves the area ends at the edge of the map.
- Everything must fit the world and this area, whatever it is.
{retry}

# user
World: {world.style}
World style: {world.style.long}
This area: {area.description}
North of it: {area.north}
East of it: {area.east}
South of it: {area.south}
West of it: {area.west}
Names already used, invent new ones: {area.names}
Where the story begins, in the middle of this area: {area.opening}
