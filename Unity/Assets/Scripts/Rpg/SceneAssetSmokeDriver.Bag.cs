using System;
using System.Collections;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    public sealed partial class SceneAssetSmokeDriver
    {
        private const string BagWish = "Put these into the player's bag: a gold ring, a fishing rod, three apples and a wool blanket.";

        /// <summary>
        /// The bag in the real game: Qwen4 invents things with sizes and weights, they get photos, one is moved, one
        /// given to a person, one put down and picked up, and too much weight stops first running and then walking.
        /// </summary>
        private IEnumerator CheckBag(JObject report, JArray steps)
        {
            WorldRepository repo = _game.Repository;
            string[] before = repo.Items.Keys.ToArray();
            Task wish = _game.SubmitGodCommandAsync(BagWish);
            float until = Time.realtimeSinceStartup + 240f;
            while (!wish.IsCompleted && Time.realtimeSinceStartup < until) yield return null;
            ItemRecord[] made = repo.Items.Values.Where(i => !before.Contains(i.Id)).ToArray();
            steps.Add(new JObject
            {
                ["step"] = "wished_things", ["ok"] = made.Length > 0 && made.All(i => i.Size != ItemSize.Unknown && i.Weight != ItemWeight.Unknown),
                ["things"] = new JArray(made.Select(i => $"{i.Name} | {i.Size} | {i.Weight} | {ItemMeasures.Grams(i)} g | consumable {i.Consumable}")),
                ["answer"] = _game.NarratorBanner
            });
            _game.OpenTab(HudTab.Inventory);
            yield return null;
            yield return Shot("bag-wished");
            int missing = _game.BagPhotosMissing;
            until = Time.realtimeSinceStartup + 240f; // Their models are made in the background, one after the other.
            while (_game.BagPhotosMissing > 0 && Time.realtimeSinceStartup < until) yield return new WaitForSeconds(0.5f);
            steps.Add(new JObject { ["step"] = "photos", ["ok"] = missing == 0 || _game.BagPhotosMissing < missing, ["missingAtFirst"] = missing, ["missing"] = _game.BagPhotosMissing });
            yield return Shot("bag-photos");

            // Give something to a person.
            WorldObjectView friend = _game.SpawnedViews.Values.FirstOrDefault(v => v != null && v.Kind == WorldObjectKind.Npc);
            ItemRecord gift = RpgSimulation.Carried(repo, repo.Player).FirstOrDefault();
            if (friend != null && gift != null)
            {
                _game.PlacePlayerBeside(friend);
                FrameEntity(friend);
                yield return new WaitForSeconds(1f);
                string id = friend.EntityId;
                Vector3 On(WorldObjectView v) => _game.MainCamera.WorldToScreenPoint(v.GetComponentInChildren<BoxCollider>().bounds.center);
                _game.HoldItem(gift.Id);
                _game.BagPointer = On(friend);
                yield return null;
                yield return Shot("bag-give");
                if (_game.SpawnedViews.TryGetValue(id, out friend)) _game.BagPointer = On(friend);
                _game.ReleaseItem();
                steps.Add(new JObject { ["step"] = "give", ["ok"] = gift.OwnerEntityId == id, ["said"] = _game.NarratorBanner });
                yield return new WaitForSeconds(1f);
            }

            // Put something down beside the player and take it again.
            ItemRecord thing = RpgSimulation.Carried(repo, repo.Player).FirstOrDefault();
            if (thing != null)
            {
                _game.HoldItem(thing.Id);
                _game.ClearCameraOverride();
                yield return new WaitForSeconds(0.5f);
                Vector3 free = new Vector3(Screen.width * 0.4f, Screen.height * 0.6f); // Not on a person: that would be a gift.
                while (_game.ViewAt(free) != null && free.y > Screen.height * 0.2f) free.y -= 20f;
                _game.BagPointer = free;
                yield return null;
                _game.ReleaseItem();
                bool lies = thing.OwnerEntityId == "" && thing.RegionId == repo.CurrentRegion.Id;
                string said = _game.NarratorBanner;
                until = Time.realtimeSinceStartup + 20f;
                while (!_game.SpawnedViews.ContainsKey(thing.Id) && Time.realtimeSinceStartup < until) yield return null;
                yield return new WaitForSeconds(0.5f);
                yield return Shot("bag-dropped");
                bool shown = _game.SpawnedViews.TryGetValue(thing.Id, out WorldObjectView view) && view != null;
                until = Time.realtimeSinceStartup + 120f;
                while (_game.IsBusy && Time.realtimeSinceStartup < until) yield return null; // The world reacts first.
                if (shown) _game.TriggerPrimaryInteraction(view);
                yield return new WaitForSeconds(0.5f);
                steps.Add(new JObject { ["step"] = "drop_and_take", ["ok"] = lies && shown && thing.OwnerEntityId == repo.Player.Id, ["lies"] = lies, ["shown"] = shown, ["said"] = said });
            }

            // Too much weight: stones of 2 kg (no model is waited for).
            _game.ClearCameraOverride();
            _game.OpenTab(HudTab.None);
            var walked = new JObject();
            foreach ((Burden burden, int grams) in new[] { (Burden.None, 28000), (Burden.NoRunning, 31000), (Burden.NoMoving, 33001) })
            {
                for (int i = 0; i < 20 && ItemBag.Grams(RpgSimulation.Carried(repo, repo.Player)) < grams; i++)
                {
                    var stone = new ItemRecord { Id = "item.stone." + burden + i, Name = "Stone", Description = "A round stone.", Size = ItemSize.Tiny, Weight = ItemWeight.Normal };
                    repo.Items[stone.Id] = stone;
                    RpgSimulation.Receive(repo, repo.Player, stone);
                }
                repo.BumpSceneVersion();
                yield return new WaitForSeconds(1f);
                Vector3 from = _game.PlayerAt;
                _game.WalkOverride = new Vector2(0f, 1f);
                yield return new WaitForSeconds(1f);
                _game.WalkOverride = null;
                float metres = (_game.PlayerAt - from).magnitude;
                bool jumped = _game.TryJump();
                yield return Shot("burden-" + burden.ToString().ToLowerInvariant());
                walked[burden.ToString()] = new JObject { ["is"] = _game.PlayerBurden.ToString(), ["grams"] = ItemBag.Grams(RpgSimulation.Carried(repo, repo.Player)), ["metres"] = Math.Round(metres, 2), ["jumped"] = jumped };
                yield return new WaitForSeconds(1f);
            }
            steps.Add(new JObject
            {
                ["step"] = "weight", ["walked"] = walked,
                ["ok"] = walked.Properties().All(p => (string)p.Value["is"] == p.Name) && (float)walked["NoMoving"]["metres"] < 0.05f && !(bool)walked["NoMoving"]["jumped"]
            });
            _game.OpenTab(HudTab.Inventory);
            yield return null;
            yield return Shot("bag-heavy");
            _game.BagPointer = null;
        }
    }
}
