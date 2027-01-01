using System;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// What the size and weight words of an item mean: squares in the bag, grams, and metres in the world.
    /// The save keeps the words, so these numbers can be tuned for old worlds too.
    /// </summary>
    public static class ItemMeasures
    {
        /// <summary>The size that counts: unknown ones get the size most such things have.</summary>
        public static ItemSize SizeOf(ItemRecord item) =>
            item.Size != ItemSize.Unknown && Enum.IsDefined(typeof(ItemSize), item.Size) ? item.Size
            : item.Consumable ? ItemSize.Small : ItemSize.Medium;

        public static ItemWeight WeightOf(ItemRecord item) =>
            item.Weight != ItemWeight.Unknown && Enum.IsDefined(typeof(ItemWeight), item.Weight) ? item.Weight
            : item.Consumable ? ItemWeight.Light : ItemWeight.Normal;

        /// <summary>Squares in the bag, lying as it lies when not turned.</summary>
        public static (int Width, int Height) Squares(ItemSize size)
        {
            switch (size)
            {
                case ItemSize.Tiny: return (1, 1);
                case ItemSize.Small: return (1, 2);
                case ItemSize.Large: return (2, 3);
                case ItemSize.Huge: return (3, 4);
                case ItemSize.Rod: return (3, 1);
                case ItemSize.Pole: return (4, 1);
                default: return (2, 2);
            }
        }

        public static (int Width, int Height) Squares(ItemRecord item, bool turned)
        {
            (int width, int height) = Squares(SizeOf(item));
            return turned ? (height, width) : (width, height);
        }

        /// <summary>Weight of one piece. A tiny thing is never very heavy, whatever the answer said.</summary>
        public static int Grams(ItemRecord item)
        {
            int grams;
            switch (WeightOf(item))
            {
                case ItemWeight.VeryLight: grams = 100; break;
                case ItemWeight.Light: grams = 500; break;
                case ItemWeight.Heavy: grams = 6000; break;
                case ItemWeight.VeryHeavy: grams = 15000; break;
                default: grams = 2000; break;
            }
            ItemSize size = SizeOf(item);
            return Math.Min(grams, size == ItemSize.Tiny ? 1000 : size == ItemSize.Small || size == ItemSize.Rod ? 6000 : 15000);
        }

        /// <summary>Longest side in the world. Small things are a little bigger than in life, so that one finds them.</summary>
        public static float Metres(ItemRecord item)
        {
            switch (SizeOf(item))
            {
                case ItemSize.Tiny: return 0.3f;
                case ItemSize.Small: return 0.4f;
                case ItemSize.Rod: return 0.65f;
                case ItemSize.Large: return 0.75f;
                case ItemSize.Huge: return 1f;
                case ItemSize.Pole: return 1.3f;
                default: return 0.55f;
            }
        }

        /// <summary>A size word from a model answer; anything else is <see cref="ItemSize.Unknown"/>.</summary>
        public static ItemSize ParseSize(string word) => Parse<ItemSize>(word);

        public static ItemWeight ParseWeight(string word) => Parse<ItemWeight>(word);

        private static T Parse<T>(string word) where T : struct, Enum
        {
            string plain = (word ?? "").Replace("_", "").Replace(" ", "").Replace("-", "").Trim();
            foreach (T value in (T[])Enum.GetValues(typeof(T)))
                if (string.Equals(value.ToString(), plain, StringComparison.OrdinalIgnoreCase)) return value;
            return default; // Numbers too: Enum.TryParse would take "7".
        }
    }
}
