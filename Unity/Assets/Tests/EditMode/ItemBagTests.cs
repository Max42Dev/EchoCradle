using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EchoCradle.Rpg;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class ItemBagTests
    {
        private string _folder;

        [SetUp]
        public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "EchoCradleBag-" + Guid.NewGuid().ToString("N"));

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        private static ItemRecord Item(string id, ItemSize size = ItemSize.Medium, ItemWeight weight = ItemWeight.Normal, string name = null) =>
            new ItemRecord { Id = id, Name = name ?? id, Description = "A thing.", Size = size, Weight = weight };

        private static ItemRecord[] One(ItemRecord item) => new[] { item };

        private static (int, int, bool)? At(ItemRecord item) => item.Bag == null ? ((int, int, bool)?)null : (item.Bag.X, item.Bag.Y, item.Bag.Turned);

        /// <summary>A flat place with the player, a friend near by and somebody in another place.</summary>
        private WorldRepository World()
        {
            var repo = new WorldRepository();
            RulesManifest rules = WorldGenerationCoordinator.BuildFallbackManifest("Clockwork", 7u);
            repo.InitializeNew(new CampaignData { SaveId = "bag", Seed = 7u, WorldTheme = "Clockwork" }, rules, _folder);
            repo.Regions["region.a"] = new RegionRecord { Id = "region.a", Name = "Square", SpawnPoint = new Vec3Data(20f, 0f, 20f) };
            repo.Regions["region.b"] = new RegionRecord { Id = "region.b", Name = "Far", PlaceX = 1 };
            repo.Campaign.CurrentRegionId = "region.a";
            void Person(string id, EntityKind kind, string region, float x)
            {
                var person = new CharacterRecord { Id = id, Name = id, Kind = kind, RegionId = region, Position = new Vec3Data(x, 0f, 0f) };
                ProgressionKernel.InitializeEntityProgression(person, rules, level: 1);
                repo.Characters[id] = person;
            }
            Person("player.main", EntityKind.Player, "region.a", 10f);
            Person("npc.mira", EntityKind.Npc, "region.a", 12f);
            Person("npc.far", EntityKind.Npc, "region.b", 0f);
            return repo;
        }

        private static ItemRecord Put(WorldRepository repo, ItemRecord item, string owner = "")
        {
            repo.Items[item.Id] = item;
            if (owner.Length == 0) item.RegionId = "region.a";
            else RpgSimulation.Receive(repo, repo.Characters[owner], item);
            return item;
        }

        private static void FillBag(WorldRepository repo)
        {
            for (int i = 0; i < 15; i++) Put(repo, Item("filler." + i, ItemSize.Medium, ItemWeight.VeryLight), "player.main");
        }

        // ---------------- grid ----------------

        [Test]
        public void NewItems_TakeTheFirstFreeSquares_AndNeverOverlap()
        {
            var carried = new List<ItemRecord>();
            foreach (ItemSize size in new[] { ItemSize.Large, ItemSize.Pole, ItemSize.Tiny, ItemSize.Huge, ItemSize.Rod, ItemSize.Small, ItemSize.Medium })
            {
                ItemRecord item = Item(size.ToString(), size);
                Assert.That(ItemBag.Add(carried, item), Is.True, size.ToString());
                carried.Add(item);
            }
            Assert.That(At(carried[0]), Is.EqualTo((0, 0, false)));
            Assert.That(At(carried[1]), Is.EqualTo((2, 0, false)));
            var squares = new HashSet<(int, int)>();
            foreach (ItemRecord item in carried)
            {
                (int w, int h) = ItemMeasures.Squares(item, item.Bag.Turned);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        Assert.That(squares.Add((item.Bag.X + x, item.Bag.Y + y)), Is.True, item.Id);
                        Assert.That(item.Bag.X + x, Is.LessThan(ItemBag.Columns));
                        Assert.That(item.Bag.Y + y, Is.LessThan(ItemBag.Rows));
                    }
            }
        }

        [Test]
        public void ALongItem_IsTurnedWhenItOnlyFitsUpright()
        {
            var carried = new List<ItemRecord>();
            for (int i = 0; i < 12; i++) // Columns 0-8 are full, one column of six is free.
            {
                ItemRecord rod = Item("rod" + i, ItemSize.Rod);
                carried.Add(rod);
                Assert.That(ItemBag.Move(carried, One(rod), i % 3 * 3, i / 3, false), Is.True);
            }
            for (int i = 12; i < 18; i++)
            {
                ItemRecord rod = Item("rod" + i, ItemSize.Rod);
                carried.Add(rod);
                Assert.That(ItemBag.Move(carried, One(rod), i % 3 * 3, i / 3, false), Is.True);
            }
            ItemRecord pole = Item("pole", ItemSize.Pole);
            Assert.That(ItemBag.Add(carried, pole), Is.True);
            Assert.That(At(pole), Is.EqualTo((9, 0, true)));
        }

        [Test]
        public void Moving_IsRefusedOverTheEdgeAndOntoOthers_AndThenChangesNothing()
        {
            ItemRecord a = Item("a"), b = Item("b", ItemSize.Pole);
            var carried = new List<ItemRecord> { a, b };
            Assert.That(ItemBag.Move(carried, One(a), 0, 0, false), Is.True);
            Assert.That(ItemBag.Move(carried, One(b), 4, 0, false), Is.True);
            foreach ((int x, int y, bool turned) in new[] { (-1, 0, false), (7, 0, false), (1, 1, false), (0, 3, true), (9, 3, true) })
            {
                Assert.That(ItemBag.CanPlace(carried, One(b), x, y, turned), Is.False, $"{x},{y}");
                Assert.That(ItemBag.Move(carried, One(b), x, y, turned), Is.False, $"{x},{y}");
                Assert.That(At(b), Is.EqualTo((4, 0, false)));
            }
            Assert.That(ItemBag.Move(carried, One(b), 9, 2, true), Is.True, "upright at the right edge");
            Assert.That(ItemBag.Move(carried, One(b), 9, 1, true), Is.True, "over its own old squares");
        }

        [Test]
        public void EqualItems_ShareOneSpot_UpToTheLimit()
        {
            var carried = new List<ItemRecord>();
            for (int i = 0; i < ItemBag.PileLimit + 1; i++)
            {
                ItemRecord berry = Item("berry" + i, ItemSize.Tiny, ItemWeight.VeryLight, "Berry");
                Assert.That(ItemBag.Add(carried, berry), Is.True);
                carried.Add(berry);
            }
            Assert.That(ItemBag.PileSize(carried, carried[0]), Is.EqualTo(ItemBag.PileLimit));
            Assert.That(At(carried[ItemBag.PileLimit]), Is.EqualTo((1, 0, false)), "the next one starts a new pile");

            // One is taken out, and put back.
            Assert.That(ItemBag.Move(carried, One(carried[3]), 5, 5, false), Is.True);
            Assert.That(ItemBag.PileSize(carried, carried[0]), Is.EqualTo(ItemBag.PileLimit - 1));
            Assert.That(ItemBag.Move(carried, One(carried[3]), 0, 0, false), Is.True);
            Assert.That(ItemBag.PileSize(carried, carried[0]), Is.EqualTo(ItemBag.PileLimit));
            Assert.That(ItemBag.Move(carried, One(carried[ItemBag.PileLimit]), 0, 0, false), Is.False, "the pile is full");

            ItemRecord other = Item("x", ItemSize.Tiny, ItemWeight.VeryLight, "Berry");
            other.Description = "A poisonous one.";
            Assert.That(ItemBag.Add(carried, other), Is.True);
            carried.Add(other);
            Assert.That(ItemBag.PileSize(carried, other), Is.EqualTo(1), "only equal things are piled");
        }

        [Test]
        public void Arrange_KeepsGoodSpots_RepairsBadOnes_AndReturnsWhatDoesNotFit()
        {
            ItemRecord good = Item("good"), overlapping = Item("overlapping"), outside = Item("outside"), none = Item("none");
            good.Bag = new BagSpot { X = 4, Y = 2 };
            overlapping.Bag = new BagSpot { X = 5, Y = 3 };
            outside.Bag = new BagSpot { X = 9, Y = 5 };
            var carried = new List<ItemRecord> { good, overlapping, outside, none };
            Assert.That(ItemBag.Arrange(carried), Is.Empty);
            Assert.That(At(good), Is.EqualTo((4, 2, false)));
            Assert.That(carried.All(i => i.Bag != null));
            string first = string.Join(";", carried.Select(i => At(i).ToString()));
            Assert.That(ItemBag.Arrange(carried), Is.Empty);
            Assert.That(string.Join(";", carried.Select(i => At(i).ToString())), Is.EqualTo(first), "a tidy bag stays as it is");

            List<ItemRecord> many = Enumerable.Range(0, 20).Select(i => Item("m" + i)).ToList();
            List<ItemRecord> left = ItemBag.Arrange(many);
            Assert.That(left.Count, Is.EqualTo(5), "15 items of 2 x 2 fill 10 x 6");
            Assert.That(left.All(i => i.Bag == null));
        }

        // ---------------- weight ----------------

        [TestCase(0, Burden.None)]
        [TestCase(30000, Burden.None)]
        [TestCase(30001, Burden.NoRunning)]
        [TestCase(33000, Burden.NoRunning)]
        [TestCase(33001, Burden.NoMoving)]
        public void Burden_HasTwoSteps(int grams, Burden expected) => Assert.That(ItemBag.BurdenOf(grams), Is.EqualTo(expected));

        [Test]
        public void SizeAndWeight_FromAModel_AreCheckedAndLimited()
        {
            Assert.That(ItemMeasures.ParseSize("pole"), Is.EqualTo(ItemSize.Pole));
            Assert.That(ItemMeasures.ParseWeight("very_heavy"), Is.EqualTo(ItemWeight.VeryHeavy));
            Assert.That(ItemMeasures.ParseWeight("Very heavy"), Is.EqualTo(ItemWeight.VeryHeavy));
            foreach (string bad in new[] { null, "", "gigantic", "3", "-1", "99", "tiny,small" })
            {
                Assert.That(ItemMeasures.ParseSize(bad), Is.EqualTo(ItemSize.Unknown), bad);
                Assert.That(ItemMeasures.ParseWeight(bad), Is.EqualTo(ItemWeight.Unknown), bad);
            }
            var potion = new ItemRecord { Consumable = true };
            var tool = new ItemRecord { Size = (ItemSize)77, Weight = (ItemWeight)77 };
            Assert.That(ItemMeasures.Squares(potion, false), Is.EqualTo((1, 2)));
            Assert.That(ItemMeasures.Grams(potion), Is.EqualTo(500));
            Assert.That(ItemMeasures.Squares(tool, false), Is.EqualTo((2, 2)));
            Assert.That(ItemMeasures.Grams(tool), Is.EqualTo(2000));
            Assert.That(ItemMeasures.Grams(Item("coin", ItemSize.Tiny, ItemWeight.VeryHeavy)), Is.EqualTo(1000), "no tiny thing weighs 15 kg");
            foreach (ItemSize size in Enum.GetValues(typeof(ItemSize)))
            {
                (int w, int h) = ItemMeasures.Squares(size);
                Assert.That(w >= 1 && h >= 1 && Math.Max(w, h) <= ItemBag.Rows, size + " fits lying and upright");
            }
        }

        [Test]
        public void TheModelsAreAskedForExactlyTheWordsTheGameKnows()
        {
            JObject region = EchoCradle.Prompts.PromptLibrary.Game.Json<JObject>("world/region.schema");
            JArray tools = EchoCradle.Prompts.PromptLibrary.Game.Json<JArray>("god/command.tools");
            JToken spawn = tools.Single(t => (string)t["function"]["name"] == "god_spawn_item")["function"]["parameters"];
            foreach (JToken owner in new[] { region["properties"]["items"]["items"], spawn })
            {
                Assert.That(owner["required"].Values<string>(), Is.SupersetOf(new[] { "size", "weight" }));
                Assert.That(owner["properties"]["size"]["enum"].Values<string>().Select(ItemMeasures.ParseSize),
                    Is.EquivalentTo(((ItemSize[])Enum.GetValues(typeof(ItemSize))).Where(s => s != ItemSize.Unknown)));
                Assert.That(owner["properties"]["weight"]["enum"].Values<string>().Select(ItemMeasures.ParseWeight),
                    Is.EquivalentTo(((ItemWeight[])Enum.GetValues(typeof(ItemWeight))).Where(w => w != ItemWeight.Unknown)));
            }
        }

        // ---------------- changing hands ----------------

        [Test]
        public void PickingUp_IsStoppedByRoom_NotByWeight()
        {
            WorldRepository repo = World();
            for (int i = 0; i < 4; i++)
            {
                Put(repo, Item("stone" + i, ItemSize.Large, ItemWeight.VeryHeavy));
                Assert.That(RpgSimulation.PickupItem(repo, "player.main", "stone" + i).Ok, Is.True);
            }
            Assert.That(ItemBag.BurdenOf(ItemBag.Grams(RpgSimulation.Carried(repo, repo.Player))), Is.EqualTo(Burden.NoMoving));

            repo = World();
            FillBag(repo);
            ItemRecord coin = Put(repo, Item("coin", ItemSize.Tiny));
            SimulationResult full = RpgSimulation.PickupItem(repo, "player.main", "coin");
            Assert.That(full.Ok, Is.False);
            Assert.That(full.Code, Is.EqualTo("NO_ROOM"));
            Assert.That(full.Message, Does.Contain("does not fit"));
            Assert.That(coin.OwnerEntityId, Is.Empty);
            Assert.That(coin.RegionId, Is.EqualTo("region.a"), "it still lies there");
            Assert.That(repo.Player.InventoryItemIds, Has.None.EqualTo("coin"));
        }

        [Test]
        public void AGiftThatDoesNotFit_LiesBesideThePlayer()
        {
            WorldRepository repo = World();
            FillBag(repo);
            ItemRecord lantern = Put(repo, Item("lantern", ItemSize.Large), "npc.mira");
            Assert.That(lantern.Bag, Is.Null, "only the player's things have a spot");
            SimulationResult gift = RpgSimulation.TransferItem(repo, "npc.mira", "player.main", "lantern");
            Assert.That(gift.Ok, Is.True);
            Assert.That(gift.Message, Does.Contain("lies on the ground"));
            Assert.That(repo.Characters["npc.mira"].InventoryItemIds, Is.Empty);
            Assert.That(lantern.OwnerEntityId, Is.Empty);
            Assert.That(lantern.RegionId, Is.EqualTo("region.a"));
            Assert.That(new Vector2(lantern.Position.X - 10f, lantern.Position.Z).magnitude, Is.LessThan(4f));
            Assert.That(RpgSimulation.PickupItem(repo, "player.main", "lantern").Code, Is.EqualTo("NO_ROOM"));
            RpgSimulation.DropItems(repo, "player.main", new[] { "filler.0", "filler.1", "filler.5", "filler.6" });
            Assert.That(RpgSimulation.PickupItem(repo, "player.main", "lantern").Ok, Is.True);
        }

        [Test]
        public void GivingAPile_IsOneEventThatTheReceiverKnows()
        {
            WorldRepository repo = World();
            string[] ids = Enumerable.Range(0, 3).Select(i => Put(repo, Item("berry" + i, ItemSize.Tiny, ItemWeight.VeryLight, "Berry"), "player.main").Id).ToArray();
            int events = repo.Events.Count;
            Assert.That(RpgSimulation.TransferItems(repo, "player.main", "npc.far", ids).Code, Is.EqualTo("OUT_OF_RANGE"));
            Assert.That(RpgSimulation.TransferItems(repo, "player.main", "npc.mira", new[] { "berry0", "nothing" }).Code, Is.EqualTo("NOT_OWNED"));
            Assert.That(repo.Player.InventoryItemIds.Count, Is.EqualTo(3), "a refused gift changes nothing");

            Assert.That(RpgSimulation.TransferItems(repo, "player.main", "npc.mira", ids).Ok, Is.True);
            CharacterRecord mira = repo.Characters["npc.mira"];
            Assert.That(mira.InventoryItemIds, Is.EquivalentTo(ids));
            Assert.That(ids.All(id => repo.Items[id].Bag == null && repo.Items[id].OwnerEntityId == "npc.mira"));
            Assert.That(repo.Player.InventoryItemIds, Is.Empty);
            Assert.That(repo.Events.Count, Is.EqualTo(events + 1));
            Assert.That(repo.Events.Last().Kind, Is.EqualTo("item.transfer"));
            Assert.That(repo.Knowledge["npc.mira"].Entries.Last().Summary, Does.Contain("3 x Berry"));
            Assert.That(mira.Relationships["player.main"].Trust, Is.EqualTo(1));
        }

        [Test]
        public void DroppedThings_LieInFrontOfThePlayer_ApartFromEachOther_AndCanBeTakenAgain()
        {
            WorldRepository repo = World();
            repo.Player.FacingYaw = 90f;
            repo.Regions["region.a"].Props.Add(new PropRecord { Id = "prop.well", Position = new Vec3Data(10f, 0f, 2f), Scale = new Vec3Data(2f, 2f, 2f) });
            string[] ids = Enumerable.Range(0, 5).Select(i => Put(repo, Item("thing" + i), "player.main").Id).ToArray();
            Assert.That(RpgSimulation.DropItems(repo, "npc.mira", ids).Code, Is.EqualTo("NOT_OWNED"));
            Assert.That(RpgSimulation.DropItems(repo, "player.main", ids).Ok, Is.True);
            List<Vector2> spots = ids.Select(id => new Vector2(repo.Items[id].Position.X, repo.Items[id].Position.Z)).ToList();
            for (int i = 0; i < spots.Count; i++)
            {
                Assert.That((spots[i] - new Vector2(10f, 0f)).magnitude, Is.InRange(0.8f, 6f));
                Assert.That((spots[i] - new Vector2(10f, 2f)).magnitude, Is.GreaterThan(1.2f), "not in the well");
                for (int j = 0; j < i; j++) Assert.That((spots[i] - spots[j]).magnitude, Is.GreaterThan(0.5f));
            }
            Assert.That(repo.Player.InventoryItemIds, Is.Empty);
            Assert.That(repo.Events.Last().Kind, Is.EqualTo("item.drop"));
            foreach (string id in ids) Assert.That(RpgSimulation.PickupItem(repo, "player.main", id).Ok, Is.True);
        }

        [Test]
        public void APilePutDown_StaysAPile_AndIsPickedUpInOneGo()
        {
            WorldRepository repo = World();
            string[] ids = Enumerable.Range(0, 4).Select(i => Put(repo, Item("berry" + i, ItemSize.Tiny, ItemWeight.VeryLight, "Berry"), "player.main").Id).ToArray();
            RpgSimulation.DropItems(repo, "player.main", ids);
            Assert.That(ids.Select(id => (repo.Items[id].Position.X, repo.Items[id].Position.Z)).Distinct().Count(), Is.EqualTo(1));
            Assert.That(RpgSimulation.PickupItem(repo, "player.main", "berry2").Message, Does.Contain("4 x Berry"));
            Assert.That(repo.Player.InventoryItemIds, Is.EquivalentTo(ids));
        }

        [Test]
        public void DroppedThings_StayOutOfWaterAndHouses_AndOnTheFloorThePlayerStandsOn()
        {
            WorldRepository repo = World();
            RegionRecord region = repo.Regions["region.a"];
            region.Map = new GridMap();
            PlaceGround ground = PlaceGround.Flat.Copy();
            for (int z = 0; z < PlaceGround.Points; z++)
                for (int x = 0; x < PlaceGround.Points; x++)
                    if (x - PlaceGround.Half > 8) ground.Water[PlaceGround.Index(x, z)] = ground.Heights[PlaceGround.Index(x, z)] + 2f; // A lake around the player.
            repo.KeepGround(region.Id, ground);
            ItemRecord thing = Put(repo, Item("thing"), "player.main");
            Assert.That(RpgSimulation.DropItems(repo, "player.main", new[] { "thing" }).Ok, Is.True);
            Assert.That(ground.IsDry(thing.Position.X, thing.Position.Z), Is.True);

            repo.SetFloor("player.main", 0.4f); // Now on a jetty.
            Assert.That(RpgSimulation.PickupItem(repo, "player.main", "thing").Ok, Is.True);
            RpgSimulation.DropItems(repo, "player.main", new[] { "thing" });
            Assert.That((thing.Position.X, thing.Position.Y), Is.EqualTo((10f, 0.4f)));
            RpgSimulation.PickupItem(repo, "player.main", "thing");
            RpgSimulation.DropItems(repo, "player.main", new[] { "thing" }, new Vec3Data(10.9f, 0.5f, 0f));
            Assert.That((thing.Position.X, thing.Position.Y), Is.EqualTo((10.9f, 0.5f)), "a spot the game checked is used as it is");
        }

        [Test]
        public void UsingUpOneOfAPile_LeavesTheOthers()
        {
            WorldRepository repo = World();
            for (int i = 0; i < 2; i++)
            {
                ItemRecord berry = Item("berry" + i, ItemSize.Tiny, ItemWeight.VeryLight, "Berry");
                berry.Consumable = true;
                berry.RestoreAmount = 1;
                Put(repo, berry, "player.main");
            }
            Assert.That(RpgSimulation.UseConsumableOrItem(repo, "player.main", "berry1").Ok, Is.True);
            List<ItemRecord> carried = RpgSimulation.Carried(repo, repo.Player);
            Assert.That(carried.Single().Id, Is.EqualTo("berry0"));
            Assert.That(At(carried[0]), Is.EqualTo((0, 0, false)));
        }

        [Test]
        public void GodMode_UsesTheSameBag()
        {
            WorldRepository repo = World();
            var god = new GodModeAgentService(ScriptedModel.Missing);
            JObject Spawn(string name, string size, string weight) => god.ExecuteGodTool(repo, "god_spawn_item", new JObject
            {
                ["name"] = name, ["description"] = "Made by wish.", ["give_to_player"] = true, ["tag"] = "tool", ["bonus_or_heal"] = 1, ["size"] = size, ["weight"] = weight
            }, new List<string>());
            ItemRecord rod = repo.Items[(string)Spawn("Fishing Rod", "pole", "light")["item_id"]];
            Assert.That((rod.Size, rod.Weight), Is.EqualTo((ItemSize.Pole, ItemWeight.Light)));
            Assert.That(At(rod), Is.EqualTo((0, 0, false)));
            Assert.That(rod.RegionId, Is.Empty);

            // A new name takes it out of its pile.
            ItemRecord second = repo.Items[(string)Spawn("Fishing Rod", "pole", "light")["item_id"]];
            Assert.That(ItemBag.SamePile(rod, second), Is.True);
            god.ExecuteGodTool(repo, "god_recolor_or_relabel", new JObject { ["target_id"] = second.Id, ["new_label"] = "Golden Rod" }, new List<string>());
            Assert.That(ItemBag.SamePile(rod, second), Is.False);

            FillBag(repo);
            var log = new List<string>();
            JObject late = Spawn("Anvil", "huge", "very_heavy");
            Assert.That((string)late["message"], Does.Contain("lies on the ground"));
            Assert.That(repo.Items[(string)late["item_id"]].RegionId, Is.EqualTo("region.a"));

            // Somebody who is removed leaves the gifts behind.
            RpgSimulation.TransferItem(repo, "player.main", "npc.mira", rod.Id);
            god.ExecuteGodTool(repo, "god_delete_object", new JObject { ["target_id"] = "npc.mira" }, log);
            Assert.That((rod.OwnerEntityId, rod.RegionId), Is.EqualTo(("", "region.a")));
        }

        // ---------------- saves ----------------

        [Test]
        public void OldSave_GetsSpots_AndLosesNothing_AndANewOneKeepsThem()
        {
            WorldRepository repo = World();
            for (int i = 0; i < 20; i++) // As an older game stored them: no size, no weight, no spot.
            {
                string id = "old" + i.ToString("00");
                repo.Items[id] = new ItemRecord { Id = id, Name = id, OwnerEntityId = "player.main" };
                repo.Player.InventoryItemIds.Add(id);
            }
            repo.SaveToDisk();
            foreach (string file in Directory.GetFiles(Path.Combine(_folder, "items"), "*.json"))
            {
                JObject item = JObject.Parse(File.ReadAllText(file));
                foreach (string name in new[] { "Size", "Weight", "Bag" }) item.Remove(name);
                File.WriteAllText(file, item.ToString());
            }

            WorldRepository old = WorldRepository.LoadFromDisk(_folder);
            List<ItemRecord> left = RpgSimulation.PackBag(old);
            Assert.That(old.Items.Count, Is.EqualTo(20));
            Assert.That(left.Count, Is.EqualTo(5));
            Assert.That(left.All(i => i.OwnerEntityId == "" && i.RegionId == "region.a" && i.Position != null));
            List<ItemRecord> carried = RpgSimulation.Carried(old, old.Player);
            Assert.That(carried.Count, Is.EqualTo(15));
            Assert.That(carried.All(i => i.Bag != null));

            // A spot chosen by the player comes back.
            RpgSimulation.DropItems(old, "player.main", carried.Skip(1).Select(i => i.Id).ToList());
            ItemRecord pole = Put(old, Item("pole", ItemSize.Pole, ItemWeight.Light), "player.main");
            Assert.That(RpgSimulation.ArrangeItems(old, new[] { "pole" }, 9, 1, true).Ok, Is.True);
            old.SaveToDisk();
            WorldRepository again = WorldRepository.LoadFromDisk(_folder);
            Assert.That(RpgSimulation.PackBag(again), Is.Empty);
            Assert.That(At(again.Items["pole"]), Is.EqualTo((9, 1, true)));
            Assert.That((again.Items["pole"].Size, again.Items["pole"].Weight), Is.EqualTo((pole.Size, pole.Weight)));
        }

        // ---------------- pictures ----------------

        [Test]
        public void Photos_ShowTheUpperSideOfFlatThings()
        {
            foreach (Vector3 size in new[] { new Vector3(1f, 0.1f, 1f), new Vector3(1f, 0.1f, 0.6f), new Vector3(0.6f, 0.1f, 1f) })
                foreach ((int width, int height) in new[] { (1, 1), (1, 2), (2, 3), (3, 1) })
                    Assert.That((ItemPictures.Pose(size, width, height) * Vector3.up).z, Is.LessThan(-0.1f), $"{size} in {width} x {height}: towards the camera");
        }

        [TestCase(1f, 0.2f, 0.2f, 4, 1, true)]
        [TestCase(0.2f, 1f, 0.2f, 4, 1, true)]
        [TestCase(0.2f, 0.2f, 1f, 4, 1, true)]
        [TestCase(1f, 0.2f, 0.2f, 1, 2, false)]
        [TestCase(0.3f, 1f, 0.3f, 1, 2, false)]
        public void Photos_LieAlongTheirSquares(float x, float y, float z, int width, int height, bool wide)
        {
            Bounds seen = SceneAssetFit.RotatedAabb(new Bounds(Vector3.zero, new Vector3(x, y, z)), ItemPictures.Pose(new Vector3(x, y, z), width, height));
            Assert.That(seen.size.x > seen.size.y, Is.EqualTo(wide), seen.size.ToString("F2"));
        }
    }
}
