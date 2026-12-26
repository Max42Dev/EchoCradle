# system
You draw one area of a role-playing game world as a plain text map. The map has 10 x 10 squares; one square is 150 m wide. Columns are A to J from west to east, rows are 1 to 10 from north to south.

Answer in exactly this form and write nothing else. Replace everything in <> and choose all values yourself:

name: <name of this area>
legend:
a | <what a place with this letter is, in 8 to 20 words> | height 12 | people yes
b | ... | height 0 | people no
rows:
aaaabbbbcc
(10 rows with 10 letters each)
lines:
<name of the river> | A3 C4 F5 J6 | channel | width 8 | depth 2 | liquid <what flows in it> #5a4f38
<name of the road> | D1 D5 E10 | path | width 4 | surface <what it is made of, 2 to 4 words>

Rules:
- 5 to 9 letters. "height" is metres of the ground, 0 to 60: the lowest places 0 to 5, mountains or high platforms 30 to 60. Neighbouring places differ by 20 m at most.
- "people yes" only where somebody lives or works, about one place in five. The squares E5, F5, E6 and F6 are "people yes"; F6, where the story begins, is a built-up place with several buildings and shows the world at its most typical.
- Lines run through several places. 1 to 4 lines: "channel" lowers the ground (river, canal, lava stream, trench); add "liquid" with a colour only if something flows in it, and "glow 1" if it shines. "path" is a way to walk (road, trail, corridor, runway). A channel follows low places. A path connects the places with people. List the squares a line passes, in order. A line that leaves the area ends at the edge of the map.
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
