using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>Owns a contained Windows service (<see cref="StartAsync"/>) or uses a running one
    /// without shutdown/kill authority (<see cref="AttachAsync"/>).</summary>
    public sealed class OwnedOrchestrator : IDisposable
    {
        private readonly object _sync = new object();
        private WindowsOrchestratorProcess _process;
        private Task _close;
        public OrchestratorClient Client { get; private set; }
        public bool IsOwned => _process != null;

        private OwnedOrchestrator() { }

        /// <summary>Where a standalone service on this port keeps its token (orchestrator/service_token.py).</summary>
        public static string TokenPath(int port)
        {
            string home = Environment.GetEnvironmentVariable("ECHOCRADLE_HOME");
            if (string.IsNullOrEmpty(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EchoCradle");
            return Path.Combine(home, "service-" + port + ".token");
        }

        /// <summary>
        /// Uses the standalone service on this loopback port. Closing only disconnects this client:
        /// the service and its models stay. ORCHESTRATOR_NOT_RUNNING when nothing answers.
        /// </summary>
        public static Task<OwnedOrchestrator> AttachAsync(int port, CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                string token;
                try { token = File.ReadAllText(TokenPath(port)).Trim(); }
                catch (Exception) { throw new OrchestratorException("ORCHESTRATOR_NOT_RUNNING"); }
                using (var answer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    // A running service answers at once, also while it still loads models.
                    answer.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        return new OwnedOrchestrator
                        {
                            Client = await OrchestratorClient.ConnectAsync("http://127.0.0.1:" + port, token,
                                answer.Token).ConfigureAwait(false)
                        };
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new OrchestratorException("ORCHESTRATOR_NOT_RUNNING");
                    }
                }
            });
        }

        /// <summary>
        /// Launches the configured absolute Python executable from the package root
        /// (the directory containing orchestrator/service.py). Model provisioning is background work.
        /// </summary>
        public static Task<OwnedOrchestrator> StartAsync(string pythonExecutable, string packageRoot,
            CancellationToken cancellationToken = default, string configPath = null)
        {
            return Task.Run(async () =>
            {
                var owner = new OwnedOrchestrator();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    byte[] random = new byte[32];
                    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                        rng.GetBytes(random);
                    string token = Convert.ToBase64String(random);
                    Array.Clear(random, 0, random.Length);
                    owner._process = WindowsOrchestratorProcess.Launch(pythonExecutable, packageRoot, token,
                        configPath);
                    JObject bootstrap = await owner._process.BootstrapAsync(cancellationToken).ConfigureAwait(false);
                    OrchestratorWire.Integer(bootstrap["protocol_version"], 1, 1);
                    int port = OrchestratorWire.Integer(bootstrap["port"], 1, 65535);
                    string instance = OrchestratorWire.Id(bootstrap["service_instance_id"]);
                    using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        Task<OrchestratorClient> connect = OrchestratorClient.ConnectAsync(
                            "http://127.0.0.1:" + port, token, startup.Token);
                        // Fail early if the contained process exits during startup.
                        while (!connect.IsCompleted)
                        {
                            if (owner._process.Exited) startup.Cancel();
                            await Task.WhenAny(connect, Task.Delay(100)).ConfigureAwait(false);
                        }
                        owner.Client = await connect.ConfigureAwait(false);
                    }
                    if (owner.Client.Instance != instance) throw new OrchestratorException("INSTANCE_CHANGED");
                    cancellationToken.ThrowIfCancellationRequested();
                    return owner;
                }
                catch (OperationCanceledException)
                {
                    owner._process?.Dispose();
                    await owner.CloseAsync().ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested) throw;
                    throw new OrchestratorException("STARTUP_FAILED");
                }
                catch (OrchestratorException)
                {
                    owner._process?.Dispose();
                    await owner.CloseAsync().ConfigureAwait(false);
                    throw;
                }
                catch (Exception)
                {
                    owner._process?.Dispose();
                    await owner.CloseAsync().ConfigureAwait(false);
                    throw new OrchestratorException("STARTUP_FAILED");
                }
            });
        }

        public Task CloseAsync()
        {
            lock (_sync)
            {
                if (_close == null)
                {
                    _close = Task.Run(async () =>
                    {
                        try
                        {
                            using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                            {
                                if (_process != null && Client != null && !_process.Exited)
                                {
                                    try { await Client.ShutdownAsync(cleanup.Token).ConfigureAwait(false); }
                                    catch (Exception) { }
                                }
                                if (Client != null) await Client.CloseAsync().ConfigureAwait(false);
                                if (_process != null)
                                {
                                    while (!_process.Exited && !cleanup.IsCancellationRequested)
                                        await Task.Delay(50).ConfigureAwait(false);
                                }
                            }
                        }
                        finally
                        {
                            _process?.Dispose();
                            _process?.CloseOutput();
                        }
                    });
                }
                return _close;
            }
        }

        /// <summary>Immediate kill-on-close containment; use CloseAsync for graceful drain.</summary>
        public void Dispose()
        {
            _process?.Dispose();
            Client?.Dispose();
            _ = CloseAsync();
        }
    }
}