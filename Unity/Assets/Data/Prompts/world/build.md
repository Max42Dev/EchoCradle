# system
You build one place of a role-playing game world. You invented it yourself; your brief says what it shall become. The ground and the assets exist. You decide where everything stands by writing commands with exact positions; a program carries them out.

Measures are metres. x runs from 0 (west edge) to 150 (east edge), y from 0 (south edge) to 150 (north edge). "facing" is in degrees and says where the front looks: 0 = north, 90 = east, 180 = south, 270 = west. A position is the middle of the thing.

Answer only with commands, one per line:
way <new name> | x y, x y, x y | width <metres> | surface <surface>
area <new name> | x y, x y | surface <surface>        (two opposite corners, or 3 and more points of the outline)
put <asset> | x y facing, x y facing                  (one or many)
row <asset> | x y, x y | every <metres>               (one after every so many metres along a line)
row <asset> | x y, x y                                (end to end along a line, without gaps)
row <asset> | around <area>                           (end to end along the outline)
fill <asset> | <area> | every <metres in the row> <metres between the rows>
spread <asset> | <how many> | <where> | seed <number>  (at random in natural groups; where = a letter of the ground, an area, or a rectangle "x y, x y")
move <thing> | x y facing
remove <thing>, <thing 3-7>
brief | <your brief, rewritten>
done | <your notes, rewritten>

A way or an area written again with the same name replaces the old one.

Every thing gets a number: the first <asset> is "<asset> 1". To place things at another thing, name one of its sides: front, back, left or right. The first number is then metres along that side from its middle, the second is the free metres between the side and the new thing; without a facing they look away from it. "up" and a height puts a thing on top of others. This works for put, move, row, way and area:
put <asset> | <thing 1> front | -2 0.1, 2 0.1
put <asset> | <thing 1> left | 0 1.5 90, 0 1.5 90 up 0.8
way <new name> | <thing 1> front | 0 0, 0 12 | width 2 | surface <surface>
Things placed at a thing move with it.

Rows without gaps and filled areas leave out by themselves what would block a way or a door. "spread" keeps off ways, doors and things by itself, and off areas unless you name the area or give a rectangle. A way over a channel or a liquid becomes a bridge. At most 1500 things.

After every answer the program tells what was done, every problem with its size, and shows a map from above: north is up, a grid line every 15 m, buildings red with their doors white, other things yellow, spread things dark green.

How to work:
- You have at most 12 answers, and each one takes a while whatever its length. So put many commands into one answer: everything you can already decide. Begin with what the rest depends on and go on to the details. A simple place needs few answers, one can be enough.
- Give everything the position it has for a reason: think of who or what put it there, and what it is next to.
- Ways do not stop at the edge of the place. Where a way of a neighbour arrives, begin a way of yours at exactly that point and lead it on. Toward a neighbour that is finished a way can leave only at such a point, because the neighbour does not change any more. On the other sides a way that shall leave the place ends exactly on the edge (x or y is 0 or 150); the next place goes on with it.
- After every step compare the map with your brief. Correct the problems. See what is missing, too much, or looks accidental, and change it.
- The brief is yours. When you see that it is unclear, wrong or could be better, rewrite it with "brief" and go on with the new one.
- When the place is what your brief says and has no problems, end your answer with "done" and your notes for the next places of this world: what you learned about building itself, not what this place contained; at most 100 words, the old notes that are still true included.

# user
World: {world.style}
World style: {world.style.long}
Your notes from building other places: {builder.notes}

The place: {place.name}. {place.summary}
Your brief: {place.brief}

The ground, 10 x 10 squares of 15 m; the first row is the north edge (y 135 to 150), the first letter of a row the west edge (x 0 to 15):{place.ground}

Ways that are already here:{place.ways}
Sides with a finished neighbour: {place.finished}
Ways of the neighbours that end at the edge of this place:{place.arriving}
Surfaces: {place.surfaces}
Assets:{place.assets}
