using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// Tells the orchestrator what is going to be asked for, before the jobs can exist: most of them need the answer of an
    /// earlier one, which the game turns into their input. Numbers are estimates until they are corrected. With this
    /// the orchestrator decides better what runs where and which model stays loaded. It is only a hint: without it, or when
    /// it cannot be delivered, every job runs all the same.
    /// </summary>
    public sealed class JobPlan
    {
        private sealed class Expected
        {
            public string Kind, Subject;
            public int Jobs;
            public string[] After;
        }

        private sealed class Working : IDisposable
        {
            public (JobPlan, string) Before;
            public void Dispose() => Current.Value = Before;
        }

        private static readonly AsyncLocal<(JobPlan plan, string task)> Current = new AsyncLocal<(JobPlan, string)>();

        private readonly OrchestratorClient _client;
        private readonly OrchestratorPriority _priority;
        private readonly Dictionary<string, Expected> _open = new Dictionary<string, Expected>();
        private readonly HashSet<string> _done = new HashSet<string>();
        private readonly SemaphoreSlim _one = new SemaphoreSlim(1, 1);
        private string _id;

        public JobPlan(OrchestratorClient client, OrchestratorPriority priority)
        {
            _client = client;
            _priority = priority;
        }

        /// <summary>Adds a task or corrects its number of jobs; none left means it is done.</summary>
        /// <param name="kind">text, image, image_to_3d or animate_3d.</param>
        /// <param name="after">Tasks whose answers it needs.</param>
        public JobPlan Expect(string task, string kind, int jobs, OrchestratorSubject? subject = null, params string[] after)
        {
            lock (_open)
            {
                if (_done.Contains(task)) return this;
                if (jobs <= 0) Finish(task);
                else _open[task] = new Expected { Kind = kind, Jobs = jobs, Subject = subject == null ? null : OrchestratorSubjects.Wire(subject.Value), After = after };
            }
            return this;
        }

        public JobPlan Correct(string task, int jobs)
        {
            lock (_open)
            {
                if (jobs <= 0) Finish(task);
                else if (_open.TryGetValue(task, out Expected expected)) expected.Jobs = jobs;
            }
            return this;
        }

        public JobPlan Done(params string[] tasks)
        {
            lock (_open)
                foreach (string task in tasks) Finish(task);
            return this;
        }

        private void Finish(string task)
        {
            if (_open.Remove(task)) _done.Add(task);
        }

        /// <summary>Sends how it stands now.</summary>
        public async Task TellAsync()
        {
            if (_client == null) return;
            await _one.WaitAsync();
            try
            {
                var tasks = new JArray();
                string[] done;
                lock (_open)
                {
                    done = _done.ToArray();
                    foreach (KeyValuePair<string, Expected> e in _open)
                    {
                        var task = new JObject
                        {
                            ["ref"] = e.Key, ["kind"] = e.Value.Kind, ["priority"] = OrchestratorPriorities.Wire(_priority), ["jobs"] = Math.Min(e.Value.Jobs, 1000),
                            ["after"] = new JArray(e.Value.After.Where(_open.ContainsKey))
                        };
                        if (e.Value.Subject != null) task["subject"] = e.Value.Subject;
                        tasks.Add(task);
                    }
                }
                if (_id == null && tasks.Count == 0) return;
                _id = await _client.AnnounceAsync(_id, new JObject { ["tasks"] = tasks, ["done"] = new JArray(done) });
            }
            catch (Exception error) { Debug.LogWarning("JOB_PLAN not told: " + error.Message); }
            finally { _one.Release(); }
        }

        /// <summary>Nothing more will come.</summary>
        public Task CloseAsync()
        {
            lock (_open)
                foreach (string task in _open.Keys.ToList()) Finish(task);
            return TellAsync();
        }

        /// <summary>Text jobs asked for until this is disposed belong to the task; other kinds name theirs (<see cref="Tag"/>).</summary>
        public IDisposable Doing(string textTask = null)
        {
            var working = new Working { Before = Current.Value };
            Current.Value = (this, textTask);
            return working;
        }

        /// <summary>The name of a task of the plan that is being worked on, as jobs carry it; null without one.</summary>
        internal static string Tag(string task)
        {
            JobPlan plan = Current.Value.plan;
            return plan?._id == null || task == null ? null : plan._id + "/" + task;
        }

        internal static string TextTag => Tag(Current.Value.task);
    }
}
