using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>Runs a test like the game runs: everything after an await goes on in the same thread, frame by frame.</summary>
    public sealed class OneThread : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object)> _work = new ConcurrentQueue<(SendOrPostCallback, object)>();

        public override void Post(SendOrPostCallback call, object state) => _work.Enqueue((call, state));

        /// <param name="frame">Called again and again until the test is over.</param>
        public static void Run(Func<Task> test, Action frame = null, int seconds = 30)
        {
            SynchronizationContext before = Current;
            var context = new OneThread();
            SetSynchronizationContext(context);
            try
            {
                Task running = test();
                var clock = Stopwatch.StartNew();
                while (!running.IsCompleted)
                {
                    if (clock.Elapsed.TotalSeconds > seconds) Assert.Fail("The test did not end in time.");
                    frame?.Invoke();
                    for (int i = context._work.Count; i > 0 && context._work.TryDequeue(out (SendOrPostCallback call, object state) work); i--) work.call(work.state);
                    Thread.Sleep(1);
                }
                running.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(before); }
        }

        public static async Task Until(Func<bool> condition, string what, int seconds = 10)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed.TotalSeconds > seconds) Assert.Fail("Did not happen: " + what);
                await Task.Yield();
            }
        }
    }
}
