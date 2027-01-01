using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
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

        private static string Home()
        {
            string home = Environment.GetEnvironmentVariable("ECHOCRADLE_HOME");
            return string.IsNullOrEmpty(home)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EchoCradle")
                : home;
        }

        /// <summary>Where a standalone service on this port keeps its token (orchestrator/service_token.py).</summary>
        public static string TokenPath(int port) => Path.Combine(Home(), "service-" + port + ".token");

        /// <summary>
        /// Uses the standalone service that runs on this PC, found by its token file; null when none
        /// runs. Only one service can own the models, so the game must not start a second one.
        /// </summary>
        public static Task<OwnedOrchestrator> AttachToRunningAsync(CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                string[] files;
                try { files = Directory.GetFiles(Home(), "service-*.token"); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return null; }
                foreach (string file in files)
                {
                    string name = Path.GetFileNameWithoutExtension(file).Substring("service-".Length);
                    // A service that was killed leaves its file behind: nothing listens there any more.
                    if (!int.TryParse(name, out int port) || port < 1 || port > 65535 ||
                        !await ListensAsync(port).ConfigureAwait(false)) continue;
                    try { return await AttachAsync(port, cancellationToken).ConfigureAwait(false); }
                    catch (OrchestratorException) { } // Another program on that port, or a service that is ending.
                }
                return null;
            });
        }

        /// <summary>
        /// The running service the game uses: the one on <paramref name="port"/> when given, else any on
        /// this PC. Null when none runs, so the caller starts one. Throws when the service on the given
        /// port runs but cannot be used.
        /// </summary>
        public static async Task<OwnedOrchestrator> FindRunningAsync(int? port, CancellationToken cancellationToken = default)
        {
            if (port is int wanted)
            {
                try { return await AttachAsync(wanted, cancellationToken).ConfigureAwait(false); }
                catch (OrchestratorException error) when (error.Code == "ORCHESTRATOR_NOT_RUNNING") { }
            }
            return await AttachToRunningAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<bool> ListensAsync(int port)
        {
            using (var probe = new TcpClient())
            {
                Task connect = probe.ConnectAsync(IPAddress.Loopback, port);
                bool listens = await Task.WhenAny(connect, Task.Delay(500)).ConfigureAwait(false) == connect &&
                    connect.Status == TaskStatus.RanToCompletion;
                if (!listens) _ = connect.ContinueWith(late => late.Exception, TaskScheduler.Default); // Observed.
                return listens;
            }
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
                // A service that was killed leaves its token file behind.
                if (!await ListensAsync(port).ConfigureAwait(false)) throw new OrchestratorException("ORCHESTRATOR_NOT_RUNNING");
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