using System;
using System.Collections.Generic;
using System.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>What the weight in the bag does to the player.</summary>
    public enum Burden
    {
        None,
        /// <summary>Above the limit: walking only.</summary>
        NoRunning,
        /// <summary>More than a tenth above the limit: no step and no jump.</summary>
        NoMoving
    }

    /// <summary>
    /// The rules of the player's bag: a grid in which every item covers some squares, piles of equal items, and the
    /// weight. Plain C# on the item records themselves, which hold their spot; same input, same result.
    /// "Carried" is always everything the player carries; items on the same spot are one pile.
    /// </summary>
    public static class ItemBag
    {
        public const int Columns = 10, Rows = 6, PileLimit = 20;
        public const int LimitGrams = 30000;

        public static int Grams(IReadOnlyList<ItemRecord> carried)
        {
            int grams = 0;
            for (int i = 0; i < carried.Count; i++) grams += ItemMeasures.Grams(carried[i]);
            return grams;
        }

        public static Burden BurdenOf(int grams) =>
            grams <= LimitGrams ? Burden.None : grams * 10L <= LimitGrams * 11L ? Burden.NoRunning : Burden.NoMoving;

        /// <summary>Equal in everything a player could tell apart.</summary>
        public static bool SameKind(ItemRecord a, ItemRecord b) =>
            string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Description, b.Description, StringComparison.OrdinalIgnoreCase) &&
            ItemMeasures.SizeOf(a) == ItemMeasures.SizeOf(b) && ItemMeasures.Grams(a) == ItemMeasures.Grams(b) &&
            a.Consumable == b.Consumable && a.RestoreAmount == b.RestoreAmount && a.CheckModifier == b.CheckModifier &&
            string.Equals(a.RestoreResourceId, b.RestoreResourceId, StringComparison.OrdinalIgnoreCase);

        public static bool SamePile(ItemRecord a, ItemRecord b)
        {
            BagSpot one = a.Bag, two = b.Bag; // Read once: a gift may be taken on another thread while the bag is drawn.
            return one != null && two != null && one.X == two.X && one.Y == two.Y;
        }

        /// <summary>The items may lie there: the squares are free, or hold a pile of the same kind with room.</summary>
        public static bool CanPlace(IReadOnlyList<ItemRecord> carried, IReadOnlyList<ItemRecord> moving, int x, int y, bool turned) =>
            moving.Count > 0 && Look(carried, moving, moving[0], x, y, turned, out _, out int room) && room > 0;

        /// <summary>
        /// Puts the items on a spot. On a pile of the same kind they join it as far as it has room; the others stay
        /// where they were. False, and nothing changed, when they cannot lie there.
        /// </summary>
        public static bool Move(IReadOnlyList<ItemRecord> carried, IReadOnlyList<ItemRecord> moving, int x, int y, bool turned)
        {
            if (moving.Count == 0 || !Look(carried, moving, moving[0], x, y, turned, out ItemRecord pile, out int room) || room <= 0) return false;
            for (int i = 0; i < moving.Count && i < room; i++) moving[i].Bag = pile != null ? Copy(pile.Bag) : Spot(x, y, turned);
            return true;
        }

        /// <summary>Finds a place for a new item: on a pile of its kind, else the first free squares. False when nothing fits.</summary>
        public static bool Add(IReadOnlyList<ItemRecord> carried, ItemRecord item)
        {
            item.Bag = null;
            foreach (ItemRecord other in carried)
            {
                if (other == item || other.Bag == null || !SameKind(other, item) || PileSize(carried, other) >= PileLimit) continue;
                item.Bag = Copy(other.Bag);
                return true;
            }
            var moving = new[] { item };
            (int width, int height) = ItemMeasures.Squares(item, false);
            for (int side = 0; side < (width == height ? 1 : 2); side++)
                for (int y = 0; y < Rows; y++)
                    for (int x = 0; x < Columns; x++)
                        if (Look(carried, moving, item, x, y, side == 1, out ItemRecord pile, out _) && pile == null)
                        {
                            item.Bag = Spot(x, y, side == 1);
                            return true;
                        }
            return false;
        }

        /// <summary>
        /// Gives every item without a valid spot one (older saves, changed sizes). The others stay where they are.
        /// Returns what did not fit; those items have no spot.
        /// </summary>
        public static List<ItemRecord> Arrange(IReadOnlyList<ItemRecord> carried)
        {
            var placed = new List<ItemRecord>();
            var loose = new List<ItemRecord>();
            foreach (ItemRecord item in carried)
            {
                BagSpot spot = item.Bag;
                bool fits = spot != null && Look(placed, Array.Empty<ItemRecord>(), item, spot.X, spot.Y, spot.Turned, out ItemRecord pile, out int room) &&
                            room > 0 && (pile == null || SamePile(pile, item) && pile.Bag.Turned == spot.Turned);
                (fits ? placed : loose).Add(item);
            }
            foreach (ItemRecord item in loose) item.Bag = null;
            var left = new List<ItemRecord>();
            // Big ones first: small ones still fit between them. OrderBy keeps the order of equals.
            foreach (ItemRecord item in loose.OrderByDescending(Area)) (Add(placed, item) ? placed : left).Add(item);
            return left;
        }

        private static int Area(ItemRecord item)
        {
            (int width, int height) = ItemMeasures.Squares(item, false);
            return width * height;
        }

        public static int PileSize(IReadOnlyList<ItemRecord> carried, ItemRecord item)
        {
            int count = 0;
            for (int i = 0; i < carried.Count; i++) if (SamePile(carried[i], item)) count++;
            return count;
        }

        /// <summary>False when it reaches out of the bag or onto something else.</summary>
        /// <param name="pile">A pile of the same kind that lies there.</param>
        /// <param name="room">How many items may be put there.</param>
        private static bool Look(IReadOnlyList<ItemRecord> carried, IReadOnlyList<ItemRecord> moving, ItemRecord kind, int x, int y, bool turned,
            out ItemRecord pile, out int room)
        {
            pile = null;
            room = PileLimit;
            (int width, int height) = ItemMeasures.Squares(kind, turned);
            if (x < 0 || y < 0 || x + width > Columns || y + height > Rows) return false;
            for (int i = 0; i < carried.Count; i++)
            {
                ItemRecord other = carried[i];
                BagSpot spot = other.Bag;
                if (spot == null || Contains(moving, other)) continue;
                (int w, int h) = ItemMeasures.Squares(other, spot.Turned);
                if (x >= spot.X + w || spot.X >= x + width || y >= spot.Y + h || spot.Y >= y + height) continue;
                if (pile == null ? !SameKind(other, kind) : !SamePile(other, pile)) return false;
                pile = other;
                room--;
            }
            return true;
        }

        private static bool Contains(IReadOnlyList<ItemRecord> items, ItemRecord item)
        {
            for (int i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], item)) return true;
            return false;
        }

        private static BagSpot Spot(int x, int y, bool turned) => new BagSpot { X = x, Y = y, Turned = turned };

        private static BagSpot Copy(BagSpot spot) => Spot(spot.X, spot.Y, spot.Turned);
    }
}
