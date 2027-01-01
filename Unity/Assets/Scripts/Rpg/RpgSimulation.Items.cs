using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// How items change hands. Everything that gives the player something goes through <see cref="Receive"/>: it
    /// lands in the bag (<see cref="ItemBag"/>) or, when nothing fits, on the ground beside the player.
    /// </summary>
    public static partial class RpgSimulation
    {
        /// <summary>How far the player reaches to give something, in metres; as far as talking with F.</summary>
        public const float GiveReach = 4.5f;

        /// <summary>Picks up an item, and with it the equal ones of a pile that was put down in one go.</summary>
        public static SimulationResult PickupItem(WorldRepository repo, string actorId, string itemId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot pick up items.");
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item))
                    return SimulationResult.Fail("UNKNOWN_ITEM", "Item does not exist.");
                if (!string.IsNullOrEmpty(item.OwnerEntityId))
                    return SimulationResult.Fail("ALREADY_OWNED", $"{item.Name} is already carried by someone.");
                if (!string.Equals(item.RegionId, actor.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("NOT_IN_REGION", $"{item.Name} is not in this area.");
                if (!Take(repo, actor, item))
                {
                    (int width, int height) = ItemMeasures.Squares(item, false);
                    return SimulationResult.Fail("NO_ROOM",
                        $"{item.Name} does not fit in your bag: it needs {width} x {height} free squares side by side. Move or drop something first.");
                }

                var taken = new List<ItemRecord> { item };
                foreach (ItemRecord other in repo.Items.Values)
                    if (string.IsNullOrEmpty(other.OwnerEntityId) && string.Equals(other.RegionId, actor.RegionId, StringComparison.OrdinalIgnoreCase) &&
                        ItemBag.SameKind(item, other) && Distance(item.Position, other.Position) < 0.01f && Take(repo, actor, other)) taken.Add(other);

                string what = Count(taken);
                repo.AdvanceTime(1);
                DurableEvent ev = repo.RecordEvent("item.pickup", $"{actor.Name} picked up {what}.", actor.Id, item.Id);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"Picked up {what}.", eventId: ev.Id);
            }
        }

        public static SimulationResult TransferItem(WorldRepository repo, string fromEntityId, string toEntityId, string itemId) =>
            TransferItems(repo, fromEntityId, toEntityId, new[] { itemId });

        /// <summary>One gift, also when it is a pile of several equal items.</summary>
        public static SimulationResult TransferItems(WorldRepository repo, string fromEntityId, string toEntityId, IReadOnlyList<string> itemIds)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(fromEntityId, out CharacterRecord sender) || sender.IsDefeated)
                    return SimulationResult.Fail("INVALID_SENDER", "Sender cannot transfer items.");
                if (!repo.Characters.TryGetValue(toEntityId, out CharacterRecord receiver) || receiver.IsDefeated)
                    return SimulationResult.Fail("INVALID_RECEIVER", "Recipient cannot receive items.");
                if (!string.Equals(sender.RegionId, receiver.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("OUT_OF_RANGE", "Both characters must be in the same area.");
                List<ItemRecord> items = Owned(repo, sender, itemIds);
                if (items == null)
                    return SimulationResult.Fail("NOT_OWNED", $"{sender.Name} does not possess that item.");

                string what = Count(items), where = "";
                foreach (ItemRecord item in items)
                {
                    sender.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
                    string note = Receive(repo, receiver, item);
                    if (note.Length > 0) where = note;
                }
                AdjustRelationship(receiver, sender.Id, trustDelta: 1, fearDelta: 0, note: $"Received {what}");
                repo.AdvanceTime(2);
                DurableEvent ev = repo.RecordEvent("item.transfer", $"{sender.Name} gave {what} to {receiver.Name}.{where}", sender.Id, receiver.Id);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"{sender.Name} gave {what} to {receiver.Name}.{where}", eventId: ev.Id);
            }
        }

        /// <summary>Puts carried items down beside the one who carries them.</summary>
        /// <param name="at">A spot the caller checked (on a floor or a bridge); null finds one on the land.</param>
        public static SimulationResult DropItems(WorldRepository repo, string actorId, IReadOnlyList<string> itemIds, Vec3Data at = null)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor))
                    return SimulationResult.Fail("INVALID_ACTOR", "Nobody is there to put it down.");
                List<ItemRecord> items = Owned(repo, actor, itemIds);
                if (items == null) return SimulationResult.Fail("NOT_OWNED", "You do not have that item.");
                foreach (ItemRecord item in items) // A pile stays a pile.
                    PutDown(repo, actor, item, at ?? (item != items[0] && ItemBag.SameKind(item, items[0]) ? items[0].Position : null));
                string what = Count(items);
                repo.AdvanceTime(1);
                DurableEvent ev = repo.RecordEvent("item.drop", $"{actor.Name} put {what} on the ground.", actor.Id, items[0].Id);
                repo.BumpSceneVersion();
                float far = Distance(actor.Position, items[0].Position);
                return SimulationResult.Success(far > 6f
                    ? $"Put down {what}. There was no dry, free ground here, so it lies {far:0} metres away."
                    : $"Put down {what}.", eventId: ev.Id);
            }
        }

        public static SimulationResult UseConsumableOrItem(WorldRepository repo, string actorId, string itemId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot use items right now.");
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item) ||
                    !string.Equals(item.OwnerEntityId, actor.Id, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("NOT_OWNED", "You do not have that item.");

                if (item.Consumable && item.RestoreAmount > 0)
                {
                    string resId = string.IsNullOrWhiteSpace(item.RestoreResourceId)
                        ? ProgressionKernel.GetIntegrityResourceId(repo.Manifest)
                        : item.RestoreResourceId;
                    int gained = ProgressionKernel.ModifyResource(actor, repo.Manifest, resId, item.RestoreAmount);
                    actor.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
                    repo.KeepRemoved("item", item);
                    repo.Items.Remove(item.Id);
                    repo.AdvanceTime(1);
                    DurableEvent healEv = repo.RecordEvent("item.consume", $"{actor.Name} used {item.Name} (+{gained} restored).", actor.Id, item.Id);
                    repo.BumpSceneVersion();
                    return SimulationResult.Success($"Used {item.Name} (+{gained} restored).", eventId: healEv.Id);
                }

                return SimulationResult.Success($"Readied {item.Name}: {item.Description}");
            }
        }

        /// <summary>Moves items inside the player's bag. No game time passes and nobody hears about it.</summary>
        public static SimulationResult ArrangeItems(WorldRepository repo, IReadOnlyList<string> itemIds, int x, int y, bool turned)
        {
            lock (repo.SyncRoot)
            {
                CharacterRecord player = repo.Player;
                List<ItemRecord> items = player == null ? null : Owned(repo, player, itemIds);
                if (items == null) return SimulationResult.Fail("NOT_OWNED", "You do not have that item.");
                if (!ItemBag.Move(Carried(repo, player), items, x, y, turned))
                    return SimulationResult.Fail("NO_ROOM", $"{items[0].Name} does not fit there.");
                return SimulationResult.Success("");
            }
        }

        /// <summary>
        /// Gives an item that nobody has to a character. What does not fit in the player's bag lies on the ground
        /// beside the player; then the sentence about it is returned, else "".
        /// </summary>
        public static string Receive(WorldRepository repo, CharacterRecord receiver, ItemRecord item)
        {
            lock (repo.SyncRoot)
            {
                if (Take(repo, receiver, item)) return "";
                PutDown(repo, receiver, item, null);
                return $" It does not fit in {receiver.Name}'s bag, so it lies on the ground nearby.";
            }
        }

        /// <summary>Everything a character who leaves the world had stays where they stood.</summary>
        public static void LeaveBelongings(WorldRepository repo, CharacterRecord owner)
        {
            lock (repo.SyncRoot)
                foreach (ItemRecord item in Carried(repo, owner)) PutDown(repo, owner, item, null);
        }

        /// <summary>
        /// A loaded save: every carried item gets a spot in the bag. What does not fit lies on the ground beside
        /// the player. Returns those items. Takes a moment when the ground is not computed yet.
        /// </summary>
        public static List<ItemRecord> PackBag(WorldRepository repo)
        {
            lock (repo.SyncRoot)
            {
                CharacterRecord player = repo.Player;
                if (player == null) return new List<ItemRecord>();
                List<ItemRecord> left = ItemBag.Arrange(Carried(repo, player));
                foreach (ItemRecord item in left) PutDown(repo, player, item, null);
                return left;
            }
        }

        /// <summary>The records of everything a character has, in the order they got it.</summary>
        public static List<ItemRecord> Carried(WorldRepository repo, CharacterRecord owner)
        {
            var items = new List<ItemRecord>();
            lock (repo.SyncRoot)
                foreach (string id in owner.InventoryItemIds)
                    if (repo.Items.TryGetValue(id, out ItemRecord item)) items.Add(item);
            return items;
        }

        private static bool Take(WorldRepository repo, CharacterRecord receiver, ItemRecord item)
        {
            item.Bag = null; // Only the player's things have a spot.
            if (receiver.Kind == EntityKind.Player && !ItemBag.Add(Carried(repo, receiver), item)) return false;
            item.OwnerEntityId = receiver.Id;
            item.RegionId = "";
            if (!receiver.InventoryItemIds.Contains(item.Id, StringComparer.OrdinalIgnoreCase)) receiver.InventoryItemIds.Add(item.Id);
            return true;
        }

        private static void PutDown(WorldRepository repo, CharacterRecord from, ItemRecord item, Vec3Data at)
        {
            from.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
            item.Position = at != null ? new Vec3Data(at.X, at.Y, at.Z) : SpotBeside(repo, from);
            item.OwnerEntityId = "";
            item.RegionId = from.RegionId;
            item.Bag = null;
        }

        /// <summary>
        /// Dry, free ground in front of somebody or as near as possible. On a floor or a bridge it is where the
        /// player stands, because the land below is no place to put things.
        /// </summary>
        private static Vec3Data SpotBeside(WorldRepository repo, CharacterRecord who)
        {
            Vec3Data here = who.Position ?? new Vec3Data();
            if (who.Kind == EntityKind.Player && repo.PlayerFloor > 0.05f) return new Vec3Data(here.X, repo.PlayerFloor, here.Z);
            if (!repo.Regions.TryGetValue(who.RegionId ?? "", out RegionRecord region)) return new Vec3Data(here.X, 0f, here.Z);
            var taken = new List<Vector3>(); // x, z, radius
            foreach (PropRecord prop in region.Props)
                taken.Add(new Vector3(prop.Position.X, prop.Position.Z, Math.Max(prop.Scale?.X ?? 1f, prop.Scale?.Z ?? 1f) * 0.6f));
            foreach (CharacterRecord person in repo.Characters.Values)
                if (string.Equals(person.RegionId, region.Id, StringComparison.OrdinalIgnoreCase) && person.Position != null)
                    taken.Add(new Vector3(person.Position.X, person.Position.Z, 0.5f));
            foreach (ItemRecord other in repo.Items.Values)
                if (string.IsNullOrEmpty(other.OwnerEntityId) && string.Equals(other.RegionId, region.Id, StringComparison.OrdinalIgnoreCase) && other.Position != null)
                    taken.Add(new Vector3(other.Position.X, other.Position.Z, 0.2f));
            float yaw = who.FacingYaw * Mathf.Deg2Rad;
            PlaceGround ground = repo.GroundOf(region);
            Vector2 spot = ground.FreePoint(new Vector2(here.X + Mathf.Sin(yaw) * 1.1f, here.Z + Mathf.Cos(yaw) * 1.1f), 0.35f, taken);
            if (!ground.IsDry(spot.x, spot.y) && region.SpawnPoint != null) spot = new Vector2(region.SpawnPoint.X, region.SpawnPoint.Z); // The middle of a lake.
            return new Vec3Data(spot.x, 0f, spot.y);
        }

        /// <summary>The records of these items; null when one of them is not the owner's or none is named.</summary>
        private static List<ItemRecord> Owned(WorldRepository repo, CharacterRecord owner, IReadOnlyList<string> itemIds)
        {
            var items = new List<ItemRecord>();
            foreach (string id in itemIds)
            {
                if (!repo.Items.TryGetValue(id ?? "", out ItemRecord item) ||
                    !string.Equals(item.OwnerEntityId, owner.Id, StringComparison.OrdinalIgnoreCase)) return null;
                items.Add(item);
            }
            return items.Count > 0 ? items : null;
        }

        private static string Count(List<ItemRecord> items) => items.Count == 1 ? items[0].Name : $"{items.Count} x {items[0].Name}";

        private static float Distance(Vec3Data a, Vec3Data b) => a == null || b == null ? 0f : new Vector2(a.X - b.X, a.Z - b.Z).magnitude;
    }
}
