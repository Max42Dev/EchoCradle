using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Setting-agnostic World, Plot & Rules Architect.
    /// When the local AI orchestrator is connected, campaign premise, custom RPG vocabulary
    /// (attributes, skills, survival pool), regions, inhabitants, creatures, landmarks/props,
    /// items and situations are authored directly via strict grammar-constrained
    /// JSON schemas with zero genre-polluting template injection.
    /// Offline deterministic mode remains available purely for headless unit tests (`client == null`).
    /// </summary>
    public sealed class WorldGenerationCoordinator
    {
        private readonly OrchestratorClient _client;
        private readonly PromptLibrary _prompts = PromptLibrary.Game;

        /// <summary>
        /// World texts may use their whole allowance (2048 tokens of thinking plus up to 1536 of
        /// JSON), which takes about 210 s at the 17 tokens/s Qwen4 reaches on an L4.
        /// </summary>
        private const int AuthoringDeadlineMs = 5 * 60 * 1000;

        public WorldGenerationCoordinator(OrchestratorClient client)
        {
            _client = client;
        }

        /// <summary>For quick tests: nobody lives anywhere, so neither their texts nor their models are made.</summary>
        public static bool WithoutPeople { get; set; } = Array.IndexOf(Environment.GetCommandLineArgs(), "--without-people") >= 0;

        public async Task<WorldRepository> BuildCampaignWorldAsync(
            string playerName,
            string worldTheme,
            string companionName,
            string playerConcept,
            string tone,
            uint seed,
            string saveFolder,
            Action<string> onProgress = null,
            CancellationToken token = default,
            PlaceJobs plan = null,
            Action<WorldRepository, GridMap> mapWritten = null)
        {
            string cleanPlayer = string.IsNullOrWhiteSpace(playerName) ? "Traveler" : playerName.Trim();
            string cleanCompanion = string.IsNullOrWhiteSpace(companionName) ? "Echo" : companionName.Trim();
            string cleanTheme = string.IsNullOrWhiteSpace(worldTheme) ? "Uncharted Frontier" : worldTheme.Trim();
            string cleanConcept = string.IsNullOrWhiteSpace(playerConcept) ? "Resourceful newcomer" : playerConcept.Trim();
            string cleanTone = string.IsNullOrWhiteSpace(tone) ? "grounded adventure" : tone.Trim();

            onProgress?.Invoke("Authoring campaign plot, custom attributes, skills, and survival pool…");
            CampaignFoundation foundation;
            using (plan?.Doing(PlaceJobs.World)) foundation = await AuthorCampaignFoundationAsync(cleanTheme, cleanPlayer, cleanConcept, cleanTone, seed, token);
            RulesManifest manifest = foundation.Manifest;

            var campaign = new CampaignData
            {
                SaveId = Guid.NewGuid().ToString("N"),
                Seed = seed,
                PlayerName = cleanPlayer,
                CompanionName = cleanCompanion,
                WorldTheme = cleanTheme,
                PlayerConcept = cleanConcept,
                Tone = cleanTone,
                Premise = foundation.Premise,
                PlayerStory = foundation.PlayerStory,
                WorldStyleLong = foundation.StyleLong
            };

            var repo = new WorldRepository();
            repo.InitializeNew(campaign, manifest, saveFolder);
            repo.Story.Hidden = foundation.HiddenStory;

            var player = new CharacterRecord
            {
                Id = "player.main",
                Kind = EntityKind.Player,
                Name = campaign.PlayerName,
                Role = campaign.PlayerConcept,
                Description = $"{campaign.PlayerName}, {campaign.PlayerConcept} ({campaign.Premise})",
                Color = new ColorRgbData(0.22f, 0.72f, 0.92f),
                Scale = new Vec3Data(0.85f, 1.8f, 0.7f)
            };
            List<string> bgSkills = manifest.Skills.Take(2).Select(s => s.Id).ToList();
            ProgressionKernel.InitializeEntityProgression(player, manifest, level: 1, backgroundSkills: bgSkills);
            repo.Characters[player.Id] = player;

            onProgress?.Invoke("Drawing the world map…");
            repo.Atlas.Seed = seed;
            using (plan?.Doing(PlaceJobs.World))
            {
                repo.Atlas.World = await WriteMapAsync("map", "world", new GameStore(repo).Values(PromptAudience.Author)
                    .Set("area.opening", foundation.OpeningBrief), seed, token, OrchestratorPriority.Blocking);
                onProgress?.Invoke("Hanging the sun and the moons…");
                repo.Atlas.Heavens = await WriteHeavensAsync(new GameStore(repo).Values(PromptAudience.Author), token);
            }
            plan?.Finished(PlaceJobs.World);
            RegionRecord startRegion = await AuthorPlaceAsync(repo, StartPlace, StartPlace, foundation.OpeningBrief, onProgress, token,
                plan: plan, mapWritten: map => mapWritten?.Invoke(repo, map));

            repo.Campaign.CurrentRegionId = startRegion.Id;
            player.RegionId = startRegion.Id;
            player.Position = new Vec3Data(startRegion.SpawnPoint.X, 0f, startRegion.SpawnPoint.Z);
            startRegion.Unvisited = false;
            repo.BumpSceneVersion();

            repo.RecordEvent(
                "campaign.start",
                $"{player.Name} ({player.Role}) arrived in {startRegion.Name}.",
                player.Id,
                startRegion.Id);
            repo.SaveToDisk(restorePoint: true);
            return repo;
        }

        /// <summary>The story starts in the middle of the world.</summary>
        public const int StartPlace = WorldAtlas.PlacesPerSide / 2 + GridMap.Size / 2;

        /// <summary>
        /// Writes one 150 m square of the world: its area map if it is the first place there, its own map
        /// and, where people live, the inhabitants and their story. It stays
        /// <see cref="RegionRecord.Unvisited"/> (hidden) until the player walks in, so it can be written
        /// ahead of time. Only a cancelled call fails: a missing answer is replaced by a neutral map.
        /// </summary>
        /// <param name="opening">Where the story begins; empty for every other place.</param>
        /// <param name="plan">Hears how far it is.</param>
        /// <param name="mapWritten">Called as soon as it is known which things will stand there.</param>
        public async Task<RegionRecord> AuthorPlaceAsync(WorldRepository repo, int x, int y, string opening = "",
            Action<string> onProgress = null, CancellationToken token = default, OrchestratorPriority priority = OrchestratorPriority.Blocking,
            PlaceJobs plan = null, Action<GridMap> mapWritten = null)
        {
            if (!WorldAtlas.Inside(x, y)) throw new ArgumentOutOfRangeException(nameof(x));
            RegionRecord existing = repo.RegionAt(x, y);
            if (existing != null) return existing;
            WorldAtlas atlas = repo.Atlas;
            uint seed = SceneAppearance.DeriveSeed(repo.Campaign.Seed, "place|" + WorldAtlas.Key(x, y));

            int areaX = x / GridMap.Size, areaY = y / GridMap.Size;
            if (!atlas.Areas.ContainsKey(WorldAtlas.Key(areaX, areaY)))
            {
                onProgress?.Invoke("Drawing the map of the area…");
                string WorldSquare(int ax, int ay) => ax < 0 || ay < 0 || ax >= GridMap.Size || ay >= GridMap.Size ? "" : atlas.World.At(ax, ay).Description;
                PromptValues about = new GameStore(repo).Values(PromptAudience.Author)
                    .Set("area.opening", opening).Set("area.description", WorldSquare(areaX, areaY))
                    .Set("area.north", WorldSquare(areaX, areaY + 1)).Set("area.south", WorldSquare(areaX, areaY - 1))
                    .Set("area.east", WorldSquare(areaX + 1, areaY)).Set("area.west", WorldSquare(areaX - 1, areaY))
                    .Set("area.names", string.Join(", ", atlas.Areas.Values.Select(a => a.Name)));
                GridMap area;
                using (plan?.Doing(PlaceJobs.Area))
                    area = await WriteMapAsync("area", "area",
                        about, SceneAppearance.DeriveSeed(repo.Campaign.Seed, "area|" + WorldAtlas.Key(areaX, areaY)), token, priority);
                lock (repo.SyncRoot) atlas.AddArea(areaX, areaY, area);
            }

            onProgress?.Invoke("Drawing the map of the place…");
            MapLegend square = atlas.Square(x, y);
            List<AssetOrigin> things = atlas.OfferedAt(x, y, atlas.Things, 10);
            List<AssetOrigin> houses = atlas.OfferedAt(x, y, atlas.Buildings, 6);
            List<ArrivingWay> arriving = await Task.Run(() => PlaceSurroundings.Ways(repo, x, y), token);
            // What goes on across the borders is offered first, then what is near.
            var goOn = new HashSet<string>(WorldAtlas.Sides.Where(s => atlas.Edges.ContainsKey(WorldAtlas.EdgeKey(x, y, s.dx, s.dy)))
                .SelectMany(s => atlas.Edges[WorldAtlas.EdgeKey(x, y, s.dx, s.dy)].Squares).Select(l => l.Surface).Concat(arriving.Select(w => w.Surface))
                .Concat(houses.SelectMany(h => new[] { h.Thing.WallSurface, h.Thing.RoofSurface })), StringComparer.OrdinalIgnoreCase);
            List<AssetOrigin> surfaces = atlas.Surfaces.Where(s => goOn.Contains(s.Name)).Concat(atlas.OfferedAt(x, y, atlas.Surfaces, 10)).Distinct().ToList();
            List<RegionRecord> near = WorldAtlas.Sides.Select(s => repo.RegionAt(x + s.dx, y + s.dy)).Where(r => r != null).ToList();
            SkyRecipe sky = near.FirstOrDefault()?.Map?.Sky;
            GridMap map;
            using (plan?.Doing(PlaceJobs.Map)) map = await WriteMapAsync("place", "place", new GameStore(repo).Values(PromptAudience.Author)
                .Set("area.opening", opening).Set("area.name", atlas.Areas[WorldAtlas.AreaKeyOf(x, y)].Name)
                .Set("place.description", square.Description)
                .Set("place.north", Neighbour(repo, x, y + 1)).Set("place.south", Neighbour(repo, x, y - 1))
                .Set("place.east", Neighbour(repo, x + 1, y)).Set("place.west", Neighbour(repo, x - 1, y))
                .Set("area.map", PlaceSurroundings.AreaMap(atlas, x, y)).Set("place.edges", PlaceSurroundings.Edges(atlas, x, y))
                .Set("place.arriving", string.Join("", arriving.Select(PlaceSurroundings.Describe)))
                .Set("place.houses", string.Join("", houses.Select(h => PlaceSurroundings.Describe(h.Thing))))
                .Set("place.lines", string.Join("; ", atlas.LinesThrough(x, y).Select(DescribeLine)))
                .Set("place.things", string.Join("; ", things.Select(t => string.Format(CultureInfo.InvariantCulture, "{0} | object {1:0.##} x {2:0.##} x {3:0.##} | weight {4:0.##} | movable {5}", t.Name, t.Thing.Width, t.Thing.Depth, t.Thing.Height, t.Thing.Weight, t.Thing.Movable ? "yes" : "no") + (t.Thing.Foot > 0f ? string.Format(CultureInfo.InvariantCulture, " | foot {0:0.##}", t.Thing.Foot) : "") + (t.Thing.Sways > 0f ? string.Format(CultureInfo.InvariantCulture, " | sways {0:0.##}", t.Thing.Sways) : "") +
                    (t.Thing.Light.Length > 0 ? string.Format(CultureInfo.InvariantCulture, " | light {0} {1:0.#}", t.Thing.Light, t.Thing.LightReach) : ""))))
                .Set("builder.notes", atlas.BuilderNotes)
                .Set("place.surfaces", string.Join(", ", surfaces.Select(s => s.Name)))
                .Set("place.sky", sky == null ? "" : $"{sky.Top} {sky.Horizon} {sky.Sun} | haze {sky.Haze.ToString("0.##", CultureInfo.InvariantCulture)} | clouds {sky.Clouds.ToString("0.##", CultureInfo.InvariantCulture)} | wind {sky.Wind.ToString("0.##", CultureInfo.InvariantCulture)} | mist {sky.Mist.ToString("0.##", CultureInfo.InvariantCulture)}")
                .Set("world.heavens", atlas.Heavens.Describe())
                .Set("place.names", string.Join(", ", repo.Regions.Values.Select(r => r.Name).Reverse().Take(20))), seed, token, priority);
            // A way looks the same in every place it runs through.
            List<MapLine> ways = atlas.LinesThrough(x, y).Select(l => l.Line).Where(l => !l.IsChannel).Distinct().ToList();
            foreach (MapAsset asset in map.Assets.Where(a => a.IsBuilding)) // The same name is the same kind of house.
            {
                MapAsset made = houses.Find(h => string.Equals(h.Name, asset.Name, StringComparison.OrdinalIgnoreCase))?.Thing;
                if (made == null) continue;
                (asset.Width, asset.Depth, asset.Floors, asset.Height) = (made.Width, made.Depth, made.Floors, made.Height);
                (asset.Roof, asset.RoofSurface, asset.WallSurface) = (made.Roof, made.RoofSurface, made.WallSurface);
            }
            lock (repo.SyncRoot)
            {
                GridMapReader.LinkSurfaces(map, surfaces.Concat(atlas.Surfaces.Where(s => ways.Any(w => w.Surface == s.Name)))
                    .Select(s => s.Surface).Distinct(), ways);
                map.FinishedSides = WorldAtlas.Sides.Where(s => repo.RegionAt(x + s.dx, y + s.dy) != null).Select(s => s.side).ToList();
                map.Arriving = arriving;
                atlas.ContinueEdges(x, y, map);
            }
            atlas.Edges = await Task.Run(() => atlas.EdgesWith(x, y, map), token);
            foreach (MapAsset asset in map.Assets) // The same name is the same model: it keeps its size and look.
            {
                MapAsset made = atlas.Things.Find(t => string.Equals(t.Name, asset.Name, StringComparison.OrdinalIgnoreCase))?.Thing;
                if (made == null || asset.IsBuilding) continue;
                (asset.Width, asset.Depth, asset.Height, asset.Foot, asset.Look) = (made.Width, made.Depth, made.Height, made.Foot, made.Look);
            }
            PlaceGround land = await Task.Run(() => PlaceGroundBuilder.Land(atlas, x, y, map), token);
            // The people need only the map, not the finished buildings: both are written at once if a PC has room for it.
            bool hasPeople = !WithoutPeople && (!string.IsNullOrEmpty(opening) || (map.People ?? square.People));
            var region = new RegionRecord
            {
                Id = "region.draft", Seed = seed, PlaceX = x, PlaceY = y, Map = map, Name = UnusedName(map.Name, x, y, repo),
                Summary = map.Summary.Length > 0 ? map.Summary : square.Description, Unvisited = true
            };
            mapWritten?.Invoke(map);
            plan?.MapIsWritten(map.Assets.Count(a => !a.IsBuilding), hasPeople);
            Task<JObject> people = null;
            if (hasPeople && _client != null)
                using (plan?.Doing(PlaceJobs.People)) people = RequestPeopleAsync(repo, region, square, opening, token, priority, map.Steps.Count == 0);
            // A map from the program's own files brings its steps with it.
            if (_client != null && map.Steps.Count == 0 && map.Assets.Count + map.Brief.Length > 0)
                using (plan?.Doing(PlaceJobs.Build))
                    atlas.BuilderNotes = await new PlaceBuildingAgent(_client, _prompts).BuildAsync(land,
                        new GameStore(repo).Values(PromptAudience.Author), atlas.BuilderNotes, onProgress, token, priority);
            plan?.Finished(PlaceJobs.Build);
            PlaceGround ground = await Task.Run(() =>
            {
                string missing = PlaceExits.Complete(PlaceBuilder.Rebuild(land));
                if (missing.Length > 0)
                {
                    map.Steps.Add(missing);
                    Debug.Log($"PLACE_WAYS at={x},{y} led on by the program:\n{missing}");
                }
                return PlaceBuilder.Rebuild(land).Ground;
            }, token);

            onProgress?.Invoke("Authoring inhabitants, landmarks, items, and plot situation…");
            JObject blueprint = people == null ? null : await people;
            List<string> missingHouses = map.Assets.Where(a => a.Placed == 0).Select(a => a.Name).ToList();
            if (blueprint != null && TalksAbout(blueprint, missingHouses))
            {
                Debug.Log($"PLACE_PEOPLE at={x},{y} written again: they talked about {string.Join(", ", missingHouses)}, which found no room");
                using (plan?.Doing(PlaceJobs.People)) blueprint = await RequestPeopleAsync(repo, region, square, opening, token, priority, planned: false);
            }
            return CommitRegion(repo, region, ground, square, opening, hasPeople, blueprint, token);
        }

        private static string Neighbour(WorldRepository repo, int x, int y)
        {
            RegionRecord there = repo.RegionAt(x, y);
            string square = repo.Atlas.Square(x, y)?.Description ?? "";
            return there == null ? square : there.Name + ", " + square;
        }

        /// <summary>"river Morn (channel, 8 m wide) from A4 in the west to F10 in the south"</summary>
        private static string DescribeLine(CrossingLine crossing)
        {
            string At(Vector2? point, string side)
            {
                if (point == null) return "the middle";
                int sx = Mathf.Clamp(Mathf.RoundToInt(point.Value.x / 15f + 4.5f), 0, 9), sy = Mathf.Clamp(Mathf.RoundToInt(point.Value.y / 15f + 4.5f), 0, 9);
                return GridMap.SquareName(sx, sy) + " in the " + side;
            }
            return $"{crossing.Line.Name} ({(crossing.Line.IsChannel ? "channel" : "path")}, {crossing.Line.Width:0} m wide{(crossing.Line.IsChannel || crossing.Line.Surface.Length == 0 ? "" : ", surface " + crossing.Line.Surface)}) from " +
                   At(crossing.Entry, crossing.EntrySide) + " to " + At(crossing.Exit, crossing.ExitSide);
        }

        /// <summary>One map in the text form of the prompt file; two tries, then a neutral map.</summary>
        private async Task<GridMap> WriteMapAsync(string prompt, string level, PromptValues values, uint seed,
            CancellationToken token, OrchestratorPriority priority)
        {
            for (int attempt = 1; _client != null && attempt <= 2; attempt++)
            {
                string answer = "";
                try
                {
                    JArray messages = _prompts.Load("world/" + prompt).Render(values.Set("retry", RetryText("world/map_retry", attempt)));
                    answer = await _client.PlainTextAsync(messages, 3500, attempt == 1 ? 0.7f : 0.4f, AuthoringDeadlineMs, token,
                        priority, OrchestratorReasoning.Off);
                    return GridMapReader.Read(answer);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Debug.LogWarning($"[WorldGenerationCoordinator] Map '{prompt}' attempt {attempt} failed: {error.Message}\n{answer}");
                }
            }
            return FallbackMaps.Read(level, seed);
        }

        /// <summary>The sky of the world in the text form of the prompt file; two tries, then a neutral one.</summary>
        private async Task<Heavens> WriteHeavensAsync(PromptValues values, CancellationToken token)
        {
            for (int attempt = 1; _client != null && attempt <= 2; attempt++)
            {
                try
                {
                    JArray messages = _prompts.Load("world/heavens").Render(values.Set("retry", RetryText("world/heavens_retry", attempt)));
                    string answer = await _client.PlainTextAsync(messages, 400, attempt == 1 ? 0.7f : 0.4f, AuthoringDeadlineMs, token,
                        OrchestratorPriority.Blocking, OrchestratorReasoning.Off);
                    return HeavensReader.Read(answer);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Debug.LogWarning($"[WorldGenerationCoordinator] Sky attempt {attempt} failed: {error.Message}");
                }
            }
            return HeavensReader.Fallback();
        }

        // ---------------- Campaign Foundation & Rules Authoring ----------------

        private async Task<CampaignFoundation> AuthorCampaignFoundationAsync(
            string worldTheme,
            string playerName,
            string playerConcept,
            string tone,
            uint seed,
            CancellationToken token)
        {
            if (_client == null)
            {
                RulesManifest offlineManifest = BuildFallbackManifest(worldTheme, seed);
                string offlinePremise = $"Tensions rise across the {worldTheme} realm as rival powers contest ancient secrets and scarce lifelines.";
                string offlineOpening = $"A crossroads settlement in {worldTheme} where a {playerConcept} first steps into local intrigue";
                return new CampaignFoundation
                {
                    Manifest = offlineManifest, Premise = offlinePremise, OpeningBrief = offlineOpening
                };
            }

            JObject schema = _prompts.Json<JObject>("world/foundation.schema");
            Exception lastError = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    JArray messages = _prompts.Load("world/foundation").Render(new PromptValues()
                        .Set("world.style", worldTheme).Set("player.name", playerName)
                        .Set("player.concept", playerConcept).Set("world.tone", tone)
                        .Set("retry", RetryText("world/foundation_retry", attempt)));

                    JObject data = await _client.StructuredJsonAsync(
                        messages, schema, maxTokens: 1536, temperature: attempt == 1 ? 0.65f : 0.45f, deadlineMs: AuthoringDeadlineMs, cancellationToken: token,
                        priority: OrchestratorPriority.Blocking)
                        .ConfigureAwait(false);
                    return ParseCampaignFoundationJson(data, worldTheme, seed);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Debug.LogWarning($"[WorldGenerationCoordinator] Foundation authoring attempt {attempt} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"The local AI model could not finish authoring the campaign rules and premise ({lastError?.Message ?? "unknown error"}). Please try again.",
                lastError);
        }

        /// <summary>The extra line of a second attempt; empty for the first.</summary>
        private string RetryText(string promptId, int attempt) =>
            attempt == 1 ? "" : _prompts.Load(promptId).RenderText("text", new PromptValues());

        public static CampaignFoundation ParseCampaignFoundationJson(
            JObject data,
            string worldTheme,
            uint seed)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            string premise = CleanLine((string)data["premise"], $"A volatile chapter unfolds across {worldTheme}.");
            string openingBrief = CleanLine((string)data["opening_area_brief"], $"Entry point into {worldTheme}");
            string integrityName = CleanLine((string)data["integrity_resource_name"], "Resolve");

            var manifest = new RulesManifest { ManifestId = "manifest.campaign" };

            if (data["attributes"] is JArray attrArr)
            {
                foreach (JObject a in attrArr.OfType<JObject>())
                {
                    string name = CleanLine((string)a["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string id = WorldRepository.UniqueSlugId(
                        "attr", name, manifest.Attributes.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase), manifest.Attributes.Count + 1);
                    manifest.Attributes.Add(new AttributeDefinition
                    {
                        Id = id,
                        Name = name,
                        Description = CleanLine((string)a["description"], name)
                    });
                }
            }

            RulesManifest safetyFallback = BuildFallbackManifest(worldTheme, seed);
            while (manifest.Attributes.Count < 3)
            {
                AttributeDefinition fb = safetyFallback.Attributes[manifest.Attributes.Count];
                if (manifest.Attributes.All(a => !string.Equals(a.Id, fb.Id, StringComparison.OrdinalIgnoreCase)))
                    manifest.Attributes.Add(fb);
                else break;
            }
            manifest.StrengthAttributeId = manifest.Attributes[0].Id; // The prompt asks for it in the first place.

            manifest.Resources.Add(new ResourceDefinition
            {
                Id = WorldRepository.SlugId("res", integrityName, 1),
                Name = integrityName,
                Description = "Primary survival and endurance pool.",
                GoverningAttributeId = manifest.Attributes[0].Id,
                IsIntegrity = true,
                Recovery = RecoveryProfile.Rest
            });

            if (data["skills"] is JArray skillArr)
            {
                foreach (JObject s in skillArr.OfType<JObject>())
                {
                    string name = CleanLine((string)s["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string cat = CleanLine((string)s["category"], "explore").ToLowerInvariant();
                    int attrIdx = Math.Max(0, Math.Min(manifest.Attributes.Count - 1, (int?)s["attribute_index"] ?? 0));
                    string id = WorldRepository.UniqueSlugId(
                        "skill", name, manifest.Skills.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase), manifest.Skills.Count + 1);

                    manifest.Skills.Add(new SkillDefinition
                    {
                        Id = id,
                        Name = name,
                        Description = CleanLine((string)s["description"], name),
                        GoverningAttributeId = manifest.Attributes[attrIdx].Id,
                        ActionTags = ExpandCategoryActionTags(cat),
                        AllowUntrained = true
                    });
                }
            }

            if (manifest.Skills.Count == 0)
            {
                foreach (SkillDefinition fbSkill in safetyFallback.Skills)
                {
                    fbSkill.GoverningAttributeId = manifest.Attributes[manifest.Skills.Count % manifest.Attributes.Count].Id;
                    manifest.Skills.Add(fbSkill);
                }
            }

            ProgressionKernel.ValidateManifest(manifest);
            return new CampaignFoundation
            {
                Manifest = manifest,
                Premise = premise,
                PlayerStory = CleanLine((string)data["player_story"], ""),
                OpeningBrief = openingBrief,
                StyleLong = CleanLine((string)data["style_long"], ""),
                HiddenStory = CleanLine((string)data["hidden_story"], "")
            };
        }

        // ---------------- Region, Plot, Inhabitants, Props & Items Authoring ----------------

        /// <summary>Missing answers keep the default (humanoid).</summary>
        public static BodyShape ParseBody(JToken humanoid) =>
            humanoid != null && humanoid.Type == JTokenType.Boolean && !(bool)humanoid ? BodyShape.Creature : BodyShape.Humanoid;

        /// <summary>The model sometimes repeats a name: "Mill Lane" two squares north becomes "Mill Lane North".</summary>
        private static string UnusedName(string name, int x, int y, WorldRepository repo)
        {
            RegionRecord same = repo.Regions.Values.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            if (same == null || name.Length == 0) return name;
            string side = (y < same.PlaceY ? "North" : y > same.PlaceY ? "South" : "") + (x < same.PlaceX ? "west" : x > same.PlaceX ? "east" : "");
            return $"{name} {char.ToUpperInvariant(side[0])}{side.Substring(1)}";
        }

        /// <summary>The people and their story; null when no usable answer came for a place nobody waits for.</summary>
        private async Task<JObject> RequestPeopleAsync(WorldRepository repo, RegionRecord region, MapLegend square, string opening,
            CancellationToken token, OrchestratorPriority priority, bool planned)
        {
            try { return await RequestLlmRegionBlueprintAsync(repo, region, square, opening, token, priority, planned); }
            catch (InvalidOperationException error) when (string.IsNullOrEmpty(opening))
            {
                Debug.LogWarning("Place without people: " + error.Message);
                return null;
            }
        }

        /// <summary>Is one of these things named in it? They were planned, but found no room.</summary>
        public static bool TalksAbout(JObject blueprint, IEnumerable<string> things)
        {
            string text = string.Join("\n", blueprint.Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String).Select(v => (string)v));
            return things.Any(t => t.Length > 0 && text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // Runs on the caller's context (Unity's main thread), so authoring ahead of time never changes the world under its readers.
        private RegionRecord CommitRegion(WorldRepository repo, RegionRecord region, PlaceGround ground, MapLegend square, string opening,
            bool hasPeople, JObject blueprint, CancellationToken token)
        {
            bool isStart = !string.IsNullOrEmpty(opening);
            GridMap map = region.Map;
            (int x, int y) = (region.PlaceX, region.PlaceY);
            var createdChars = new List<CharacterRecord>();
            var createdItems = new List<ItemRecord>();
            var createdSits = new List<SituationRecord>();

            // Only where somebody lives there are people and a story; the wild is just the wild.
            if (hasPeople)
            {
                if (_client == null)
                    PopulateOfflineDeterministicRegion(repo, region, isStart ? opening : square.Description, isStart, createdChars, createdItems, createdSits);
                else
                {
                    if (blueprint != null) ApplyRegionBlueprint(repo, region, blueprint, createdChars, createdItems, createdSits);
                    if (map.Name.Length > 0) region.Name = UnusedName(map.Name, x, y, repo);
                    if (map.Summary.Length > 0) region.Summary = map.Summary;
                }
            }
            if (region.Name.Length == 0) region.Name = "Wilds " + WorldAtlas.Key(x, y);

            lock (repo.SyncRoot)
            {
                // Cancelled (left the area, menu, load, quit) after the model answered: commit nothing.
                token.ThrowIfCancellationRequested();
                region.Id = WorldRepository.UniqueSlugId("region", region.Name, repo.Regions, repo.Regions.Count + 1);

                foreach (CharacterRecord ch in createdChars)
                {
                    ch.Id = WorldRepository.UniqueSlugId(ch.IsHostile ? "mob" : "npc", ch.Name, repo.Characters, repo.Characters.Count + 1);
                    ch.RegionId = region.Id;
                    repo.Characters[ch.Id] = ch;
                }
                foreach (ItemRecord it in createdItems)
                {
                    it.Id = WorldRepository.UniqueSlugId("item", it.Name, repo.Items, repo.Items.Count + 1);
                    if (string.IsNullOrEmpty(it.OwnerEntityId)) it.RegionId = region.Id;
                    repo.Items[it.Id] = it;
                }
                foreach (SituationRecord sit in createdSits)
                {
                    sit.Id = WorldRepository.UniqueSlugId("sit", sit.Title, repo.Situations, repo.Situations.Count + 1);
                    sit.RegionId = region.Id;
                    sit.ParticipantIds = createdChars.Select(c => c.Id).ToList();
                    repo.Situations[sit.Id] = sit;
                }

                RpgSimulation.LayoutPlace(region, ground, createdChars, createdItems);
                repo.Atlas.Remember(x, y, map);
                repo.KeepGround(region.Id, ground);
                repo.Regions[region.Id] = region;
                if (!isStart) repo.SaveToDisk(); // The new game saves itself when it is complete.
            }

            return region;
        }

        private async Task<JObject> RequestLlmRegionBlueprintAsync(
            WorldRepository repo,
            RegionRecord region,
            MapLegend square,
            string opening,
            CancellationToken token,
            OrchestratorPriority priority,
            bool planned)
        {
            JObject schema = _prompts.Json<JObject>("world/region.schema");

            Exception lastError = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    JArray messages = _prompts.Load("world/region").Render(new GameStore(repo).Values(PromptAudience.Author)
                        .Set("area.opening", opening)
                        .Set("place.name", region.Name).Set("place.description", square.Description).Set("place.summary", region.Map.Summary)
                        .Set("place.buildings", string.Join("; ", region.Map.Assets.Where(a => planned || a.Placed > 0).Select(a => planned ? a.Name : a.Placed + " " + a.Name)))
                        .Set("retry", RetryText("world/region_retry", attempt)));

                    return await _client.StructuredJsonAsync(
                        messages, schema, maxTokens: 1536, temperature: attempt == 1 ? 0.7f : 0.45f, deadlineMs: AuthoringDeadlineMs, cancellationToken: token,
                        priority: priority)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Debug.LogWarning($"[WorldGenerationCoordinator] Region blueprint attempt {attempt} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"The local AI model could not finish authoring the region ({lastError?.Message ?? "unknown error"}). Please try again.",
                lastError);
        }

        public static void ApplyRegionBlueprint(
            WorldRepository repo,
            RegionRecord region,
            JObject blueprint,
            List<CharacterRecord> chars,
            List<ItemRecord> items,
            List<SituationRecord> sits)
        {
            if (blueprint == null) throw new ArgumentNullException(nameof(blueprint));

            region.Name = CleanLine((string)blueprint["name"], region.Name);
            region.Summary = CleanLine((string)blueprint["summary"], region.Summary);

            if (blueprint["npcs"] is JArray npcArr)
            {
                int npcIdx = 0;
                foreach (JObject n in npcArr.OfType<JObject>())
                {
                    string name = CleanLine((string)n["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string role = CleanLine((string)n["role"], "Local Inhabitant");
                    string goal = CleanLine((string)n["goal"], $"Navigate events in {region.Name}");
                    List<string> traits = ((string)n["personality"] ?? "observant, grounded")
                        .Split(',')
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    if (traits.Count == 0) traits.Add("observant");

                    var npc = new CharacterRecord
                    {
                        Id = "npc.draft-" + (++npcIdx),
                        Kind = EntityKind.Npc,
                        Body = ParseBody(n["humanoid"]),
                        Name = name,
                        Role = role,
                        Look = CleanLine((string)n["look"], ""),
                        Description = $"{name} ({role})",
                        Personality = traits,
                        Goals = new List<string> { goal },
                        Mood = traits[0],
                        IsHostile = false,
                        RegionId = region.Id,
                        Scale = new Vec3Data(0.85f, 1.8f, 0.7f),
                        Color = WorldRepository.SeededColor(name + ":" + role, region.Seed + (uint)npcIdx, 0.45f, 0.85f)
                    };
                    IEnumerable<string> mentorSkills = repo.Manifest.Skills
                        .Skip(npcIdx % repo.Manifest.Skills.Count)
                        .Take(2)
                        .Select(s => s.Id);
                    ProgressionKernel.InitializeEntityProgression(npc, repo.Manifest, level: 2, backgroundSkills: mentorSkills);
                    chars.Add(npc);
                }
            }

            if (blueprint["threat"] is JObject threatObj)
            {
                string tName = CleanLine((string)threatObj["name"], "");
                if (!string.IsNullOrEmpty(tName))
                {
                    string tRole = CleanLine((string)threatObj["role"], "Threat");
                    string tGoal = CleanLine((string)threatObj["goal"], "Hold territory");
                    var mob = new CharacterRecord
                    {
                        Id = "mob.draft-1",
                        Kind = EntityKind.Monster,
                        Body = ParseBody(threatObj["humanoid"]),
                        Name = tName,
                        Role = tRole,
                        Look = CleanLine((string)threatObj["look"], ""),
                        Description = $"{tName} ({tRole})",
                        Personality = new List<string> { "dangerous", "territorial" },
                        Goals = new List<string> { tGoal },
                        Mood = "hostile",
                        IsHostile = true,
                        RegionId = region.Id,
                        Scale = new Vec3Data(1.15f, 1.55f, 1.15f),
                        Color = new ColorRgbData(0.86f, 0.24f, 0.24f)
                    };
                    ProgressionKernel.InitializeEntityProgression(
                        mob, repo.Manifest, level: 1, backgroundSkills: repo.Manifest.Skills.Take(1).Select(s => s.Id));
                    chars.Add(mob);
                }
            }

            if (blueprint["props"] is JArray propArr)
            {
                int propIdx = 0;
                foreach (JObject p in propArr.OfType<JObject>())
                {
                    string label = CleanLine((string)p["label"], "");
                    if (string.IsNullOrEmpty(label)) continue;
                    string hint = CleanLine((string)p["interaction_hint"], "Examine closely");
                    int diff = Math.Max(7, Math.Min(15, (int?)p["difficulty"] ?? 10));
                    string linkedSkill = MatchSkillForHint(repo.Manifest, hint, label, propIdx);

                    region.Props.Add(new PropRecord
                    {
                        Id = WorldRepository.SlugId("prop", label, ++propIdx),
                        Label = label,
                        Description = CleanLine((string)p["description"], label),
                        InteractionHint = hint,
                        Difficulty = diff,
                        LinkedSkillId = linkedSkill,
                        Scale = new Vec3Data(1.7f, 1.5f, 1.7f),
                        Color = WorldRepository.SeededColor(label, region.Seed + (uint)(propIdx * 5), 0.38f, 0.72f)
                    });
                }
            }

            if (blueprint["items"] is JArray itemArr)
            {
                int itemIdx = 0;
                foreach (JObject it in itemArr.OfType<JObject>())
                {
                    string itemName = CleanLine((string)it["name"], "");
                    if (string.IsNullOrEmpty(itemName)) continue;
                    bool heal = (bool?)it["consumable_heal"] ?? false;
                    items.Add(new ItemRecord
                    {
                        Id = "item.draft-" + (++itemIdx),
                        Name = itemName,
                        Description = CleanLine((string)it["description"], itemName),
                        Consumable = heal,
                        RestoreAmount = heal ? 4 : 0,
                        RestoreResourceId = heal ? ProgressionKernel.GetIntegrityResourceId(repo.Manifest) : "",
                        CheckModifier = heal ? 0 : 1,
                        Size = ItemMeasures.ParseSize((string)it["size"]),
                        Weight = ItemMeasures.ParseWeight((string)it["weight"]),
                        Tags = heal
                            ? new List<string> { "supply" }
                            : new List<string> { "tool", "weapon", "craft", "combat", "investigate" },
                        RegionId = region.Id,
                        Color = heal ? new ColorRgbData(0.30f, 0.88f, 0.45f) : new ColorRgbData(0.92f, 0.76f, 0.24f)
                    });
                }
            }

            if (blueprint["situation"] is JObject sitObj)
            {
                string title = CleanLine((string)sitObj["title"], $"Tensions in {region.Name}");
                var clues = new List<string>();
                CharacterRecord firstNpc = chars.FirstOrDefault(c => !c.IsHostile);
                if (firstNpc != null) clues.Add($"Speak with {firstNpc.Name}");
                if (region.Props.Count > 0) clues.Add($"{region.Props[0].InteractionHint} ({region.Props[0].Label})");

                sits.Add(new SituationRecord
                {
                    Id = "sit.draft-1",
                    Title = title,
                    Description = CleanLine((string)sitObj["description"], title),
                    Stakes = CleanLine((string)sitObj["stakes"], $"The fate of {region.Name} hangs in the balance."),
                    RegionId = region.Id,
                    Status = SituationStatus.Active,
                    Clues = clues
                });
            }

        }

        /// <summary>
        /// Genre-neutral offline seed generator used ONLY when <c>OrchestratorClient</c> is null
        /// (headless EditMode unit tests, or the service could not be started).
        /// Contains zero sci-fi or genre-specific nouns like 'Control Node' or 'Medkit'.
        /// </summary>
        private static void PopulateOfflineDeterministicRegion(
            WorldRepository repo,
            RegionRecord region,
            string regionConcept,
            bool isStartingArea,
            List<CharacterRecord> chars,
            List<ItemRecord> items,
            List<SituationRecord> sits)
        {
            string motif = ShortThemeWord(repo.Campaign.WorldTheme);
            region.Name = isStartingArea ? $"{motif} Haven" : $"{motif} Outlands {repo.Regions.Count + 1}";
            region.Summary = $"An offline-seeded {repo.Campaign.WorldTheme} locale ({regionConcept}).";

            var guide = new CharacterRecord
            {
                Id = "npc.guide-" + (repo.Characters.Count + 1),
                Kind = EntityKind.Npc,
                Name = "Maren",
                Role = $"{motif} Chronicler",
                Description = $"A seasoned local chronicler keeping watch over {region.Name}.",
                Personality = new List<string> { "perceptive", "candid" },
                Goals = new List<string> { $"Uncover what threatens {region.Name}" },
                Mood = "attentive",
                IsHostile = false,
                RegionId = region.Id,
                Color = WorldRepository.SeededColor("Maren:" + region.Id, region.Seed)
            };
            ProgressionKernel.InitializeEntityProgression(
                guide, repo.Manifest, level: 2, backgroundSkills: repo.Manifest.Skills.Take(2).Select(s => s.Id));
            chars.Add(guide);

            var artisan = new CharacterRecord
            {
                Id = "npc.artisan-" + (repo.Characters.Count + 2),
                Kind = EntityKind.Npc,
                Name = "Torin",
                Role = $"{motif} Artisan",
                Description = $"A skilled craftsperson plying their trade in {region.Name}.",
                Personality = new List<string> { "practical", "guarded" },
                Goals = new List<string> { "Protect local stores and craft reliable gear" },
                Mood = "focused",
                IsHostile = false,
                RegionId = region.Id,
                Color = WorldRepository.SeededColor("Torin:" + region.Id, region.Seed + 7u)
            };
            ProgressionKernel.InitializeEntityProgression(
                artisan, repo.Manifest, level: 2, backgroundSkills: repo.Manifest.Skills.Skip(1).Take(2).Select(s => s.Id));
            chars.Add(artisan);

            var threat = new CharacterRecord
            {
                Id = "mob.prowler-" + (repo.Characters.Count + 3),
                Kind = EntityKind.Monster,
                Name = $"{motif} Prowler",
                Role = "Wandering Threat",
                Description = $"A hostile threat stalking the borders of {region.Name}.",
                Personality = new List<string> { "fierce", "territorial" },
                Goals = new List<string> { $"Drive intruders back from {region.Name}" },
                Mood = "aggressive",
                IsHostile = true,
                RegionId = region.Id,
                Scale = new Vec3Data(1.15f, 1.55f, 1.15f),
                Color = new ColorRgbData(0.86f, 0.24f, 0.24f)
            };
            ProgressionKernel.InitializeEntityProgression(
                threat, repo.Manifest, level: 1, backgroundSkills: repo.Manifest.Skills.Take(1).Select(s => s.Id));
            chars.Add(threat);

            region.Props.Add(new PropRecord
            {
                Id = region.Id + ".prop.landmark",
                Label = $"{motif} Landmark",
                Description = $"A focal point of activity in {region.Name} bearing signs of recent disturbance.",
                InteractionHint = "Examine and address the disturbance",
                Difficulty = 10,
                LinkedSkillId = repo.Manifest.Skills[Math.Min(2, repo.Manifest.Skills.Count - 1)].Id,
                Scale = new Vec3Data(1.8f, 1.6f, 1.8f),
                Color = WorldRepository.SeededColor("landmark:" + region.Id, region.Seed, 0.4f, 0.7f)
            });
            region.Props.Add(new PropRecord
            {
                Id = region.Id + ".prop.trove",
                Label = "Abandoned Strongbox",
                Description = "A weathered chest left behind amid the local turmoil.",
                InteractionHint = "Search for clues and remnants",
                Difficulty = 7,
                LinkedSkillId = repo.Manifest.Skills[Math.Min(3, repo.Manifest.Skills.Count - 1)].Id,
                Scale = new Vec3Data(1.5f, 1.1f, 1.3f),
                Color = WorldRepository.SeededColor("trove:" + region.Id, region.Seed + 3u, 0.4f, 0.7f)
            });

            items.Add(new ItemRecord
            {
                Id = "item.gear-" + (repo.Items.Count + 1),
                Name = $"Traveler's {motif} Implement",
                Description = "Well-balanced gear granting +1 on practical and combat checks.",
                CheckModifier = 1,
                Tags = new List<string> { "tool", "weapon", "craft", "combat", "investigate" },
                RegionId = region.Id,
                Color = new ColorRgbData(0.92f, 0.76f, 0.24f)
            });
            items.Add(new ItemRecord
            {
                Id = "item.remedy-" + (repo.Items.Count + 2),
                Name = "Restorative Draught",
                Description = "Restores +4 to your survival pool when used.",
                Consumable = true,
                RestoreAmount = 4,
                RestoreResourceId = ProgressionKernel.GetIntegrityResourceId(repo.Manifest),
                Tags = new List<string> { "supply" },
                RegionId = region.Id,
                Color = new ColorRgbData(0.28f, 0.88f, 0.46f)
            });

            sits.Add(new SituationRecord
            {
                Id = "sit." + region.Id + ".trouble",
                Title = $"Turmoil in {region.Name}",
                Description = $"{guide.Name} and {artisan.Name} are divided over the disturbed {region.Props[0].Label} while the {threat.Name} lurks nearby.",
                Stakes = $"Whether {region.Name} endures or falls into disorder.",
                RegionId = region.Id,
                Status = SituationStatus.Active,
                Clues = new List<string> { $"Speak with {guide.Name}", $"Inspect {region.Props[0].Label}" }
            });

        }

        public static RulesManifest BuildFallbackManifest(string worldTheme, uint seed)
        {
            _ = seed;
            string prefix = ShortThemeWord(worldTheme);
            return new RulesManifest
            {
                ManifestId = "manifest.campaign",
                StrengthAttributeId = "attr.physique",
                Attributes = new List<AttributeDefinition>
                {
                    new AttributeDefinition { Id = "attr.physique", Name = "Vigor", Description = $"Physical strength and endurance in {worldTheme}." },
                    new AttributeDefinition { Id = "attr.finesse", Name = "Finesse", Description = "Agility, precision, and deft coordination." },
                    new AttributeDefinition { Id = "attr.acumen", Name = "Acumen", Description = $"Perception, wit, and {prefix} lore." },
                    new AttributeDefinition { Id = "attr.presence", Name = "Presence", Description = "Force of personality, resolve, and persuasion." }
                },
                Resources = new List<ResourceDefinition>
                {
                    new ResourceDefinition
                    {
                        Id = "res.resolve",
                        Name = "Vitality",
                        Description = "Core survival and physical endurance.",
                        GoverningAttributeId = "attr.physique",
                        IsIntegrity = true,
                        Recovery = RecoveryProfile.Rest
                    },
                    new ResourceDefinition
                    {
                        Id = "res.focus",
                        Name = "Focus",
                        Description = "Mental composure and readiness.",
                        GoverningAttributeId = "attr.acumen",
                        IsIntegrity = false,
                        Recovery = RecoveryProfile.Rest
                    }
                },
                Skills = new List<SkillDefinition>
                {
                    new SkillDefinition
                    {
                        Id = "skill.skirmish",
                        Name = $"{prefix} Combat",
                        Description = "Direct fighting, defense, and tactical positioning.",
                        GoverningAttributeId = "attr.physique",
                        ActionTags = new List<string> { "combat", "attack", "fight" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.parley",
                        Name = "Parley",
                        Description = "Negotiation, persuasion, reading motives, and diplomacy.",
                        GoverningAttributeId = "attr.presence",
                        ActionTags = new List<string> { "social", "persuade", "negotiate", "talk" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.craft",
                        Name = $"{prefix} Craft",
                        Description = "Shaping, mending, unlocking, or working with setting tools and works.",
                        GoverningAttributeId = "attr.finesse",
                        ActionTags = new List<string> { "craft", "repair", "unlock" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.survey",
                        Name = "Lore & Scouting",
                        Description = "Investigation, tracking, reading signs, and uncovering secrets.",
                        GoverningAttributeId = "attr.acumen",
                        ActionTags = new List<string> { "investigate", "explore", "scout" },
                        AllowUntrained = true
                    }
                }
            };
        }

        // ---------------- Helpers ----------------

        private static List<string> ExpandCategoryActionTags(string category)
        {
            switch (category)
            {
                case "combat": return new List<string> { "combat", "attack", "fight" };
                case "social": return new List<string> { "social", "persuade", "negotiate", "talk" };
                case "craft": return new List<string> { "craft", "repair", "unlock" };
                case "investigate": return new List<string> { "investigate", "explore", "scout" };
                default: return new List<string> { "explore", "investigate", "scout" };
            }
        }

        private static string MatchSkillForHint(RulesManifest manifest, string hint, string label, int fallbackIndex)
        {
            if (manifest.Skills.Count == 0) return "";
            string combined = ((hint ?? "") + " " + (label ?? "")).ToLowerInvariant();
            string desiredTag = null;
            if (combined.Contains("search") || combined.Contains("read") || combined.Contains("study") ||
                combined.Contains("inspect") || combined.Contains("decipher") || combined.Contains("track") ||
                combined.Contains("examine"))
            {
                desiredTag = "investigate";
            }
            else if (combined.Contains("forge") || combined.Contains("mend") || combined.Contains("repair") ||
                     combined.Contains("unlock") || combined.Contains("open") || combined.Contains("craft") ||
                     combined.Contains("attune") || combined.Contains("seal") || combined.Contains("valve"))
            {
                desiredTag = "craft";
            }
            else if (combined.Contains("pray") || combined.Contains("plead") || combined.Contains("rally") ||
                     combined.Contains("commune"))
            {
                desiredTag = "social";
            }
            else if (combined.Contains("break") || combined.Contains("smash") || combined.Contains("force") ||
                     combined.Contains("strike"))
            {
                desiredTag = "combat";
            }

            if (desiredTag != null)
            {
                SkillDefinition match = manifest.Skills.FirstOrDefault(s =>
                    s.ActionTags != null && s.ActionTags.Any(t => string.Equals(t, desiredTag, StringComparison.OrdinalIgnoreCase)));
                if (match != null) return match.Id;
            }
            return manifest.Skills[fallbackIndex % manifest.Skills.Count].Id;
        }

        private static string CleanLine(string raw, string fallback)
        {
            string clean = WorldRepository.SanitizeAssistantProse(raw ?? "");
            if (string.IsNullOrWhiteSpace(clean)) return fallback;
            return clean.Replace("\n", " ").Trim();
        }

        private static string ShortThemeWord(string theme)
        {
            if (string.IsNullOrWhiteSpace(theme)) return "Frontier";
            string[] stopWords = { "the", "and", "for", "with", "into", "world", "setting", "theme", "style", "dark", "deep", "high", "low", "new", "old", "post", "sunken", "some", "elements" };
            string[] tokens = theme.Split(new[] { ' ', ',', '/', ';', ':' }, StringSplitOptions.RemoveEmptyEntries);
            string firstValid = null;
            foreach (string raw in tokens)
            {
                string trimmed = raw.Trim('-', '\'', '"', '(', ')');
                if (trimmed.Length < 3) continue;
                var sb = new StringBuilder(trimmed.Length);
                bool capNext = true;
                foreach (char c in trimmed)
                {
                    if (char.IsLetterOrDigit(c))
                    {
                        sb.Append(capNext ? char.ToUpperInvariant(c) : c);
                        capNext = false;
                    }
                    else if (c == '-' && sb.Length > 0 && sb[sb.Length - 1] != '-')
                    {
                        sb.Append('-');
                        capNext = true;
                    }
                }
                string candidate = sb.ToString().Trim('-');
                if (candidate.Length < 3) continue;
                if (candidate.Length > 14)
                {
                    int hy = candidate.IndexOf('-');
                    candidate = hy >= 3 ? candidate.Substring(0, hy) : candidate.Substring(0, 12);
                }
                if (firstValid == null) firstValid = candidate;
                if (!stopWords.Any(sw => string.Equals(sw, candidate, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
            return firstValid ?? "Frontier";
        }
    }
}
