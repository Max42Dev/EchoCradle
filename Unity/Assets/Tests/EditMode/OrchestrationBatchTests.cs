using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>Job-graph wire contract: strict batch snapshots and client-side graph checks.</summary>
    public sealed class OrchestrationBatchTests
    {
        private static JObject Entry(string reference, string state, string phase, JToken wait = null) => new JObject
        {
            ["job_id"] = Guid.NewGuid().ToString("D"), ["ref"] = reference, ["kind"] = "image",
            ["priority"] = "blocking", ["state"] = state, ["phase"] = phase,
            ["wait"] = wait ?? JValue.CreateNull(), ["revision"] = 2
        };

        private static JObject Snapshot(params JObject[] jobs)
        {
            var phases = new JObject { ["queued"] = 0, ["waiting_dependency"] = 0, ["waiting_resources"] = 0, ["running"] = 0 };
            int done = 0;
            foreach (JObject job in jobs)
            {
                string phase = (string)job["phase"];
                if (phases[phase] != null) phases[phase] = (int)phases[phase] + 1;
                else done++;
            }
            return new JObject
            {
                ["v"] = 1, ["protocol_version"] = 1, ["service_instance_id"] = Guid.NewGuid().ToString("D"),
                ["batch_id"] = Guid.NewGuid().ToString("D"), ["state"] = done == jobs.Length ? "succeeded" : "active",
                ["revision"] = 7, ["total"] = jobs.Length, ["done"] = done, ["succeeded"] = done, ["failed"] = 0,
                ["cancelled"] = 0, ["phases"] = phases, ["jobs"] = new JArray(jobs)
            };
        }

        private static OrchestratorBatch Parse(JObject data)
        {
            try
            {
                return (OrchestratorBatch)Activator.CreateInstance(typeof(OrchestratorBatch),
                    BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { data, null }, null);
            }
            catch (TargetInvocationException error) { throw error.InnerException; }
        }

        [Test]
        public void BatchSnapshot_ReportsPhasesAndWaitReasons()
        {
            var wait = new JObject { ["reason"] = "resources", ["resource"] = "vram", ["required_gib"] = 12.0 };
            OrchestratorBatch batch = Parse(Snapshot(Entry("a-picture", "running", "running"),
                Entry("a-mesh", "queued", "waiting_dependency", new JObject { ["reason"] = "dependency" }),
                Entry("b-picture", "queued", "waiting_resources", wait)));
            Assert.That(batch.State, Is.EqualTo("active"));
            Assert.That(batch.Phases["running"], Is.EqualTo(1));
            Assert.That(batch.Jobs[2].Wait["required_gib"].Value<double>(), Is.EqualTo(12.0));
            Assert.That(batch.Jobs[0].Priority, Is.EqualTo(OrchestratorPriority.Blocking));
            Assert.That(batch.IsTerminal, Is.False);
        }

        [TestCase("phase")]
        [TestCase("priority")]
        [TestCase("wait")]
        [TestCase("count")]
        public void BatchSnapshot_IsStrict(string fault)
        {
            JObject running = Entry("a", "running", "running");
            JObject data = Snapshot(running);
            if (fault == "phase") running["phase"] = "waiting_resources";       // Only queued jobs wait.
            if (fault == "priority") running["priority"] = "urgent";
            if (fault == "wait") running["wait"] = new JObject { ["reason"] = "x" }; // Running jobs carry none.
            if (fault == "count") data["total"] = 2;
            data["jobs"] = new JArray(running);
            Assert.Throws<OrchestratorException>(() => Parse(data));
        }

        [Test]
        public void BatchJob_RefusesReservedFields_AndClientChecksTheGraphBeforeSending()
        {
            var job = new OrchestratorBatchJob("a", "image", OrchestratorPriority.Background,
                new JObject { ["text"] = "lamp", ["seed"] = 1 });
            JObject wire = (JObject)typeof(OrchestratorBatchJob).GetMethod("ToWire", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(job, null);
            Assert.That((string)wire["priority"], Is.EqualTo("background"));
            Assert.That((string)wire["ref"], Is.EqualTo("a"));

            var client = (OrchestratorClient)Activator.CreateInstance(typeof(OrchestratorClient),
                BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "http://127.0.0.1:9", "offline-token" }, null);
            try
            {
                var forward = new List<OrchestratorBatchJob>
                {
                    new OrchestratorBatchJob("mesh", "image_to_3d", OrchestratorPriority.Blocking,
                        new JObject { ["seed"] = 1 }, inputJob: "picture"),
                    new OrchestratorBatchJob("picture", "image", OrchestratorPriority.Blocking,
                        new JObject { ["text"] = "lamp", ["seed"] = 1 })
                };
                OrchestratorException error = Assert.ThrowsAsync<OrchestratorException>(() => client.SubmitBatchAsync(forward));
                Assert.That(error.Code, Is.EqualTo("INVALID_SPEC"));
                var duplicate = new List<OrchestratorBatchJob> { job, job };
                Assert.ThrowsAsync<OrchestratorException>(() => client.SubmitBatchAsync(duplicate));
                Assert.ThrowsAsync<OrchestratorException>(() => client.SubmitBatchAsync(new List<OrchestratorBatchJob>()));
            }
            finally { client.Dispose(); }
        }
    }
}
