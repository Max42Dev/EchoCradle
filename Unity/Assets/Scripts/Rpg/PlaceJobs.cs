using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Orchestration;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The list of jobs one place of the world needs, from its map to the last animation, handed to the orchestrator
    /// before the first of them starts.
    /// </summary>
    public sealed class PlaceJobs
    {
        public const string World = "world", Area = "area", Map = "map", Build = "build", People = "people",
            ThingPictures = "thing_pictures", Things = "things", BodyPictures = "body_pictures", Bodies = "bodies", Motions = "motions";

        private readonly JobPlan _jobs;

        /// <summary>Estimates; they are corrected as soon as the map and the people are written.</summary>
        public PlaceJobs(OrchestratorClient client, OrchestratorPriority priority, bool newArea, bool newWorld = false)
        {
            _jobs = new JobPlan(client, priority);
            if (newWorld) _jobs.Expect(World, "text", 3);
            if (newArea) _jobs.Expect(Area, "text", 1, null, World);
            _jobs.Expect(Map, "text", 1, null, Area).Expect(Build, "text", 4, null, Map).Expect(People, "text", 1, null, Map)
                .Expect(ThingPictures, "image", 10, null, Map).Expect(Things, "image_to_3d", 10, OrchestratorSubject.Object, ThingPictures)
                .Expect(BodyPictures, "image", 3, null, People).Expect(Bodies, "image_to_3d", 3, OrchestratorSubject.Living, BodyPictures)
                .Expect(Motions, "animate_3d", 2, null, Bodies);
        }

        public Task TellAsync() => _jobs.TellAsync();
        public Task CloseAsync() => _jobs.CloseAsync();
        /// <inheritdoc cref="JobPlan.Doing"/>
        public IDisposable Doing(string textTask = null) => _jobs.Doing(textTask);

        public void Finished(params string[] tasks) => _ = _jobs.Done(tasks).TellAsync();

        /// <param name="things">Kinds of things that have no model yet. The people add some of their own.</param>
        public void MapIsWritten(int things, bool hasPeople)
        {
            _jobs.Done(Area, Map).Correct(ThingPictures, things + (hasPeople ? 4 : 0)).Correct(Things, things + (hasPeople ? 4 : 0));
            if (!hasPeople) _jobs.Done(People, BodyPictures, Bodies, Motions);
            _ = TellAsync();
        }

        /// <summary>Everything is described: what is still to be made is known exactly.</summary>
        public void IsWritten(IReadOnlyList<AppearanceRequest> missing)
        {
            int things = missing.Count(r => r.Kind == AppearanceKind.Object), bodies = missing.Count - things;
            _jobs.Done(Area, Map, Build, People).Correct(ThingPictures, things).Correct(Things, things)
                .Correct(BodyPictures, bodies).Correct(Bodies, bodies).Correct(Motions, missing.Count(r => r.Kind == AppearanceKind.Character));
            _ = TellAsync();
        }
    }
}
