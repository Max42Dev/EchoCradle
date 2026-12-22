using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Interview;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    public enum GamePhase
    {
        MainMenu,
        Interview,
        GeneratingWorld,
        PreparingRegion,
        Exploring
    }

    public enum PreparationChoice
    {
        None,
        Retry,
        Back
    }

    public enum HudTab
    {
        None,
        CharacterSheet,
        Inventory,
        Journal,
        GodMode
    }

    /// <summary>
    /// Complete playable Unity RPG runtime controller:
    /// - Main Menu (New World / 1-slot-per-story Save History Dropdown / Fullscreen & Voice toggles / Exit Game)
    /// - Narrator Interview (voice + text) for theme, player identity, character concept, companion name
    /// - 3D world built only from locally generated meshes: every appearance a region needs is
    ///   generated, stored and imported behind a loading screen before the region is shown
    /// - 3D WASD + Mouse/Arrow exploration, raycast/proximity interaction, NPC conversation,
    ///   skill checks, combat, progression spending, frontier region generation, TTS/STT, and God Mode!
    /// </summary>
    public sealed class EchoCradleGameController : MonoBehaviour
    {
        [SerializeField, Tooltip("Optional exploration camera tuning; built-in defaults when empty.")]
        private ThirdPersonCameraSettings cameraSettings;

        private JObject _baseConfig;
        private InterviewLaunchOptions _launchOptions;
        private OwnedOrchestrator _owner;
        private CancellationTokenSource _appCts = new CancellationTokenSource();
        private CancellationTokenSource _speechCts;
        private Task _companionBootstrapTask;
        private Task _shutdownTask;
        private bool _quitting;
        private bool _destroyed;
        private bool _companionReady;
        private string _companionStatus = "Starting local AI orchestrator…";

        // Audio (TTS + STT + Placeholder SFX)
        private AudioSource _voiceSource;
        private AudioSource _sfxSource;
        private AudioClip _playingVoiceClip;
        private AudioClip _sfxInteract, _sfxCombat, _sfxSuccess, _sfxTravel;
        private MicrophoneCapture _microphone;
        private bool _voiceEnabled = true;
        private bool _pushToTalkRecording;
        private readonly Queue<byte[]> _utteranceQueue = new Queue<byte[]>();

        // State & Services
        private GamePhase _phase = GamePhase.MainMenu;
        private HudTab _activeTab = HudTab.None;
        private WorldRepository _repo;
        private WorldGenerationCoordinator _worldArchitect;
        private GameplayAgentService _agentService;
        private GodModeAgentService _godService;
        private List<SaveSlotSummary> _saveSlots = new List<SaveSlotSummary>();
        private readonly Dictionary<string, int> _selectedSaveHistoryIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private string _openSaveDropdownSlotId = "";
        private Vector2 _saveDropdownScroll;

        // Interview state
        private InterviewState _interviewState;
        private readonly JArray _interviewHistory = new JArray();
        private bool _interviewWaitingInput;

        // 3D Scene Presentation
        private GameObject _worldRoot;
        private GameObject _playerObject;
        private CharacterMotion _playerMotion;
        private Light _sunLight;
        private Camera _mainCamera;
        private int _renderedSceneVersion = -1;
        private string _renderedRegionId = "";
        private readonly Dictionary<string, WorldObjectView> _spawnedViews = new Dictionary<string, WorldObjectView>(StringComparer.OrdinalIgnoreCase);
        // Third-person mouse look: the mouse steers the camera and the character faces where it looks.
        private ThirdPersonCameraSettings _cameraTuning;
        private bool _ownsCameraTuning;
        private ThirdPersonCamera _camera;
        private bool _mouseLook = true;
        private bool _cursorCaptured;
        private readonly MouseLookPointer _lookPointer = new MouseLookPointer();
        private float _playerYaw;
        // Jump: height of the player's feet above the ground and vertical speed while airborne.
        private float _jumpOffset;
        private float _jumpVelocity;
        private bool _textFieldFocused;
        private bool _focusChatRequested;
        private bool _clearFocusRequested;
        private bool _automated;
        private bool _cameraOverride;
        private readonly RaycastHit[] _selectionHits = new RaycastHit[16];
        private Vector3 _cameraOverridePosition;
        private Vector3 _cameraOverrideTarget;

        // Generated scene appearances (no region is shown before all of its meshes are ready)
        private SceneAssetLibrary _sceneAssets;
        private Task _preparationTask;
        private string _prepTitle = "";
        private PreparationFailure _prepFailure;
        private PreparationChoice _prepChoice;
        private double _prepStartedAt;
        private PreparationReport _lastPreparation;
        private int _loadingScreenShows;
        /// <summary>The loading screen shows the adopted background preparation (travel hand-off).</summary>
        private bool _prepShowsBackground;
        /// <summary>The loading screen waits for the language model to answer before play resumes.</summary>
        private bool _prepWaking;
        private double _prepWakeStartedAt;
        /// <summary>Generations started when the storyteller last answered (only generation evicts
        /// it); -1 until the first loading screen, which always waits for it.</summary>
        private int _generationsAtWake = -1;
        /// <summary>Behind a loading screen: a reload plus a cold first prompt took 230 s (exp. 0120).</summary>
        private const int WakeDeadlineMs = 10 * 60 * 1000;
        public double LastWakeSeconds { get; private set; } = -1;

        // Background preparation of the areas behind the current region's exits
        private NearbyAreaPreparation _nearby;
        private string _nearbyStatus = "";
        private float _nearbyStatusAt;
        private float _nearbyReadySince = -1f;
        private Task _travelTask;
        private TravelReport _lastTravel;

        // Conversation tracking (background authoring waits while the player talks)
        private const float ConversationIdleSeconds = 90f;
        private int _interactiveCalls;
        private float _interactiveStartedAt;
        private float _lastInteractiveAt = -1000f;

        // Interaction & Busy State
        private WorldObjectView _selectedTarget;
        private bool _busy;
        private string _busyMessage = "";
        private string _narratorBanner = "";
        private string _chatInput = "";
        private string _godInput = "";
        private string _activeNpcConversationId = "";
        private Vector2 _logScroll;
        private Vector2 _panelScroll;
        private readonly List<string> _feedLines = new List<string>();
        private string _cachedFeedText = "";
        private readonly GUIContent _cachedFeedContent = new GUIContent("");

        // Cached IMGUI styles (allocated once)
        private GUIStyle _headerStyle, _boxStyle, _feedStyle, _buttonStyle, _tagStyle, _bannerStyle, _inputStyle, _dropdownItemStyle, _statusStyle, _crosshairStyle;

        private const string ControlsMouseLook = "WASD: Walk | Shift: Run | Space: Jump\nMouse: Look | Click/F: Interact\nEnter: Chat | Alt/Tab: Cursor | Wheel: Zoom";
        private const string ControlsFreeCursor = "WASD: Walk | Shift: Run | Space: Jump\nRMB/QE: Camera | Click/F: Interact\nEnter: Chat | Tab: Mouse look | Wheel: Zoom";

        // Public API for automated PlayMode / smoke testing
        public GamePhase Phase => _phase;
        /// <summary>True while an action runs or a region's 3D models are being prepared.</summary>
        public bool IsBusy => _busy || IsPreparingRegion;
        public bool CompanionReady => _companionReady;
        public WorldRepository Repository => _repo;
        public IReadOnlyList<SaveSlotSummary> SaveSlots => _saveSlots;
        public string NarratorBanner => _narratorBanner;
        public IReadOnlyList<string> FeedLines => _feedLines;
        public string ActiveNpcConversationId => _activeNpcConversationId;
        public OrchestratorClient ActiveOrchestratorClient => _owner?.Client;
        public SceneAssetLibrary SceneAssets => _sceneAssets;
        public PreparationReport LastPreparation => _lastPreparation;
        public PreparationFailure PendingPreparationFailure => _prepFailure;
        public bool IsPreparingRegion => _preparationTask != null && !_preparationTask.IsCompleted;
        public IReadOnlyDictionary<string, WorldObjectView> SpawnedViews => _spawnedViews;
        public Camera MainCamera => _mainCamera;
        public string SaveRootOverride { get; set; }
        /// <summary>Background preparation of the areas behind the current region's exits.</summary>
        public NearbyAreaPreparation NearbyPreparation => _nearby;
        /// <summary>The HUD line about nearby-area preparation ("" when nothing to say).</summary>
        public string NearbyStatus => _nearbyStatus;
        /// <summary>How often the loading screen was shown (play-test evidence).</summary>
        public int LoadingScreenShows => _loadingScreenShows;
        public TravelReport LastTravel => _lastTravel;
        /// <summary>Seconds from the player's line to the NPC's reply appearing (the director beat after it not included).</summary>
        public double LastNpcReplySeconds { get; private set; }
        /// <summary>The player is talking to someone or waits for an interactive reply.</summary>
        public bool InConversation =>
            _interactiveCalls > 0 ||
            !string.IsNullOrEmpty(_activeNpcConversationId) && Time.realtimeSinceStartup - _lastInteractiveAt < ConversationIdleSeconds;

        /// <summary>Measured outcome of one travel (for logs and play-test evidence).</summary>
        public sealed class TravelReport
        {
            public string ExitId = "";
            public string DestinationId = "";
            public bool Frontier;
            public bool FrontierAuthoredAhead;
            public bool AdoptedBackgroundAssets;
            public bool LoadingScreenShown;
            public int GenerationCalls;
            public double Seconds;
            public double WaitedForBackgroundSeconds;
            public bool Ok;
            public string Error = "";
        }

        private void Awake()
        {
            Application.runInBackground = true;
            Application.wantsToQuit += WantsToQuit;
            SetupAudioAndCamera();
            _ownsCameraTuning = cameraSettings == null;
            _cameraTuning = _ownsCameraTuning ? ScriptableObject.CreateInstance<ThirdPersonCameraSettings>() : cameraSettings;
            _camera = new ThirdPersonCamera(_cameraTuning);
            _sceneAssets = gameObject.AddComponent<SceneAssetLibrary>();
            _nearby = new NearbyAreaPreparation(new NearbyHost(this), line => Debug.Log("NEARBY " + line));
            LoadLaunchConfiguration();
            RefreshSaveSlots();

            // Automated play-tests never grab the mouse.
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--rpg-smoke") >= 0)
            {
                _automated = true;
                gameObject.AddComponent<RpgSmokeDriver>();
            }
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--scene-asset-smoke") >= 0)
            {
                _automated = true;
                gameObject.AddComponent<SceneAssetSmokeDriver>();
            }

            _companionBootstrapTask = BootstrapOrchestratorAsync();
        }

        private void SetupAudioAndCamera()
        {
            _mainCamera = Camera.main;
            if (_mainCamera == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                _mainCamera = camGo.AddComponent<Camera>();
                camGo.AddComponent<AudioListener>();
            }
            _mainCamera.clearFlags = CameraClearFlags.SolidColor;
            _mainCamera.backgroundColor = new Color(0.09f, 0.11f, 0.16f, 1f);

            var lightGo = new GameObject("Directional Light");
            lightGo.transform.SetParent(transform, false);
            lightGo.transform.rotation = Quaternion.Euler(48f, -35f, 0f);
            _sunLight = lightGo.AddComponent<Light>();
            _sunLight.type = LightType.Directional;
            _sunLight.intensity = 1.15f;
            _sunLight.color = new Color(1f, 0.97f, 0.92f);
            RenderSettings.ambientLight = new Color(0.42f, 0.44f, 0.48f);

            _voiceSource = GetComponent<AudioSource>();
            if (_voiceSource == null) _voiceSource = gameObject.AddComponent<AudioSource>();
            _voiceSource.playOnAwake = false;
            _voiceSource.spatialBlend = 0f;

            var sfxGo = new GameObject("PlaceholderSfx");
            sfxGo.transform.SetParent(transform, false);
            _sfxSource = sfxGo.AddComponent<AudioSource>();
            _sfxSource.playOnAwake = false;
            _sfxSource.spatialBlend = 0f;

            _sfxInteract = WorldSceneFactory.CreatePlaceholderTone("sfx_interact", 520f, 0.10f);
            _sfxCombat = WorldSceneFactory.CreatePlaceholderTone("sfx_combat", 190f, 0.18f);
            _sfxSuccess = WorldSceneFactory.CreatePlaceholderTone("sfx_success", 740f, 0.16f);
            _sfxTravel = WorldSceneFactory.CreatePlaceholderTone("sfx_travel", 410f, 0.24f);
        }

        private void LoadLaunchConfiguration()
        {
            string buildRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string projectRoot = Directory.Exists(Path.Combine(buildRoot, "Assets"))
                ? buildRoot
                : Path.GetFullPath(Path.Combine(buildRoot, "../.."));

            string dataFile = Path.Combine(projectRoot, "Assets", "Data", "Interview.json");
            _baseConfig = File.Exists(dataFile)
                ? JObject.Parse(File.ReadAllText(dataFile, Encoding.UTF8))
                : DefaultRuntimeConfig();

            string defaultGameCfg = Path.Combine(projectRoot, "Assets", "Data", "OrchestratorGame.json");
            if (!File.Exists(defaultGameCfg))
            {
                defaultGameCfg = Path.Combine(Application.persistentDataPath, "OrchestratorGame.json");
                File.WriteAllText(defaultGameCfg, DefaultOrchestratorGameConfigJson(), Encoding.UTF8);
            }
            if (_baseConfig["service"] is JObject svc && svc["configPath"] == null)
                svc["configPath"] = defaultGameCfg;

            _launchOptions = new InterviewLaunchOptions(_baseConfig, projectRoot, Environment.GetCommandLineArgs());
            _voiceEnabled = !_launchOptions.TextOnly;
            if (_baseConfig["vad"] is JObject vad && vad["nativeDirectory"] != null)
                vad["nativeDirectory"] = InterviewLaunchOptions.Resolve(projectRoot, (string)vad["nativeDirectory"]);
        }

        /// <summary>
        /// Logs background model loading as the service reports it. Observation only: nothing
        /// waits for it, and it stops once the service reports preload_done.
        /// </summary>
        private static async Task MonitorBackgroundStartupAsync(OrchestratorClient client, CancellationToken token)
        {
            try
            {
                for (int tick = 0; tick < 3600 && !token.IsCancellationRequested; tick++)
                {
                    JObject caps = await client.CapabilitiesAsync(token);
                    StartupTiming.LogServiceTimeline(caps);
                    if (caps?["startup"]?["timeline"] is JArray timeline)
                    {
                        foreach (JToken entry in timeline)
                        {
                            if ((string)entry["event"] == "preload_done") return;
                        }
                    }
                    await Task.Delay(1000, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                Debug.LogWarning("Startup monitor stopped: " + error.Message);
            }
        }

        private async Task BootstrapOrchestratorAsync()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--offline-fallback") >= 0)
            {
                _companionReady = false;
                _companionStatus = "Offline deterministic mode (--offline-fallback); only already-generated 3D models can be shown.";
                RebuildAgentServices(null);
                _sceneAssets.Configure(null, null, null, null);
                return;
            }

            _companionStatus = "Connecting to local Model Orchestrator…";
            StartupTiming.Mark("orchestrator-spawn");
            OwnedOrchestrator owner = null;
            try
            {
                owner = await OwnedOrchestrator.StartAsync(
                    _launchOptions.Python,
                    _launchOptions.PackageRoot,
                    _appCts.Token,
                    _launchOptions.ConfigPath);
                if (_appCts.IsCancellationRequested)
                {
                    await owner.CloseAsync();
                    return;
                }

                // Wait until background startup finishes resolving pipelines & loading TextHost ("ready" state)
                var readyCts = CancellationTokenSource.CreateLinkedTokenSource(_appCts.Token);
                readyCts.CancelAfter(TimeSpan.FromSeconds(150));
                JObject caps = null;
                try
                {
                    while (true)
                    {
                        caps = await owner.Client.CapabilitiesAsync(readyCts.Token);
                        string svcState = (string)caps["state"];
                        if (svcState == "ready") break;
                        if (svcState == "failed" || svcState == "stopped" || svcState == "draining")
                            throw new OrchestratorException("SERVICE_" + (svcState ?? "FAILED").ToUpperInvariant());
                        _companionStatus = "Starting local AI service (" + (svcState ?? "starting") + ")…";
                        await Task.Delay(350, readyCts.Token);
                    }
                }
                finally
                {
                    readyCts.Dispose();
                }

                _owner = owner;
                owner = null;
                _companionReady = true;
                StartupTiming.Mark("orchestrator-ready");
                StartupTiming.LogServiceTimeline(caps);
                _ = MonitorBackgroundStartupAsync(_owner.Client, _appCts.Token);
                _companionStatus = "Local Model Orchestrator ready (" + (_voiceEnabled ? "Voice + Text" : "Text Mode") + ").";
                RebuildAgentServices(_owner.Client);
                string imagePipeline = (string)caps.SelectToken("kinds.image.pipeline_id");
                string objectPipeline = (string)caps.SelectToken("kinds.image_to_3d.subjects.object.pipeline_id");
                string livingPipeline = (string)caps.SelectToken("kinds.image_to_3d.subjects.living.pipeline_id");
                string animationPipeline = (string)caps.SelectToken("kinds.animate_3d.pipeline_id");
                string animationState = (string)caps.SelectToken("kinds.animate_3d.state");
                if (animationState == "unsupported" || animationState == "disabled" || animationState == "unavailable")
                    animationPipeline = null;
                _sceneAssets.Configure(_owner.Client, imagePipeline, objectPipeline, livingPipeline, animationPipeline);
                Debug.Log("SCENE_ASSETS pipelines image=" + imagePipeline + " object=" + objectPipeline +
                          " living=" + livingPipeline +
                          " animate_3d=" + animationPipeline + " (" + animationState + ")");            }
            catch (Exception ex)
            {
                if (owner != null)
                {
                    try { await owner.CloseAsync(); }
                    catch (Exception) { owner.Dispose(); }
                }
                _companionReady = false;
                _companionStatus = "AI service unavailable (" + (ex is OrchestratorException oe ? oe.Code : ex.GetType().Name) + ") — deterministic fallback; only already-generated 3D models can be shown.";
                RebuildAgentServices(null);
                _sceneAssets.Configure(null, null, null, null);
            }
        }

        private void RebuildAgentServices(OrchestratorClient client)
        {
            _worldArchitect = new WorldGenerationCoordinator(client);
            _agentService = new GameplayAgentService(client);
            _godService = new GodModeAgentService(client, _worldArchitect);
        }

        private void Update()
        {
            if (_microphone != null)
            {
                try { _microphone.Poll(); }
                catch (Exception) { StopVoiceCapture(); }
            }

            if (_utteranceQueue.Count > 0 && !_busy && (_phase == GamePhase.Interview || _phase == GamePhase.Exploring))
            {
                byte[] pcm = _utteranceQueue.Dequeue();
                _ = HandleCapturedSpeechAsync(pcm);
            }

            UpdateCursorCapture();
            if (_phase != GamePhase.Exploring || _repo == null) return;
            UpdateNearbyStatus();

            if (_repo.SceneVersion != _renderedSceneVersion || _repo.Campaign.CurrentRegionId != _renderedRegionId)
                RequestSceneRefresh();
            if (_phase != GamePhase.Exploring) return;

            HandleExplorationMovementAndHotkeys();
        }

        /// <summary>Automated play-tests frame close-ups; normal play follows the player.</summary>
        /// <summary>Automated play-tests hold the player's gait (no keyboard); null = driven by movement.</summary>
        public CharacterMotion.Gait? PlayerGaitOverride { get; set; }

        public void SetCameraOverride(Vector3 position, Vector3 lookAt)
        {
            _cameraOverride = true;
            _cameraOverridePosition = position;
            _cameraOverrideTarget = lookAt;
        }

        public void ClearCameraOverride()
        {
            _cameraOverride = false;
            _camera.Snap();
        }

        /// <summary>True while the mouse steers the camera (cursor locked and hidden).</summary>
        public bool MouseLookActive => _cursorCaptured;

        /// <summary>
        /// Locks the cursor for mouse look while exploring; frees it for the HUD (panel open,
        /// typing, Alt held, Tab/Esc toggled off), menus, loading screens and play-tests.
        /// </summary>
        private void UpdateCursorCapture()
        {
            bool exploring = _phase == GamePhase.Exploring && _repo != null && _playerObject != null;
            bool freeCursorHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool capture = ThirdPersonCamera.ShouldCaptureCursor(_mouseLook, exploring, Application.isFocused,
                _activeTab != HudTab.None, _textFieldFocused, freeCursorHeld, _cameraOverride, _automated);
            // Re-assert too when something else (the Editor's Esc, focus loss) unlocked the cursor.
            if (capture == _cursorCaptured && (!capture || Cursor.lockState == CapturedLockMode)) return;
            SetCursorCaptured(capture);
        }

        /// <summary>
        /// Mouse look keeps the hidden cursor confined and recentres it itself (see
        /// <see cref="MouseLookPointer"/>) where it can; a locked cursor stops turning over remote
        /// desktops that send absolute pointer positions.
        /// </summary>
        private static CursorLockMode CapturedLockMode => CursorWarp.Supported ? CursorLockMode.Confined : CursorLockMode.Locked;

        private void SetCursorCaptured(bool capture)
        {
            _cursorCaptured = capture;
            Cursor.lockState = capture ? CapturedLockMode : CursorLockMode.None;
            Cursor.visible = !capture;
            if (!capture) return;
            _lookPointer.Restart();
            CursorWarp.ToWindowCenter();
        }

        /// <summary>Keeps the hidden cursor away from the window edges, or turns at the edge for a remote pointer.</summary>
        private void UpdateLookPointer()
        {
            if (!_cursorCaptured || !CursorWarp.Supported) return;
            var position = (Vector2)Input.mousePosition;
            var window = new Vector2(Screen.width, Screen.height);
            if (_lookPointer.Step(position, window, Time.unscaledTime)) CursorWarp.ToWindowCenter();
            float edge = _lookPointer.EdgeTurn(position, window);
            if (edge != 0f) _camera.Turn(edge * _cameraTuning.EdgeTurnSpeed * Time.deltaTime);
        }

        private void LateUpdate()
        {
            if (_phase != GamePhase.Exploring || _mainCamera == null) return;
            Transform cam = _mainCamera.transform;
            if (_cameraOverride)
            {
                cam.position = _cameraOverridePosition;
                cam.LookAt(_cameraOverrideTarget);
                return;
            }
            if (_playerObject == null) return;

            // Trail the player, then pull in where solid geometry (props, NPCs, the floor) blocks
            // the view. Entity colliders of non-solid things, the player included, are triggers.
            float dt = Time.deltaTime;
            // Follow only half of a jump so the view does not bounce with it.
            Vector3 pivot = _camera.UpdatePivot(_playerObject.transform.position - Vector3.up * (_jumpOffset * 0.5f), dt);
            float freeDistance = float.PositiveInfinity;
            if (Physics.SphereCast(pivot, _cameraTuning.CollisionRadius, _camera.BackDirection, out RaycastHit hit,
                    _camera.Distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                freeDistance = hit.distance;
            cam.position = _camera.PlaceCamera(freeDistance, dt);
            cam.rotation = _camera.Rotation;
        }

        /// <summary>The mouse is over the 3D view, not over a HUD panel (only meaningful with a free cursor).</summary>
        private bool PointerOverWorld()
        {
            Vector3 m = Input.mousePosition;
            if (m.x <= 340f || m.y <= 155f || m.y >= Screen.height - 120f) return false;
            return _activeTab == HudTab.None || m.x < Screen.width - 438f;
        }

        private void HandleExplorationMovementAndHotkeys()
        {
            if (Input.GetKeyDown(KeyCode.F1)) ToggleTab(HudTab.CharacterSheet);
            if (Input.GetKeyDown(KeyCode.F2)) ToggleTab(HudTab.Inventory);
            if (Input.GetKeyDown(KeyCode.F3)) ToggleTab(HudTab.Journal);
            if (Input.GetKeyDown(KeyCode.F4) || Input.GetKeyDown(KeyCode.BackQuote)) ToggleTab(HudTab.GodMode);
            if (Input.GetKeyDown(KeyCode.F5) && _repo != null)
            {
                _repo.SaveToDisk();
                AppendFeed("[Save] World saved to " + _repo.SaveFolder);
                PlaySfx(_sfxSuccess);
            }

            bool typing = _textFieldFocused;

            // Esc leaves the chat box, else frees the cursor; Tab toggles mouse look; Enter opens the chat box.
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (typing) _clearFocusRequested = true;
                else _mouseLook = false;
            }
            if (!typing)
            {
                // Alt+Tab switches windows; it must not toggle mouse look as well.
                bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
                if (Input.GetKeyDown(KeyCode.Tab) && !altHeld) _mouseLook = !_mouseLook;
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) _focusChatRequested = true;
            }

            // Camera: the mouse while the cursor is captured, right-drag while it is free, Q/E, scroll zoom.
            if (_cursorCaptured || (Input.GetMouseButton(1) && GUIUtility.hotControl == 0))
                _camera.Look(Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y"));
            UpdateLookPointer();
            if (!typing)
            {
                if (Input.GetKey(KeyCode.Q)) _camera.Turn(-_cameraTuning.KeyTurnSpeed * Time.deltaTime);
                if (Input.GetKey(KeyCode.E)) _camera.Turn(_cameraTuning.KeyTurnSpeed * Time.deltaTime);
            }
            float scroll = Input.GetAxis("Mouse ScrollWheel");
            if (Mathf.Abs(scroll) > 0.001f && (_cursorCaptured || PointerOverWorld()))
                _camera.Zoom(scroll);

            // Left-click selects a world entity: under the crosshair in mouse look, else under the cursor.
            if (Input.GetMouseButtonDown(0) && GUIUtility.hotControl == 0)
            {
                if (_cursorCaptured) TrySelectAtScreenPoint(new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f));
                else if (PointerOverWorld()) TrySelectAtScreenPoint(Input.mousePosition);
            }

            if (_playerObject == null) return;
            // No walking while an action runs or while typing in a text field.
            bool canAct = !_busy && !typing;

            Vector3 moveDir = Vector3.zero;
            bool moved = false;
            bool running = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float h = 0f, v = 0f;
            if (canAct)
            {
                if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) h -= 1f;
                if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) h += 1f;
                if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow)) v += 1f;
                if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) v -= 1f;
            }

            if (Mathf.Abs(h) > 0.01f || Mathf.Abs(v) > 0.01f)
            {
                moveDir = (_camera.FlatRotation * new Vector3(h, 0f, v)).normalized;
                float speed = running ? _cameraTuning.RunSpeed : _cameraTuning.WalkSpeed;
                Vector3 candidate = _playerObject.transform.position + moveDir * (speed * Time.deltaTime);

                RegionRecord reg = _repo.CurrentRegion;
                float boundX = (reg?.Width ?? 32f) * 0.5f - 1.0f;
                float boundZ = (reg?.Depth ?? 32f) * 0.5f - 1.0f;
                candidate.x = Mathf.Clamp(candidate.x, -boundX, boundX);
                candidate.z = Mathf.Clamp(candidate.z, -boundZ, boundZ);
                candidate.y = 0f;

                if (!WouldCollideWithSolidProp(reg, candidate, 0.55f))
                {
                    _playerObject.transform.position = candidate;
                    moved = true;
                    CharacterRecord player = _repo.Player;
                    if (player != null)
                        player.Position = new Vec3Data(candidate.x, candidate.y, candidate.z); // saved on the ground
                }
            }

            if (canAct && Input.GetKeyDown(KeyCode.Space)) TryJump();
            UpdateJump(Time.deltaTime);

            if (_playerMotion != null)
                _playerMotion.SetGait(PlayerGaitOverride ?? (!moved ? CharacterMotion.Gait.Still
                    : running ? CharacterMotion.Gait.Running : CharacterMotion.Gait.Walking));

            // Facing: in mouse look the character faces where the camera looks (strafe / backpedal);
            // with a free cursor it turns toward its walking direction.
            bool turn = _cursorCaptured || moveDir != Vector3.zero;
            if (turn)
            {
                float targetYaw = _cursorCaptured ? _camera.Yaw : ThirdPersonCamera.HeadingOf(moveDir);
                _playerYaw = ThirdPersonCamera.TurnToward(_playerYaw, targetYaw, _cameraTuning.CharacterTurnSpeed, Time.deltaTime);
                _playerObject.transform.rotation = Quaternion.Euler(0f, _playerYaw, 0f);
                CharacterRecord playerRecord = _repo.Player;
                if (playerRecord != null) playerRecord.FacingYaw = _playerYaw; // Saved with the next save.
            }

            if (canAct && Input.GetKeyDown(KeyCode.F))
            {
                WorldObjectView target = _selectedTarget != null ? _selectedTarget : FindNearestInteractable(4.5f);
                if (target != null)
                {
                    _selectedTarget = target;
                    TriggerPrimaryInteraction(target);
                }
            }
        }

        /// <summary>The player's feet are off the ground (mid-jump).</summary>
        public bool PlayerAirborne => _jumpOffset > 0f || _jumpVelocity > 0f;

        /// <summary>Starts a jump (Space) when the player stands on the ground; also used by play-tests.</summary>
        public bool TryJump()
        {
            if (_playerObject == null || PlayerAirborne || _phase != GamePhase.Exploring) return false;
            _jumpVelocity = _cameraTuning.JumpSpeed;
            if (_playerMotion != null) _playerMotion.PlayJump(_cameraTuning.JumpAirSeconds);
            return true;
        }

        /// <summary>Moves the player along the jump arc; the ground is flat (y = 0).</summary>
        private void UpdateJump(float deltaTime)
        {
            if (_playerObject == null || !PlayerAirborne) return;
            _jumpVelocity -= _cameraTuning.Gravity * deltaTime;
            _jumpOffset += _jumpVelocity * deltaTime;
            if (_jumpOffset <= 0f)
            {
                _jumpOffset = 0f;
                _jumpVelocity = 0f;
            }
            Vector3 position = _playerObject.transform.position;
            position.y = _jumpOffset;
            _playerObject.transform.position = position;
        }

        /// <summary>Mouse-click selection path; also used by automated play-tests.</summary>
        public WorldObjectView TrySelectAtScreenPoint(Vector3 screenPoint)
        {
            if (_mainCamera == null || _phase != GamePhase.Exploring) return null;
            Ray ray = _mainCamera.ScreenPointToRay(screenPoint);
            // The player stands under the crosshair in mouse look: look past it. The nearest entity
            // wins unless solid scenery without an entity (floor, rails) is in front of it.
            int count = Physics.RaycastNonAlloc(ray, _selectionHits, 80f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Collide);
            WorldObjectView view = null;
            float nearest = float.PositiveInfinity;
            float blocked = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = _selectionHits[i];
                WorldObjectView candidate = hit.collider.GetComponentInParent<WorldObjectView>();
                if (candidate == null)
                {
                    if (!hit.collider.isTrigger) blocked = Mathf.Min(blocked, hit.distance);
                    continue;
                }
                if (candidate.Kind == WorldObjectKind.Player || hit.distance >= nearest) continue;
                nearest = hit.distance;
                view = candidate;
            }
            if (view == null || nearest > blocked) return null;
            _selectedTarget = view;
            PlaySfx(_sfxInteract);
            return view;
        }

        private static bool WouldCollideWithSolidProp(RegionRecord reg, Vector3 pos, float radius)
        {
            if (reg == null) return false;
            foreach (PropRecord prop in reg.Props)
            {
                if (!prop.IsSolid) continue;
                float hx = Mathf.Max(0.4f, prop.Scale.X * 0.5f) + radius;
                float hz = Mathf.Max(0.4f, prop.Scale.Z * 0.5f) + radius;
                if (Mathf.Abs(pos.x - prop.Position.X) < hx && Mathf.Abs(pos.z - prop.Position.Z) < hz)
                    return true;
            }
            return false;
        }

        private WorldObjectView FindNearestInteractable(float maxDistance)
        {
            if (_playerObject == null) return null;
            Vector3 p = _playerObject.transform.position;
            WorldObjectView best = null;
            float bestSq = maxDistance * maxDistance;
            foreach (WorldObjectView v in _spawnedViews.Values)
            {
                if (v == null || v.Kind == WorldObjectKind.Player) continue;
                float sq = (v.transform.position - p).sqrMagnitude;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    best = v;
                }
            }
            return best;
        }

        // ---------------- Flow & Actions ----------------

        public void StartNewWorldInterview()
        {
            if (_busy) return;
            _phase = GamePhase.Interview;
            _feedLines.Clear();
            _cachedFeedText = "";
            _cachedFeedContent.text = "";
            _interviewHistory.Clear();
            _activeNpcConversationId = "";

            var schema = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JArray("username", "style", "character_concept", "ai_name"),
                ["properties"] = new JObject
                {
                    ["username"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 140 },
                    ["style"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 140 },
                    ["character_concept"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 140 },
                    ["ai_name"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 140 }
                }
            };
            _interviewState = new InterviewState(schema);
            _ = RunInterviewOpeningOrTurnAsync(null);
        }

        public async Task CreateCampaignWorldAsync(
            string playerName,
            string worldTheme,
            string characterConcept,
            string companionName,
            uint? explicitSeed = null)
        {
            _phase = GamePhase.GeneratingWorld;
            _busy = true;
            _nearby.CancelAll(); // Background work belongs to the previous world.
            try
            {
                if (_companionBootstrapTask != null && !_companionBootstrapTask.IsCompleted)
                {
                    _busyMessage = "Finishing Model Orchestrator startup…";
                    await _companionBootstrapTask;
                }
                if (_worldArchitect == null) RebuildAgentServices(_owner?.Client);

                uint seed = explicitSeed ?? RandomSeed();
                string savesRoot = string.IsNullOrWhiteSpace(SaveRootOverride)
                    ? Path.Combine(Application.persistentDataPath, "RpgSaves")
                    : SaveRootOverride;
                string slotFolder = Path.Combine(savesRoot,
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));

                _repo = await _worldArchitect.BuildCampaignWorldAsync(
                    playerName, worldTheme, companionName, characterConcept, "adaptive adventure",
                    seed, slotFolder, msg => _busyMessage = msg, _appCts.Token);

                await EnterExplorationFromRepoAsync("Preparing your new world");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("CreateCampaignWorldAsync failed: " + ex);
                string errText = "[Error] Could not generate world: " + ex.Message;
                AppendFeed(errText);
                _companionStatus = errText;
                _phase = GamePhase.MainMenu;
            }
            finally
            {
                _busy = false;
                _busyMessage = "";
            }
        }

        public void SetFullscreen(bool fullscreen)
        {
            if (Screen.fullScreen == fullscreen) return;
            if (fullscreen)
            {
                Resolution res = Screen.currentResolution;
                int width = res.width > 0 ? res.width : Display.main.systemWidth;
                int height = res.height > 0 ? res.height : Display.main.systemHeight;
                Screen.SetResolution(width, height, FullScreenMode.FullScreenWindow);
            }
            else
            {
                Screen.SetResolution(1280, 720, FullScreenMode.Windowed);
            }
        }

        public void ExitGame()
        {
            if (_quitting) return;
            if (_repo != null && _phase == GamePhase.Exploring)
            {
                try { _repo.SaveToDisk(); }
                catch (Exception) { }
            }
            _quitting = true;
            _speechCts?.Cancel();
            StopVoiceCapture();
            if (_shutdownTask == null)
                _shutdownTask = ShutdownAndQuitAsync();
        }

        public void LoadSavedWorld(string folderPath)
        {
            if (IsBusy) return;
            _ = LoadSavedWorldAsync(folderPath);
        }

        public async Task LoadSavedWorldAsync(string folderPath)
        {
            _nearby.CancelAll(); // Background work belongs to the previous world.
            StartupTiming.Mark("load-save-requested");
            try
            {
                if (_companionBootstrapTask != null && !_companionBootstrapTask.IsCompleted)
                {
                    _phase = GamePhase.GeneratingWorld;
                    _busyMessage = "Finishing Model Orchestrator startup…";
                    StartupTiming.Mark("load-save-waiting-for-service");
                    await _companionBootstrapTask;
                }
                StartupTiming.Mark("load-save-service-ready");
                if (_worldArchitect == null) RebuildAgentServices(_owner?.Client);
                _repo = WorldRepository.LoadFromDisk(folderPath);
                if (await EnterExplorationFromRepoAsync("Loading saved world"))
                {
                    StartupTiming.Mark("save-shown");
                    AppendFeed($"[Loaded] Restored '{_repo.Campaign.WorldTheme}' at {_repo.CurrentRegion?.Name}.");
                }
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _phase = GamePhase.MainMenu;
                AppendFeed("[Error] Failed to load save: " + ex.Message);
                _companionStatus = "[Error] Failed to load save: " + ex.Message;
            }
        }

        /// <summary>Prepares the current region's meshes, then shows it. Back returns to the main menu.</summary>
        private async Task<bool> EnterExplorationFromRepoAsync(string title)
        {
            _activeTab = HudTab.None;
            _selectedTarget = null;
            _activeNpcConversationId = "";
            WorldRepository repo = _repo;
            RegionRecord current = repo.CurrentRegion;
            _renderedSceneVersion = -1;
            // Face where the save left off, with the camera behind the character.
            _playerYaw = ThirdPersonCamera.SanitizeYaw(repo.Player?.FacingYaw ?? 0f);
            _camera = new ThirdPersonCamera(_cameraTuning);
            _camera.SetYaw(_playerYaw);
            _jumpOffset = 0f;
            _jumpVelocity = 0f;
            if (!await PrepareAndShowCurrentRegionAsync(title + (current != null ? ": " + current.Name : "")))
            {
                if (_repo == repo) ReturnToMainMenu("[3D] World not shown: its 3D models are not ready. Load the save to try again.");
                return false;
            }

            RegionRecord reg = _repo.CurrentRegion;
            _narratorBanner = $"{reg?.Name} — {reg?.Summary}";
            if (!string.IsNullOrWhiteSpace(_repo.Campaign.Premise))
                AppendFeed($"[Campaign] {_repo.Campaign.Premise}");
            AppendFeed($"[{_repo.Campaign.CompanionName}] Welcome to {reg?.Name} ({_repo.Campaign.WorldTheme}). {reg?.Summary}");
            foreach (SituationRecord sit in _repo.DiscoveredSituations().Where(s => s.Status == SituationStatus.Active))
                AppendFeed($"[Situation] {sit.Title}: {sit.Description}");

            PlaySfx(_sfxTravel);
            if (_voiceEnabled) _ = SpeakTextAsync(_narratorBanner);
            return true;
        }

        private void ReturnToMainMenu(string message)
        {
            _nearby.CancelAll(); // No orphaned background jobs; stored results stay.
            _activeNpcConversationId = "";
            if (_repo != null)
            {
                try { _repo.SaveToDisk(); }
                catch (Exception error) { Debug.LogWarning("Save before menu failed: " + error.Message); }
            }
            if (_worldRoot != null) Destroy(_worldRoot);
            _worldRoot = null;
            _playerObject = null;
            _camera = new ThirdPersonCamera(_cameraTuning);
            _playerYaw = 0f;
            _jumpOffset = 0f;
            _jumpVelocity = 0f;
            _mouseLook = true;
            _spawnedViews.Clear();
            _renderedRegionId = "";
            _renderedSceneVersion = -1;
            _selectedTarget = null;
            _phase = GamePhase.MainMenu;
            _openSaveDropdownSlotId = "";
            RefreshSaveSlots();
            if (!string.IsNullOrEmpty(message))
            {
                AppendFeed(message);
                _companionStatus = message;
            }
        }

        /// <summary>Retry or Back on the loading screen after a failed generation.</summary>
        public void ChoosePreparation(PreparationChoice choice)
        {
            if (_prepFailure != null && choice != PreparationChoice.None) _prepChoice = choice;
        }

        /// <summary>
        /// Shows the loading screen until every appearance of <paramref name="regionId"/> is
        /// generated, stored and imported. On failure waits for Retry (prepare again) or Back
        /// (returns false; the caller decides where Back leads and sets the next phase).
        /// </summary>
        private async Task<bool> PrepareRegionAsync(string regionId, string title)
        {
            if (_repo == null || string.IsNullOrEmpty(regionId)) return false;
            // One preparation at a time: later requests wait for the running one.
            while (IsPreparingRegion)
            {
                try { await Awaitable.NextFrameAsync(_appCts.Token); }
                catch (OperationCanceledException) { return false; }
            }
            WorldRepository repo = _repo;
            var done = new TaskCompletionSource<bool>();
            _preparationTask = done.Task;
            try
            {
                _sceneAssets.BindWorld(repo);
                _prepTitle = title ?? "";
                while (true)
                {
                    RegionAppearancePlan plan = RegionAppearancePlan.Build(repo, regionId);
                    _prepFailure = null;
                    _prepChoice = PreparationChoice.None;
                    _prepStartedAt = Time.realtimeSinceStartupAsDouble;
                    if (_phase != GamePhase.PreparingRegion) _loadingScreenShows++;
                    _phase = GamePhase.PreparingRegion;
                    _prepShowsBackground = false;
                    int generatedBefore = _sceneAssets.ForegroundGenerationsStarted;
                    PreparationResult result;
                    try
                    {
                        result = await _sceneAssets.PrepareRegionAsync(plan, _appCts.Token);
                    }
                    catch (OperationCanceledException) when (_appCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        // Unexpected faults (disk, store) are shown like other environment problems.
                        Debug.LogWarning("Region preparation fault: " + error);
                        result = new PreparationResult { Failure = new PreparationFailure(null, error.GetType().Name + ": " + error.Message, 0) };
                    }
                    if (_repo != repo)
                    {
                        done.TrySetResult(false);
                        return false; // Another world was loaded meanwhile.
                    }
                    double seconds = Time.realtimeSinceStartupAsDouble - _prepStartedAt;
                    _lastPreparation = new PreparationReport(regionId, plan.EntityCount, plan.Unique.Count, result,
                        _sceneAssets.ForegroundGenerationsStarted - generatedBefore, seconds);
                    Debug.Log("SCENE_ASSETS_PREPARED region=" + regionId + " entities=" + plan.EntityCount + " unique=" +
                              plan.Unique.Count + " cached=" + result.Cached + " generated=" + result.Timings.Count +
                              " attempts=" + (_sceneAssets.ForegroundGenerationsStarted - generatedBefore) +
                              " ok=" + result.Ok + " seconds=" + seconds.ToString("F1") +
                              (result.Ok ? "" : " failure=\"" + result.Failure.Request?.DisplayName + ": " + result.Failure.Error + "\""));
                    if (result.Ok)
                    {
                        await WakeStorytellerAsync();
                        done.TrySetResult(_repo == repo);
                        return _repo == repo;
                    }
                    _prepFailure = result.Failure;
                    while (_prepChoice == PreparationChoice.None)
                        await Awaitable.NextFrameAsync(_appCts.Token);
                    if (_prepChoice == PreparationChoice.Back)
                    {
                        done.TrySetResult(false);
                        return false;
                    }
                }
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested)
            {
                done.TrySetResult(false);
                return false;
            }
            catch (Exception error)
            {
                Debug.LogWarning("Region preparation failed: " + error);
                done.TrySetResult(false);
                return false;
            }
            finally
            {
                _prepFailure = null;
                _prepChoice = PreparationChoice.None;
                done.TrySetResult(false);
            }
        }

        /// <summary>
        /// The waiting room ends with the language model loaded and warm: generating 3D models
        /// may have evicted it, and the first conversation after the loading screen must not wait
        /// for the reload. The first prompt after a load is slow while the expert weights in RAM
        /// are paged in (15 tok/s vs 120, exp. 0120), so the request reads about a thousand
        /// tokens of this region's own text. Keeps the loading screen until it is answered
        /// (first screen always, later ones only after a generation); failures are logged only.
        /// </summary>
        private async Task WakeStorytellerAsync()
        {
            OrchestratorClient client = _owner?.Client;
            int generations = _sceneAssets.GenerationsStarted;
            if (client == null || !_companionReady || generations == _generationsAtWake) return;
            // The first loading screen always waits: the startup load may still run.
            _prepWaking = true;
            _prepWakeStartedAt = Time.realtimeSinceStartupAsDouble;
            try
            {
                var messages = new JArray
                {
                    new JObject { ["role"] = "system", ["content"] = "You narrate a tabletop RPG. Read the notes, then answer {\"ready\": true}." },
                    new JObject { ["role"] = "user", ["content"] = WakeNotes() }
                };
                // A one-shot without the conversation session (not open yet on the first screen).
                var schema = new JObject
                {
                    ["type"] = "object", ["properties"] = new JObject { ["ready"] = new JObject { ["type"] = "boolean" } },
                    ["required"] = new JArray("ready"), ["additionalProperties"] = false
                };
                await client.StructuredJsonAsync(messages, schema, 16, 0f, WakeDeadlineMs, _appCts.Token,
                    reasoning: OrchestratorReasoning.Off);
                _generationsAtWake = generations; // Only once answered: a failure retries next screen.
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { throw; }
            catch (Exception error) { Debug.LogWarning("Storyteller warm-up failed: " + error.Message); }
            finally
            {
                _prepWaking = false;
                LastWakeSeconds = Time.realtimeSinceStartupAsDouble - _prepWakeStartedAt;
                Debug.Log("STORYTELLER_AWAKE seconds=" + LastWakeSeconds.ToString("F1"));
            }
        }

        /// <summary>About 4000 characters of the current region's text (varied, game-like words).</summary>
        private string WakeNotes()
        {
            var notes = new StringBuilder();
            WorldRepository repo = _repo;
            if (repo != null)
            {
                lock (repo.SyncRoot)
                {
                    RegionRecord reg = repo.CurrentRegion;
                    if (reg != null) notes.Append(reg.Name).Append(": ").Append(reg.Summary).AppendLine();
                    foreach (PropRecord prop in reg?.Props ?? new List<PropRecord>())
                        notes.Append(prop.Label).Append(": ").Append(prop.Description).Append(' ').Append(prop.InteractionHint).AppendLine();
                    foreach (CharacterRecord ch in repo.Characters.Values)
                        if (reg != null && ch.RegionId == reg.Id)
                            notes.Append(ch.Name).Append(", ").Append(ch.Role).Append(" (").Append(ch.Mood).Append(')').AppendLine();
                    foreach (RegionRecord other in repo.Regions.Values)
                    {
                        if (notes.Length > 4000) break;
                        notes.Append(other.Name).Append(": ").Append(other.Summary).AppendLine();
                    }
                }
            }
            if (notes.Length == 0) notes.Append("The adventure begins.");
            return notes.Length > 4000 ? notes.ToString(0, 4000) : notes.ToString();
        }

        /// <summary>
        /// Prepares and shows the current region. Entities added while preparing (director
        /// beats, conversations) are prepared in another pass instead of being dropped.
        /// </summary>
        private async Task<bool> PrepareAndShowCurrentRegionAsync(string title)
        {
            WorldRepository repo = _repo;
            for (int pass = 0; pass < 4; pass++)
            {
                RegionRecord current = repo?.CurrentRegion;
                if (current == null || !await PrepareRegionAsync(current.Id, title)) return false;
                if (_repo != repo) return false;
                StartupTiming.Mark("region-prepared", "region=" + current.Id);
                _phase = GamePhase.Exploring;
                if (Rebuild3DRegionScene())
                {
                    StartupTiming.Mark("region-shown", "region=" + current.Id);
                    return true;
                }
            }
            Debug.LogWarning("Region could not be built from its prepared 3D models after several passes.");
            return false;
        }

        /// <summary>
        /// The scene changed (director beat, God Mode spawn). Show it directly when every
        /// appearance is decoded. Otherwise, in the region already shown, things without a model
        /// yet stay hidden and are prepared in the background (the language model stays loaded
        /// during play; only the waiting room before an area may evict it); they appear once
        /// ready, at the latest behind the loading screen when the player comes back. A region not
        /// shown yet is prepared behind the loading screen (Back = main menu).
        /// </summary>
        private void RequestSceneRefresh()
        {
            if (_repo == null || IsPreparingRegion) return;
            RegionRecord reg = _repo.CurrentRegion;
            if (reg == null) return;
            RegionAppearancePlan plan = RegionAppearancePlan.Build(_repo, reg.Id);
            if (_sceneAssets.IsReady(plan) && Rebuild3DRegionScene(plan)) return;
            // Rebuilding re-plans the nearby preparation, which then starts with the hidden things.
            if (string.Equals(_renderedRegionId, reg.Id, StringComparison.OrdinalIgnoreCase) &&
                Rebuild3DRegionScene(plan, allowPending: true))
                return;
            _ = PrepareAndRefreshAsync(reg.Id);
        }

        /// <summary>Things in the shown region hidden until their model is prepared in the background.</summary>
        public int PendingAppearances { get; private set; }

        private async Task PrepareAndRefreshAsync(string regionId)
        {
            WorldRepository repo = _repo;
            RegionRecord reg = repo.Regions.TryGetValue(regionId, out RegionRecord r) ? r : null;
            try
            {
                if (!await PrepareAndShowCurrentRegionAsync("New things appeared in " + (reg?.Name ?? regionId)) && _repo == repo)
                    ReturnToMainMenu("[3D] Region not shown: new 3D models are not ready. Load the save to try again.");
            }
            catch (Exception error)
            {
                Debug.LogWarning("Scene refresh failed: " + error);
                if (_repo == repo) ReturnToMainMenu("[3D] Region not shown: " + error.Message);
            }
        }

        public async Task SubmitInterviewOrChatAsync(string rawText)
        {
            string text = (rawText ?? "").Trim();
            if (string.IsNullOrEmpty(text) || _busy) return;

            if (_phase == GamePhase.Interview)
            {
                await RunInterviewOpeningOrTurnAsync(text);
                return;
            }

            if (_phase != GamePhase.Exploring || _repo == null) return;

            if (!string.IsNullOrEmpty(_activeNpcConversationId))
            {
                await TalkToNpcInternalAsync(_activeNpcConversationId, text);
            }
            else
            {
                await PerformFreeformActionInternalAsync(text);
            }
        }

        public async Task PerformFreeformIntentForTestAsync(string rawText)
        {
            _activeNpcConversationId = "";
            await PerformFreeformActionInternalAsync((rawText ?? "").Trim());
        }

        public async Task SubmitGodCommandAsync(string commandText)
        {
            string cmd = (commandText ?? "").Trim();
            if (string.IsNullOrEmpty(cmd) || _busy || _repo == null) return;
            _busy = true;
            _busyMessage = "God Mode Architect is reshaping the world…";
            AppendFeed($"[You -> GOD MODE] {cmd}");
            BeginInteractive();
            try
            {
                if (_godService == null) RebuildAgentServices(_owner?.Client);
                (string reply, List<string> mutations) = await _godService.ExecuteGodCommandAsync(_repo, cmd, null, _appCts.Token);
                foreach (string m in mutations) AppendFeed(m);
                if (!string.IsNullOrEmpty(reply) && !mutations.Contains(reply))
                    AppendFeed("[GOD Architect] " + reply);
                _narratorBanner = reply;
                RequestSceneRefresh();
                PlaySfx(_sfxSuccess);
            }
            finally
            {
                EndInteractive();
                _busy = false;
                _busyMessage = "";
            }
        }

        private async Task RunInterviewOpeningOrTurnAsync(string playerMessage)
        {
            _busy = true;
            _interviewWaitingInput = false;
            _busyMessage = "Narrator is preparing the campaign interview…";
            try
            {
                if (_companionBootstrapTask != null && !_companionBootstrapTask.IsCompleted)
                    await _companionBootstrapTask;

                if (playerMessage != null)
                {
                    AppendFeed("[You] " + playerMessage);
                    _interviewHistory.Add(InterviewState.Message("user", playerMessage));
                    while (_interviewHistory.Count > 16) _interviewHistory.RemoveAt(0);
                    ApplyDirectInterviewFallbackHeuristic(playerMessage);
                }

                string assistantReply;
                if (_companionReady && _owner != null)
                {
                    var prompts = new JObject
                    {
                        ["system"] = "You are EchoCradle's adaptive tabletop RPG Narrator conducting a brief setup interview. First call config_set for any preference the player provided, then speak briefly (1-3 sentences). Fields: username (player's name), style (any world setting/genre blend, e.g. sci-fi-medieval, solarpunk noir, mythic bronze age), character_concept (who the player is in this world), ai_name (your narrator name). Record direct answers immediately without asking redundant confirmations. When nothing is missing, welcome them into their new world.",
                        ["opening"] = "Greet the player warmly and ask what kind of world setting they want to create and what their name is.",
                        ["state"] = "Private state: recorded={recorded}; missing={missing}. Call config_set for supplied values first. Next missing question: {question}.",
                        ["interrupted"] = "Player interrupted; respond to their latest input.",
                        ["stalled"] = "Record any supplied value with config_set now or ask one concise question.",
                        ["closingQuestion"] = "Give a short one-sentence sendoff into the world.",
                        ["questions"] = new JObject
                        {
                            ["username"] = "What is your name?",
                            ["style"] = "What world theme or genre mix shall we build?",
                            ["character_concept"] = "Who is your character in this world?",
                            ["ai_name"] = "What name will you give me, your narrator?"
                        }
                    };

                    _interviewState.AcceptTools(true);
                    try
                    {
                        await _owner.Client.ResetSessionAsync(_interviewState.ToolDeclarations(), _interviewState.SessionHandler(), _appCts.Token);
                        JArray msgs = _interviewState.Messages(_interviewHistory, prompts, false, false);
                        OrchestratorJob job = await _owner.Client.TextAsync(msgs, 220, 0.6f, GameplayAgentService.LlmDeadlineMs, null, _appCts.Token,
                            conversationId: GameplayAgentService.ConversationKey("interview", null));
                        assistantReply = WorldRepository.SanitizeAssistantProse(job.Text);
                    }
                    finally
                    {
                        _interviewState.AcceptTools(false);
                    }
                }
                else
                {
                    JArray missing = _interviewState.Missing();
                    assistantReply = missing.Count == 0
                        ? "Everything is set! Forging your world now."
                        : "Tell me your name, world theme (e.g., sci-fi-medieval), character concept, and narrator name (missing: " + string.Join(", ", missing) + ").";
                }

                if (!string.IsNullOrEmpty(assistantReply))
                {
                    _narratorBanner = assistantReply;
                    AppendFeed("[Narrator] " + assistantReply);
                    _interviewHistory.Add(InterviewState.Message("assistant", assistantReply));
                    while (_interviewHistory.Count > 16) _interviewHistory.RemoveAt(0);
                    if (_voiceEnabled) _ = SpeakTextAsync(assistantReply);
                }

                if (_interviewState.IsComplete)
                {
                    JObject snap = _interviewState.Snapshot();
                    _busy = false;
                    await CreateCampaignWorldAsync(
                        (string)snap["username"],
                        (string)snap["style"],
                        (string)snap["character_concept"],
                        (string)snap["ai_name"]);
                    return;
                }

                _interviewWaitingInput = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("RunInterviewOpeningOrTurnAsync fallback: " + ex);
                if (_interviewHistory.Count == 0)
                {
                    string fallbackGreeting = "Welcome to EchoCradle! Tell me your name, any world theme (e.g., sci-fi-medieval), your character concept, and what to call me.";
                    _narratorBanner = fallbackGreeting;
                    AppendFeed("[Narrator] " + fallbackGreeting);
                }
                else
                {
                    AppendFeed("[Interview Fallback] " + ex.Message);
                }
                if (_interviewState.IsComplete)
                {
                    JObject snap = _interviewState.Snapshot();
                    _busy = false;
                    await CreateCampaignWorldAsync(
                        (string)snap["username"],
                        (string)snap["style"],
                        (string)snap["character_concept"],
                        (string)snap["ai_name"]);
                    return;
                }
                _interviewWaitingInput = true;
            }
            finally
            {
                _busy = false;
                _busyMessage = "";
            }
        }

        private void ApplyDirectInterviewFallbackHeuristic(string text)
        {
            // Only used when offline or if user supplies structured key:value pairs
            if (_companionReady && !text.Contains(":")) return;
            _interviewState.AcceptTools(true);
            try
            {
                foreach (string part in text.Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int idx = part.IndexOf(':');
                    if (idx <= 0) continue;
                    string k = part.Substring(0, idx).Trim().ToLowerInvariant();
                    string v = part.Substring(idx + 1).Trim();
                    if (k.Contains("name") && !k.Contains("ai") && !k.Contains("narrator")) _interviewState.RecordPreference("username", v);
                    else if (k.Contains("style") || k.Contains("theme") || k.Contains("world")) _interviewState.RecordPreference("style", v);
                    else if (k.Contains("concept") || k.Contains("role") || k.Contains("character")) _interviewState.RecordPreference("character_concept", v);
                    else if (k.Contains("ai") || k.Contains("narrator") || k.Contains("companion")) _interviewState.RecordPreference("ai_name", v);
                }
            }
            finally
            {
                _interviewState.AcceptTools(false);
            }
        }

        public void TriggerPrimaryInteraction(WorldObjectView target)
        {
            if (target == null || IsBusy || _repo == null || _phase != GamePhase.Exploring) return;
            switch (target.Kind)
            {
                case WorldObjectKind.Item:
                {
                    SimulationResult res = RpgSimulation.PickupItem(_repo, _repo.Campaign.PlayerEntityId, target.EntityId);
                    AppendFeed(res.Message);
                    _narratorBanner = res.Message;
                    PlaySfx(res.Ok ? _sfxSuccess : _sfxInteract);
                    _repo.SaveToDisk();
                    _ = TriggerDirectorCheckAsync();
                    break;
                }
                case WorldObjectKind.Prop:
                {
                    SimulationResult res = RpgSimulation.PerformPropTask(_repo, _repo.Campaign.PlayerEntityId, target.EntityId);
                    AppendFeed(res.Message);
                    _narratorBanner = res.Message;
                    PlaySfx(res.Check?.Band == CheckOutcomeBand.Miss ? _sfxCombat : _sfxSuccess);
                    _repo.SaveToDisk();
                    _ = TriggerDirectorCheckAsync();
                    break;
                }
                case WorldObjectKind.Npc:
                {
                    _activeNpcConversationId = target.EntityId;
                    _ = TalkToNpcInternalAsync(target.EntityId, "Greetings! Tell me what is happening here and how I can get involved.");
                    break;
                }
                case WorldObjectKind.Monster:
                {
                    SimulationResult res = RpgSimulation.ResolveAttack(_repo, _repo.Campaign.PlayerEntityId, target.EntityId);
                    AppendFeed(res.Message);
                    _narratorBanner = res.Message;
                    PlaySfx(_sfxCombat);
                    _repo.SaveToDisk();
                    _ = TriggerDirectorCheckAsync();
                    break;
                }
                case WorldObjectKind.Exit:
                {
                    _travelTask = TraverseExitAsync(target.EntityId);
                    break;
                }
            }
        }

        private async Task TalkToNpcInternalAsync(string npcId, string message)
        {
            _busy = true;
            _busyMessage = "Character is thinking…";
            AppendFeed("[You] " + message);
            BeginInteractive();
            var replyClock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                (string reply, List<string> effects) = await _agentService.ConverseWithNpcAsync(_repo, npcId, message, null, _appCts.Token);
                LastNpcReplySeconds = replyClock.Elapsed.TotalSeconds;
                Debug.Log("NPC_REPLY seconds=" + LastNpcReplySeconds.ToString("F1") + " background=" + _nearby.RunningKind);
                CharacterRecord npc = _repo.Characters.TryGetValue(npcId, out CharacterRecord c) ? c : null;
                string speaker = npc != null ? npc.Name : npcId;
                foreach (string ef in effects) AppendFeed("  -> " + ef);
                AppendFeed($"[{speaker}] {reply}");
                _narratorBanner = $"{speaker}: {reply}";
                if (_voiceEnabled) _ = SpeakTextAsync(reply);
                await TriggerDirectorCheckAsync();
            }
            finally
            {
                EndInteractive();
                _busy = false;
                _busyMessage = "";
            }
        }

        /// <summary>Automated play-tests: one NPC conversation turn through the normal path.</summary>
        public Task TalkToNpcForTestAsync(string npcId, string message)
        {
            _activeNpcConversationId = npcId;
            return TalkToNpcInternalAsync(npcId, message);
        }

        /// <summary>"End Talk": the conversation is over (also used by automated play-tests).</summary>
        public void EndConversation() => _activeNpcConversationId = "";

        /// <summary>Automated play-tests: write the region behind a frontier exit without travelling there.</summary>
        public Task<RegionRecord> AuthorFrontierForTestAsync(RegionExit exit) =>
            _worldArchitect.GenerateFrontierRegionAsync(_repo, exit, token: _appCts.Token, aheadOfTime: true);

        /// <summary>Automated play-tests: travel through an exit through the normal path.</summary>
        public Task TravelThroughExitForTestAsync(string exitId)
        {
            _travelTask = TraverseExitAsync(exitId);
            return _travelTask;
        }

        private async Task PerformFreeformActionInternalAsync(string intent)
        {
            _busy = true;
            _busyMessage = "Resolving action and consequences…";
            AppendFeed("[Action] " + intent);
            BeginInteractive();
            try
            {
                (string narration, List<string> effects) = await _agentService.ResolveFreeformPlayerIntentAsync(_repo, intent, null, _appCts.Token);
                foreach (string ef in effects) AppendFeed("  -> " + ef);
                AppendFeed($"[{_repo.Campaign.CompanionName}] {narration}");
                _narratorBanner = narration;
                PlaySfx(_sfxInteract);
                if (_voiceEnabled) _ = SpeakTextAsync(narration);
                await TriggerDirectorCheckAsync();
            }
            finally
            {
                EndInteractive();
                _busy = false;
                _busyMessage = "";
            }
        }

        /// <summary>
        /// Travel. Work prepared in the background is used: a frontier region authored ahead of
        /// time is simply entered; a region whose models are stored and decoded is shown without a
        /// loading screen. Background work still running for the destination is taken over (raised
        /// to blocking priority) and its remaining progress shown on the loading screen; nothing is
        /// generated twice. Otherwise the destination is authored/prepared as before.
        /// </summary>
        private async Task TraverseExitAsync(string exitId)
        {
            RegionRecord reg = _repo.CurrentRegion;
            RegionExit exit = reg?.Exits.FirstOrDefault(e => string.Equals(e.ExitId, exitId, StringComparison.OrdinalIgnoreCase));
            if (exit == null) return;

            if (exit.IsLocked)
            {
                string lockMsg = $"'{exit.Label}' is locked! Use a matching item/key, negotiate, or open God Mode (F4) to unlock it.";
                AppendFeed(lockMsg);
                _narratorBanner = lockMsg;
                return;
            }

            _busy = true;
            var report = new TravelReport { ExitId = exit.ExitId };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int generationsBefore = _sceneAssets.GenerationsStarted;
            int loadingBefore = _loadingScreenShows;
            string destinationId = null;
            WorldRepository repo = _repo;
            try
            {
                report.Frontier = string.IsNullOrEmpty(exit.TargetRegionId) || !_repo.Regions.ContainsKey(exit.TargetRegionId);
                if (report.Frontier)
                {
                    // Authoring that already runs in the background is awaited, never repeated.
                    Task<string> ahead = _nearby.ClaimFrontier(exit.ExitId);
                    if (ahead != null)
                    {
                        report.FrontierAuthoredAhead = true;
                        _busyMessage = $"Narrator is finishing the area beyond '{exit.Label}'…";
                        try { await ahead; }
                        catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { throw; }
                        catch (Exception error) { Debug.LogWarning("Background frontier authoring failed: " + error.Message); }
                        if (_repo != repo) return;
                    }
                    if (string.IsNullOrEmpty(exit.TargetRegionId) || !_repo.Regions.ContainsKey(exit.TargetRegionId))
                    {
                        _busyMessage = $"Narrator is generating frontier area '{exit.Label}'…";
                        await _worldArchitect.GenerateFrontierRegionAsync(_repo, exit, m => _busyMessage = m, _appCts.Token);
                        _repo.SaveToDisk();
                    }
                }
                else
                {
                    report.FrontierAuthoredAhead = _repo.Regions.TryGetValue(exit.TargetRegionId, out RegionRecord target) && target.Unvisited;
                }

                RegionRecord destination = _repo.Regions[exit.TargetRegionId];
                destinationId = destination.Id;
                report.DestinationId = destination.Id;
                string title = "Travelling to " + destination.Name;

                // Background preparation of exactly this area still running: take it over.
                Task<PreparationResult> background = _nearby.ClaimAssets(destination.Id);
                if (background != null && !background.IsCompleted)
                {
                    report.AdoptedBackgroundAssets = true;
                    double waitStarted = Time.realtimeSinceStartupAsDouble;
                    _prepTitle = title;
                    _prepFailure = null;
                    _prepShowsBackground = true;
                    _prepStartedAt = waitStarted;
                    _loadingScreenShows++;
                    _phase = GamePhase.PreparingRegion;
                    try { await background; }
                    catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { throw; }
                    catch (Exception error) { Debug.LogWarning("Adopted background preparation ended: " + error.Message); }
                    finally { _prepShowsBackground = false; }
                    report.WaitedForBackgroundSeconds = Time.realtimeSinceStartupAsDouble - waitStarted;
                    if (_repo != repo) return;
                }

                // Every mesh of the destination is ready before travelling; Back stays here.
                bool ready = _sceneAssets.IsReady(RegionAppearancePlan.Build(_repo, destination.Id)) ||
                             await PrepareRegionAsync(destination.Id, title);
                if (ready && report.AdoptedBackgroundAssets)
                {
                    _phase = GamePhase.PreparingRegion;
                    await WakeStorytellerAsync();
                    if (_repo != repo) return;
                }
                _phase = GamePhase.Exploring;
                if (!ready)
                {
                    const string stayed = "[3D] Travel cancelled: the destination's 3D models are not ready.";
                    AppendFeed(stayed);
                    _narratorBanner = stayed;
                    report.Error = "not ready";
                    _nearby.ReleaseHandOff(exit.ExitId, destination.Id);
                    ScheduleNearbyPreparation();
                    return;
                }

                SimulationResult tr = RpgSimulation.TravelToRegion(_repo, exit.TargetRegionId);
                _selectedTarget = null;
                _activeNpcConversationId = "";
                if (!Rebuild3DRegionScene() &&
                    !await PrepareAndShowCurrentRegionAsync("Travelling to " + destination.Name))
                {
                    ReturnToMainMenu("[3D] Region not shown: its 3D models are not ready. Load the save to try again.");
                    report.Error = "not shown";
                    return;
                }
                RegionRecord arrived = _repo.CurrentRegion;
                _narratorBanner = $"{arrived?.Name} — {arrived?.Summary}";
                AppendFeed($"[Travel] {tr.Message} {arrived?.Summary}");
                PlaySfx(_sfxTravel);
                _repo.SaveToDisk();
                report.Ok = true;
                if (_voiceEnabled) _ = SpeakTextAsync(_narratorBanner);
            }
            catch (Exception ex)
            {
                if (_phase == GamePhase.PreparingRegion && _repo == repo) _phase = GamePhase.Exploring;
                string errMsg = "[World Generation] Could not generate new area: " + ex.Message;
                AppendFeed(errMsg);
                _narratorBanner = errMsg;
                report.Error = ex.GetType().Name + ": " + ex.Message;
                if (_repo == repo)
                {
                    _nearby.ReleaseHandOff(exit.ExitId, destinationId);
                    ScheduleNearbyPreparation();
                }
            }
            finally
            {
                _busy = false;
                _busyMessage = "";
                report.Seconds = clock.Elapsed.TotalSeconds;
                report.GenerationCalls = _sceneAssets.GenerationsStarted - generationsBefore;
                report.LoadingScreenShown = _loadingScreenShows != loadingBefore;
                _lastTravel = report;
                Debug.Log("TRAVEL exit=" + report.ExitId + " destination=" + report.DestinationId + " ok=" + report.Ok +
                          " frontier=" + report.Frontier + " authoredAhead=" + report.FrontierAuthoredAhead +
                          " adopted=" + report.AdoptedBackgroundAssets + " loadingScreen=" + report.LoadingScreenShown +
                          " generationCalls=" + report.GenerationCalls + " seconds=" + report.Seconds.ToString("F2") +
                          (report.Error.Length > 0 ? " error=\"" + report.Error + "\"" : ""));
            }
        }

        private async Task TriggerDirectorCheckAsync()
        {
            if (_agentService == null || _repo == null) return;
            string beat = await _agentService.RunDirectorBeatIfDueAsync(_repo, _appCts.Token);
            if (!string.IsNullOrEmpty(beat))
            {
                AppendFeed($"[World Consequence] {beat}");
                _narratorBanner = beat;
            }
        }

        // ---------------- Background preparation of nearby areas ----------------

        /// <summary>A region was (re)built: (re)plan background preparation of the areas behind its exits.</summary>
        private void OnRegionShown()
        {
            _playerMotion = _playerObject != null ? _playerObject.GetComponentInChildren<CharacterMotion>() : null;
            ScheduleNearbyPreparation();
        }

        /// <summary>Automated play-tests: no background preparation (short, deterministic runs).</summary>
        public void SuspendNearbyPreparationForTest()
        {
            _nearbySuspended = true;
            _nearby.CancelAll();
        }

        private bool _nearbySuspended;

        private void ScheduleNearbyPreparation()
        {
            if (_repo == null || _phase != GamePhase.Exploring || _nearbySuspended) return;
            RegionRecord reg = _repo.CurrentRegion;
            if (reg == null) return;
            List<NearbyTarget> targets = NearbyAreaPlanner.Plan(_repo, _repo.Player?.Position);
            // Things added during play come first: the player is here.
            if (PendingAppearances > 0) targets.Insert(0, new NearbyTarget("", reg.Id));
            _nearby.SetTargets(reg.Id, targets);
            _nearbyStatusAt = 0f; // refresh the HUD line now
        }

        /// <summary>The current plan plus the plans of every existing region behind an exit.</summary>
        private RegionAppearancePlan[] AdjacentPlans(RegionRecord reg, RegionAppearancePlan current)
        {
            var plans = new List<RegionAppearancePlan> { current };
            foreach (RegionExit exit in reg.Exits)
            {
                if (string.IsNullOrEmpty(exit.TargetRegionId) || !_repo.Regions.ContainsKey(exit.TargetRegionId) ||
                    string.Equals(exit.TargetRegionId, reg.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                plans.Add(RegionAppearancePlan.Build(_repo, exit.TargetRegionId));
            }
            return plans.ToArray();
        }

        /// <summary>Unobtrusive, honest HUD line, recomputed about once per second.</summary>
        private void UpdateNearbyStatus()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nearbyStatusAt) return;
            _nearbyStatusAt = now + 1f;
            RegionRecord reg = _repo.CurrentRegion;
            if (reg == null || !string.Equals(_nearby.SourceRegionId, reg.Id, StringComparison.OrdinalIgnoreCase))
            {
                _nearbyStatus = "";
                return;
            }
            var keys = new HashSet<string>(StringComparer.Ordinal);
            int frontiers = 0;
            foreach (NearbyTarget target in NearbyAreaPlanner.Plan(_repo, _repo.Player?.Position))
            {
                if (target.IsFrontier)
                {
                    frontiers++;
                    continue;
                }
                foreach (AppearanceRequest request in RegionAppearancePlan.Build(_repo, target.RegionId).Unique) keys.Add(request.Key);
            }
            int stored = _sceneAssets.CountStored(keys);
            string models = keys.Count > 0 ? $"{stored}/{keys.Count} models" : "";
            switch (_nearby.RunningKind)
            {
                case NearbyAreaPreparation.WorkKind.Author:
                {
                    _nearbyStatus = "Preparing nearby areas: writing the next area…";
                    _nearbyReadySince = -1f;
                    return;
                }
                case NearbyAreaPreparation.WorkKind.Assets:
                    _nearbyStatus = "Preparing nearby areas: " + models;
                    _nearbyReadySince = -1f;
                    return;
            }
            bool allStored = frontiers == 0 && stored == keys.Count;
            if (!allStored && _nearby.LastError.Length > 0)
            {
                string error = _nearby.LastError.Length > 60 ? _nearby.LastError.Substring(0, 57) + "…" : _nearby.LastError;
                _nearbyStatus = "Nearby areas not prepared (" + error + ")";
                return;
            }
            if (_nearby.QueuedCount > 0 || !allStored)
            {
                // Queued, or waiting to start (the world director never starts while the player talks).
                _nearbyStatus = InConversation || _busy ? "Preparing nearby areas: paused while you talk" : "Preparing nearby areas…";
                _nearbyReadySince = -1f;
                return;
            }
            if (keys.Count == 0 && frontiers == 0)
            {
                _nearbyStatus = "";
                return;
            }
            if (_nearbyReadySince < 0f) _nearbyReadySince = now;
            _nearbyStatus = now - _nearbyReadySince < 10f ? "Nearby areas ready" + (models.Length > 0 ? " (" + models + ")" : "") : "";
        }

        /// <summary>The player waits for an interactive reply (chat, narrator, God Mode).</summary>
        private void BeginInteractive()
        {
            if (_interactiveCalls++ == 0) _interactiveStartedAt = Time.realtimeSinceStartup;
            _lastInteractiveAt = Time.realtimeSinceStartup;
        }

        private void EndInteractive()
        {
            _interactiveCalls = Math.Max(0, _interactiveCalls - 1);
            _lastInteractiveAt = Time.realtimeSinceStartup;
        }

        /// <summary>Background authoring may start: no conversation, no interactive call in flight.</summary>
        private bool MayStartBackgroundAuthoring => _phase == GamePhase.Exploring && !_busy && !InConversation;

        /// <summary>The game side of <see cref="NearbyAreaPreparation"/> (main thread).</summary>
        private sealed class NearbyHost : INearbyAreaHost
        {
            private readonly EchoCradleGameController _game;

            public NearbyHost(EchoCradleGameController game)
            {
                _game = game;
            }

            public bool MayStartAuthoring => _game != null && _game.MayStartBackgroundAuthoring;

            public string ResolveExit(string sourceRegionId, string exitId)
            {
                WorldRepository repo = _game._repo;
                if (repo == null) return "";
                lock (repo.SyncRoot)
                {
                    if (!repo.Regions.TryGetValue(sourceRegionId ?? "", out RegionRecord source)) return "";
                    RegionExit exit = source.Exits.FirstOrDefault(e => string.Equals(e.ExitId, exitId, StringComparison.OrdinalIgnoreCase));
                    if (exit == null || exit.IsLocked) return ""; // gone or locked meanwhile: nothing to do
                    return !string.IsNullOrEmpty(exit.TargetRegionId) && repo.Regions.ContainsKey(exit.TargetRegionId)
                        ? exit.TargetRegionId : null;
                }
            }

            public async Task<string> AuthorFrontierAsync(string sourceRegionId, string exitId, CancellationToken token)
            {
                WorldRepository repo = _game._repo;
                RegionRecord source;
                RegionExit exit;
                lock (repo.SyncRoot)
                {
                    source = repo.Regions[sourceRegionId];
                    exit = source.Exits.First(e => string.Equals(e.ExitId, exitId, StringComparison.OrdinalIgnoreCase));
                }
                var clock = System.Diagnostics.Stopwatch.StartNew();
                RegionRecord created = await _game._worldArchitect.GenerateFrontierRegionAsync(repo, exit, null, token,
                    OrchestratorPriority.Background, aheadOfTime: true, sourceRegion: source);
                Debug.Log("NEARBY_AUTHORED region=" + created.Id + " name=\"" + created.Name + "\" from=" + sourceRegionId +
                          " exit=" + exitId + " seconds=" + clock.Elapsed.TotalSeconds.ToString("F1"));
                return created.Id;
            }

            public bool AssetsReady(string regionId)
            {
                WorldRepository repo = _game._repo;
                return repo != null && _game._sceneAssets.IsReady(RegionAppearancePlan.Build(repo, regionId));
            }

            public async Task<PreparationResult> PrepareAssetsAsync(string regionId, CancellationToken token)
            {
                // A cancelled earlier background preparation may still be cleaning up (batch cancel).
                while (_game._sceneAssets.IsPreparingBackground) await Awaitable.NextFrameAsync(token);
                WorldRepository repo = _game._repo;
                RegionAppearancePlan plan = RegionAppearancePlan.Build(repo, regionId);
                PreparationResult result = await _game._sceneAssets.PrepareRegionAsync(plan, token, background: true);
                // Hidden things of the shown region are ready: show them.
                if (result != null && result.Ok && _game._repo == repo && _game.PendingAppearances > 0 &&
                    string.Equals(repo.CurrentRegion?.Id, regionId, StringComparison.OrdinalIgnoreCase))
                    _game.RequestSceneRefresh();
                return result;
            }

            public Task PromoteAssetsAsync(CancellationToken token) => _game._sceneAssets.PromoteBackgroundAsync(token);

            public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token);
        }

        // ---------------- TTS & STT Voice Support ----------------

        private async Task SpeakTextAsync(string text)
        {
            if (!_voiceEnabled || !_companionReady || _owner == null || string.IsNullOrWhiteSpace(text))
                return;

            _speechCts?.Cancel();
            _speechCts?.Dispose();
            _speechCts = CancellationTokenSource.CreateLinkedTokenSource(_appCts.Token);
            CancellationToken token = _speechCts.Token;

            try
            {
                var splitter = new SpeechChunks(220, 1200);
                splitter.Add(text);
                splitter.Flush();
                while (splitter.TryTake(out string sentence))
                {
                    token.ThrowIfCancellationRequested();
                    if (sentence.Length > 295) sentence = sentence.Substring(0, 295);
                    PcmAudio pcm = await _owner.Client.SynthesizeAsync(sentence, token);
                    token.ThrowIfCancellationRequested();
                    if (pcm.Samples.Length < 4) continue;

                    var floats = new float[pcm.Samples.Length / 2];
                    for (int i = 0; i < floats.Length; i++)
                        floats[i] = (short)(pcm.Samples[i * 2] | (pcm.Samples[i * 2 + 1] << 8)) / 32768f;

                    ReleaseVoiceClip();
                    _playingVoiceClip = AudioClip.Create("NarratorTTS", floats.Length, 1, pcm.SampleRate, false);
                    _playingVoiceClip.SetData(floats, 0);
                    _voiceSource.clip = _playingVoiceClip;
                    _voiceSource.Play();
                    while (_voiceSource.isPlaying)
                        await Awaitable.NextFrameAsync(token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                // Voice synthesis failure never blocks text gameplay
            }
        }

        private void OnMicSpeechStarted()
        {
            _speechCts?.Cancel();
            if (_voiceSource != null) _voiceSource.Stop();
        }

        private void OnMicUtterance(byte[] pcm)
        {
            if (_utteranceQueue.Count < 3) _utteranceQueue.Enqueue(pcm);
        }

        private async Task StartVoiceCaptureAsync()
        {
            if (_microphone != null || !_companionReady || _owner == null) return;
            try
            {
                SileroDetector vad = await Task.Run(() => new SileroDetector((JObject)_baseConfig["vad"]), _appCts.Token);
                _microphone = new MicrophoneCapture((JObject)_baseConfig["microphone"], vad);
                _microphone.SpeechStarted += OnMicSpeechStarted;
                _microphone.Utterance += OnMicUtterance;
                _pushToTalkRecording = true;
                AppendFeed("[Voice] Microphone listening active — speak naturally (or click Stop Mic).");
            }
            catch (Exception ex)
            {
                _pushToTalkRecording = false;
                AppendFeed("[Voice] Microphone unavailable (" + ex.Message + "); text input remains ready.");
            }
        }

        private void StopVoiceCapture()
        {
            _pushToTalkRecording = false;
            if (_microphone == null) return;
            _microphone.SpeechStarted -= OnMicSpeechStarted;
            _microphone.Utterance -= OnMicUtterance;
            _microphone.Dispose();
            _microphone = null;
        }

        private async Task HandleCapturedSpeechAsync(byte[] pcm)
        {
            if (_owner == null || !_companionReady || pcm == null || pcm.Length == 0) return;
            _busy = true;
            _busyMessage = "Transcribing speech (STT)…";
            try
            {
                string transcript = await _owner.Client.TranscribeAsync(pcm, _appCts.Token);
                if (!string.IsNullOrWhiteSpace(transcript))
                {
                    _chatInput = transcript.Trim();
                    _busy = false;
                    if (_activeTab == HudTab.GodMode)
                        await SubmitGodCommandAsync(_chatInput);
                    else
                        await SubmitInterviewOrChatAsync(_chatInput);
                    _chatInput = "";
                }
            }
            catch (Exception ex)
            {
                AppendFeed("[STT] Could not transcribe utterance: " + ex.GetType().Name);
            }
            finally
            {
                _busy = false;
                _busyMessage = "";
            }
        }

        // ---------------- 3D World Scene Builder ----------------

        private static readonly Quaternion FaceCamera = Quaternion.Euler(0f, 180f, 0f);
        private static readonly Quaternion LyingDown = Quaternion.Euler(0f, 180f, 0f) * Quaternion.Euler(-90f, 0f, 0f);

        private bool Rebuild3DRegionScene()
        {
            RegionRecord reg = _repo?.CurrentRegion;
            return reg != null && Rebuild3DRegionScene(RegionAppearancePlan.Build(_repo, reg.Id));
        }

        /// <summary>
        /// Builds the region from generated meshes only. Every entity needs a decoded
        /// appearance (checked by the caller via SceneAssetLibrary.IsReady); if one is
        /// missing the partial scene is discarded and false is returned. Never a box.
        /// </summary>
        private bool Rebuild3DRegionScene(RegionAppearancePlan plan, bool allowPending = false)
        {
            try
            {
                bool built;
                lock (_repo.SyncRoot) built = BuildRegionScene(plan, allowPending);
                if (built) OnRegionShown();
                return built;
            }
            catch (Exception error)
            {
                Debug.LogWarning("Region scene build failed: " + error);
                return false;
            }
        }

        /// <summary><paramref name="allowPending"/>: leave out things without a model (never a box).</summary>
        private bool BuildRegionScene(RegionAppearancePlan plan, bool allowPending)
        {
            if (_repo == null || plan == null) return false;
            RegionRecord reg = _repo.CurrentRegion;
            if (reg == null || !string.Equals(reg.Id, plan.RegionId, StringComparison.OrdinalIgnoreCase)) return false;

            if (_worldRoot != null)
            {
                // Preserve live player position if staying in same region
                if (string.Equals(_renderedRegionId, reg.Id, StringComparison.OrdinalIgnoreCase) && _playerObject != null && _repo.Player != null)
                {
                    Vector3 p = _playerObject.transform.position;
                    _repo.Player.Position = new Vec3Data(p.x, p.y, p.z);
                }
            }

            var root = new GameObject("Region:" + reg.Id);
            bool published = false;
            try
            {
                var views = new Dictionary<string, WorldObjectView>(StringComparer.OrdinalIgnoreCase);
                GameObject player = null;
                string missing = null;
                int pending = 0;

                // Ground floor grid (clean checkerboard grid so object labels stand out sharply)
                Color groundCol = new Color(reg.GroundColor.R, reg.GroundColor.G, reg.GroundColor.B, 1f);
                GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
                floor.name = "GroundFloor:" + reg.Name;
                floor.transform.SetParent(root.transform, false);
                floor.transform.position = new Vector3(0f, -0.2f, 0f);
                floor.transform.localScale = new Vector3(reg.Width, 0.4f, reg.Depth);
                floor.GetComponent<Renderer>().sharedMaterial = WorldSceneFactory.CreateFloorGridMaterial(groundCol, root.transform);

                // Low perimeter rails so boundaries are visually clear
                CreatePerimeterWall(root.transform, reg.Width, reg.Depth, groundCol * 0.7f);

                GameObject Spawn(string id, WorldObjectKind kind, string label, string subtitle, Vec3Data position,
                    Vector3 footprint, Quaternion rotation, bool solid, AppearanceKind? fitAs = null)
                {
                    GameObject go = WorldSceneFactory.CreateEntity(root.transform, id, kind, label, subtitle,
                        ToVector3(position), new Bounds(Vector3.up * 0.5f, Vector3.one), solid);
                    if (!_sceneAssets.TrySpawn(plan, id, go.transform, footprint, rotation, fitAs, out Bounds fitted))
                    {
                        if (allowPending && kind != WorldObjectKind.Player)
                        {
                            pending++;
                            Destroy(go);
                            return null;
                        }
                        missing = missing ?? label;
                        return go;
                    }
                    WorldSceneFactory.FitCollider(go, fitted);
                    views[id] = go.GetComponent<WorldObjectView>();
                    return go;
                }

                foreach (PropRecord prop in reg.Props)
                {
                    string label = prop.IsResolved ? prop.Label + " (Done)" : prop.Label;
                    Spawn(prop.Id, WorldObjectKind.Prop, label, $"{prop.Description} | Hint: {prop.InteractionHint}",
                        prop.Position, Footprint(prop.Scale), FaceCamera, prop.IsSolid);
                }

                foreach (ItemRecord item in _repo.Items.Values)
                {
                    if (!string.IsNullOrEmpty(item.OwnerEntityId) ||
                        !string.Equals(item.RegionId, reg.Id, StringComparison.OrdinalIgnoreCase))
                        continue;
                    Spawn(item.Id, WorldObjectKind.Item, item.Name, item.Description, item.Position,
                        new Vector3(0.75f, 0.75f, 0.75f), FaceCamera, false);
                }

                foreach (RegionExit exit in reg.Exits)
                {
                    // A region authored ahead of time is still a frontier for the player.
                    bool unexplored = string.IsNullOrEmpty(exit.TargetRegionId) || !_repo.IsRegionDiscovered(exit.TargetRegionId);
                    string tag = exit.IsLocked ? "Locked" : (unexplored ? "New frontier" : "Travel");
                    string d = (exit.Direction ?? "").ToLowerInvariant();
                    bool sideways = d.Contains("east") || d.Contains("west");
                    // Gateways face into the region (north edge is +Z).
                    Quaternion facing = Quaternion.Euler(0f,
                        d.Contains("north") ? 180f : d.Contains("east") ? -90f : d.Contains("west") ? 90f : 0f, 0f);
                    Spawn(exit.ExitId, WorldObjectKind.Exit, exit.Label + " (" + tag + ")",
                        $"Direction: {exit.Direction} -> {(string.IsNullOrEmpty(exit.TargetConcept) ? exit.Label : exit.TargetConcept)}",
                        exit.Position, sideways ? new Vector3(0.9f, 2.6f, 2.8f) : new Vector3(2.8f, 2.6f, 0.9f), facing, false);
                }

                foreach (CharacterRecord ch in _repo.Characters.Values)
                {
                    if (!string.Equals(ch.RegionId, reg.Id, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ch.Kind == EntityKind.Player)
                    {
                        // The player walks away from the camera, so its front faces +Z.
                        player = Spawn(ch.Id, WorldObjectKind.Player, ch.Name, ch.Role, ch.Position,
                            Footprint(ch.Scale), Quaternion.identity, false);
                        continue;
                    }

                    if (ch.IsDefeated)
                    {
                        Spawn(ch.Id, WorldObjectKind.Prop, ch.Name + " (down)", "Incapacitated", ch.Position,
                            new Vector3(0.9f, 0.5f, 1.9f), LyingDown, false, AppearanceKind.Object);
                        continue;
                    }

                    WorldObjectKind kind = ch.IsHostile ? WorldObjectKind.Monster : WorldObjectKind.Npc;
                    Spawn(ch.Id, kind, ch.Name, $"{ch.Role} ({ch.Mood})", ch.Position, Footprint(ch.Scale), FaceCamera, true);
                }

                if (missing != null)
                {
                    Debug.LogWarning("Region " + reg.Id + " not shown: no decoded 3D model for '" + missing + "'.");
                    return false;
                }

                if (_worldRoot != null) Destroy(_worldRoot);
                PendingAppearances = pending;
                if (pending > 0) Debug.Log("SCENE_PENDING region=" + reg.Id + " hidden=" + pending + " (prepared in the background)");
                _worldRoot = root;
                _playerObject = player;
                // Rebuilds happen on every scene change: keep the character facing where it was.
                if (player != null) player.transform.rotation = Quaternion.Euler(0f, _playerYaw, 0f);
                _spawnedViews.Clear();
                foreach (KeyValuePair<string, WorldObjectView> kv in views) _spawnedViews[kv.Key] = kv.Value;
                _renderedRegionId = reg.Id;
                _renderedSceneVersion = _repo.SceneVersion;
                if (_selectedTarget == null || !_spawnedViews.ContainsKey(_selectedTarget.EntityId)) _selectedTarget = null;
                else _selectedTarget = _spawnedViews[_selectedTarget.EntityId];
                reg.Unvisited = false; // Shown: discovered.
                // Keep the nearby areas' decoded models too, so travelling there needs no loading screen.
                _sceneAssets.RetainOnly(AdjacentPlans(reg, plan));

                if (_mainCamera != null)
                    _mainCamera.backgroundColor = new Color(reg.SkyColor.R, reg.SkyColor.G, reg.SkyColor.B, 1f);
                published = true;
                return true;
            }
            finally
            {
                // A partial or failed build never stays in the scene (and never leaks materials).
                if (!published) Destroy(root);
            }
        }

        private static Vector3 Footprint(Vec3Data scale) => new Vector3(
            Mathf.Max(0.25f, scale?.X ?? 1f), Mathf.Max(0.25f, scale?.Y ?? 1f), Mathf.Max(0.25f, scale?.Z ?? 1f));

        private static void CreatePerimeterWall(Transform parent, float w, float d, Color c)
        {
            float hw = w * 0.5f;
            float hd = d * 0.5f;
            Vector3[] positions =
            {
                new Vector3(0f, 0f, hd),
                new Vector3(0f, 0f, -hd),
                new Vector3(hw, 0f, 0f),
                new Vector3(-hw, 0f, 0f)
            };
            Vector3[] scales =
            {
                new Vector3(w, 0.45f, 0.35f),
                new Vector3(w, 0.45f, 0.35f),
                new Vector3(0.35f, 0.45f, d),
                new Vector3(0.35f, 0.45f, d)
            };
            Material sharedRailMat = WorldSceneFactory.CreateSolidColorMaterial(c, parent);
            for (int i = 0; i < 4; i++)
            {
                GameObject rail = GameObject.CreatePrimitive(PrimitiveType.Cube);
                rail.name = "BoundaryRail";
                rail.transform.SetParent(parent, false);
                rail.transform.position = positions[i] + new Vector3(0f, 0.22f, 0f);
                rail.transform.localScale = scales[i];
                Renderer r = rail.GetComponent<Renderer>();
                r.sharedMaterial = sharedRailMat;
            }
        }

        // ---------------- Immediate Mode GUI (HUD, Menus, World Labels, God Mode) ----------------

        private void EnsureGuiStyles()
        {
            if (_headerStyle != null) return;
            _headerStyle = new GUIStyle(GUI.skin.label) { fontSize = 26, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _boxStyle = new GUIStyle(GUI.skin.box) { fontSize = 13, alignment = TextAnchor.UpperLeft, wordWrap = true };
            _feedStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, wordWrap = true, richText = false };
            _buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold };
            _tagStyle = new GUIStyle(GUI.skin.box) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _bannerStyle = new GUIStyle(GUI.skin.box) { fontSize = 15, wordWrap = true, alignment = TextAnchor.MiddleCenter };
            _inputStyle = new GUIStyle(GUI.skin.textField) { fontSize = 15 };
            _dropdownItemStyle = new GUIStyle(GUI.skin.button) { fontSize = 13, alignment = TextAnchor.MiddleLeft };
            _statusStyle = new GUIStyle(GUI.skin.box) { fontSize = 12, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            _crosshairStyle = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _crosshairStyle.normal.textColor = new Color(1f, 1f, 1f, 0.85f);
        }

        private void OnGUI()
        {
            EnsureGuiStyles();
            _textFieldFocused = false; // Recomputed after the exploration HUD is drawn.

            if (_phase == GamePhase.MainMenu)
            {
                DrawMainMenuGui();
                return;
            }

            if (_phase == GamePhase.GeneratingWorld)
            {
                GUI.Box(new Rect(Screen.width * 0.2f, Screen.height * 0.38f, Screen.width * 0.6f, 140f), "");
                GUI.Label(new Rect(Screen.width * 0.2f, Screen.height * 0.40f, Screen.width * 0.6f, 44f), "Forging Playable World…", _headerStyle);
                GUI.Label(new Rect(Screen.width * 0.22f, Screen.height * 0.48f, Screen.width * 0.56f, 50f), _busyMessage, _bannerStyle);
                return;
            }

            if (_phase == GamePhase.Interview)
            {
                DrawInterviewGui();
                return;
            }

            if (_phase == GamePhase.PreparingRegion)
            {
                DrawPreparingGui();
                return;
            }

            // Keyboard focus requests from Update (Enter opens the chat box, Esc leaves it).
            if (_clearFocusRequested)
            {
                _clearFocusRequested = false;
                GUI.FocusControl(null);
                GUIUtility.keyboardControl = 0;
            }
            if (_focusChatRequested)
            {
                _focusChatRequested = false;
                GUI.FocusControl("ChatBox");
            }

            // The hidden cursor of mouse look may rest over a HUD control: clicks go to the crosshair.
            Event current = Event.current;
            if (_cursorCaptured && (current.isMouse || current.type == EventType.ScrollWheel)) current.Use();

            DrawWorld3DFloatingLabels();
            DrawExplorationHud();
            if (_cursorCaptured)
                GUI.Label(new Rect(Screen.width * 0.5f - 12f, Screen.height * 0.5f - 12f, 24f, 24f), "+", _crosshairStyle);

            string focused = GUI.GetNameOfFocusedControl();
            _textFieldFocused = focused == "ChatBox" || focused == "GodBox";
        }

        private void DrawMainMenuGui()
        {
            float w = Mathf.Min(720f, Screen.width - 40f);
            float x = (Screen.width - w) * 0.5f;
            float outerTop = 32f;
            float outerHeight = Screen.height - 64f;

            GUI.Box(new Rect(x, outerTop, w, outerHeight), "");
            GUI.Label(new Rect(x + 20f, outerTop + 14f, w - 40f, 44f), "EchoCradle — Local AI RPG", _headerStyle);
            GUI.Label(new Rect(x + 24f, outerTop + 62f, w - 48f, 36f), _companionStatus, _bannerStyle);

            float y = outerTop + 112f;
            if (GUI.Button(new Rect(x + 40f, y, w - 80f, 46f), "New World (Narrator Voice / Text Interview)", _buttonStyle))
            {
                _openSaveDropdownSlotId = "";
                StartNewWorldInterview();
            }
            y += 58f;

            _voiceEnabled = GUI.Toggle(new Rect(x + 40f, y, 250f, 26f), _voiceEnabled, " Enable Local TTS / STT Voice");
            bool isFullScreen = Screen.fullScreen;
            bool toggledFullScreen = GUI.Toggle(new Rect(x + 300f, y, 160f, 26f), isFullScreen, " Fullscreen");
            if (toggledFullScreen != isFullScreen)
                SetFullscreen(toggledFullScreen);

            if (GUI.Button(new Rect(x + w - 200f, y - 1f, 160f, 28f), "Refresh Saves"))
            {
                _openSaveDropdownSlotId = "";
                RefreshSaveSlots();
            }
            y += 38f;

            GUI.Label(new Rect(x + 40f, y, w - 80f, 24f), "Saved Stories (1 slot per story — choose a save point to load):", _feedStyle);
            y += 26f;

            float footerHeight = 58f;
            float listH = Mathf.Max(90f, (outerTop + outerHeight) - y - footerHeight - 12f);
            Rect scrollOuter = new Rect(x + 40f, y, w - 80f, listH);
            float rowPitch = 78f;
            float innerWidth = scrollOuter.width - 24f;

            SaveSlotSummary openDropdownSlot = null;
            Rect openDropdownAnchorScreen = default;

            bool popupOpen = !string.IsNullOrEmpty(_openSaveDropdownSlotId);
            bool prevGuiEnabled = GUI.enabled;
            if (popupOpen) GUI.enabled = false;

            _panelScroll = GUI.BeginScrollView(
                scrollOuter,
                _panelScroll,
                new Rect(0f, 0f, innerWidth, Mathf.Max(listH - 4f, _saveSlots.Count * rowPitch)));

            if (_saveSlots.Count == 0)
            {
                GUI.Label(new Rect(8f, 10f, innerWidth - 16f, 36f), "No saved stories yet. Start a New World above!", _feedStyle);
            }

            for (int i = 0; i < _saveSlots.Count; i++)
            {
                SaveSlotSummary slot = _saveSlots[i];
                float ry = i * rowPitch;
                GUI.Box(new Rect(0f, ry, innerWidth, 72f), "");

                string storyHeader = $"{slot.PlayerName} — {slot.WorldTheme}";
                GUI.Label(new Rect(10f, ry + 5f, innerWidth - 20f, 24f), storyHeader, _buttonStyle);

                int historyCount = slot.History.Count;
                int selectedIdx = 0;
                if (_selectedSaveHistoryIndex.TryGetValue(slot.SaveId, out int storedIdx))
                    selectedIdx = Mathf.Clamp(storedIdx, 0, Math.Max(0, historyCount - 1));

                SaveHistoryEntry selectedEntry = historyCount > 0 ? slot.History[selectedIdx] : null;
                string selectedFolder = selectedEntry != null ? selectedEntry.FolderPath : slot.FolderPath;
                string dropdownText = selectedEntry != null
                    ? FormatSaveHistoryOption(selectedEntry, selectedIdx, historyCount)
                    : $"{slot.CurrentRegionName} ({WorldRepository.FormatWorldTime(slot.WorldMinutes)})";

                float dropdownWidth = Mathf.Max(160f, innerWidth - 188f);
                Rect dropdownBtnLocal = new Rect(10f, ry + 33f, dropdownWidth, 32f);
                if (GUI.Button(dropdownBtnLocal, dropdownText + "  \u25BC", _dropdownItemStyle) && historyCount > 0)
                {
                    _openSaveDropdownSlotId = slot.SaveId;
                    _saveDropdownScroll = Vector2.zero;
                }

                if (string.Equals(_openSaveDropdownSlotId, slot.SaveId, StringComparison.OrdinalIgnoreCase))
                {
                    openDropdownSlot = slot;
                    openDropdownAnchorScreen = new Rect(
                        scrollOuter.x + dropdownBtnLocal.x - _panelScroll.x,
                        scrollOuter.y + dropdownBtnLocal.y - _panelScroll.y,
                        dropdownBtnLocal.width,
                        dropdownBtnLocal.height);
                }

                if (GUI.Button(new Rect(innerWidth - 170f, ry + 33f, 84f, 32f), "Load", _buttonStyle))
                {
                    _openSaveDropdownSlotId = "";
                    LoadSavedWorld(selectedFolder);
                }
                if (GUI.Button(new Rect(innerWidth - 80f, ry + 33f, 70f, 32f), "Delete"))
                {
                    _openSaveDropdownSlotId = "";
                    _selectedSaveHistoryIndex.Remove(slot.SaveId);
                    WorldRepository.DeleteSaveSlot(slot);
                    RefreshSaveSlots();
                    break;
                }
            }

            GUI.EndScrollView();
            GUI.enabled = prevGuiEnabled;

            float exitY = outerTop + outerHeight - 52f;
            if (popupOpen) GUI.enabled = false;
            if (GUI.Button(new Rect(x + w - 200f, exitY, 160f, 38f), "Exit Game", _buttonStyle))
            {
                ExitGame();
            }
            GUI.enabled = prevGuiEnabled;

            if (openDropdownSlot != null && openDropdownSlot.History.Count > 0)
            {
                DrawSaveHistoryDropdownOverlay(openDropdownSlot, openDropdownAnchorScreen);
            }
            else if (popupOpen)
            {
                _openSaveDropdownSlotId = "";
            }
        }

        private void DrawSaveHistoryDropdownOverlay(SaveSlotSummary slot, Rect anchorRect)
        {
            int count = slot.History.Count;
            float itemHeight = 30f;
            float popupHeight = Mathf.Min(210f, count * itemHeight + 8f);
            float popupY = anchorRect.yMax + 2f;
            if (popupY + popupHeight > Screen.height - 16f)
                popupY = Mathf.Max(16f, anchorRect.y - popupHeight - 2f);
            var popupRect = new Rect(anchorRect.x, popupY, anchorRect.width, popupHeight);

            Event ev = Event.current;
            if (ev.type == EventType.KeyDown && ev.keyCode == KeyCode.Escape)
            {
                _openSaveDropdownSlotId = "";
                ev.Use();
                return;
            }

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.12f, 0.14f, 0.20f, 0.98f);
            GUI.Box(popupRect, "");
            GUI.Box(popupRect, "");
            GUI.backgroundColor = prevBg;

            float innerW = popupRect.width - 22f;
            _saveDropdownScroll = GUI.BeginScrollView(
                new Rect(popupRect.x + 4f, popupRect.y + 4f, popupRect.width - 8f, popupRect.height - 8f),
                _saveDropdownScroll,
                new Rect(0f, 0f, innerW, count * itemHeight));

            int currentSelected = _selectedSaveHistoryIndex.TryGetValue(slot.SaveId, out int idx) ? idx : 0;
            for (int i = 0; i < count; i++)
            {
                SaveHistoryEntry entry = slot.History[i];
                string optionLabel = FormatSaveHistoryOption(entry, i, count);
                Color oldCol = GUI.backgroundColor;
                if (i == currentSelected)
                    GUI.backgroundColor = new Color(0.32f, 0.68f, 0.92f, 1f);
                if (GUI.Button(new Rect(0f, i * itemHeight, innerW, itemHeight - 2f), optionLabel, _dropdownItemStyle))
                {
                    _selectedSaveHistoryIndex[slot.SaveId] = i;
                    _openSaveDropdownSlotId = "";
                }
                GUI.backgroundColor = oldCol;
            }

            GUI.EndScrollView();

            if (ev.type == EventType.MouseDown && !popupRect.Contains(ev.mousePosition) && !anchorRect.Contains(ev.mousePosition))
            {
                _openSaveDropdownSlotId = "";
                ev.Use();
            }
        }

        private static string FormatSaveHistoryOption(SaveHistoryEntry entry, int index, int totalCount)
        {
            string tag = index == 0 ? "Latest" : $"Save #{totalCount - index}";
            string stamp = "";
            if (!string.IsNullOrWhiteSpace(entry.UpdatedUtc) &&
                DateTime.TryParse(entry.UpdatedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                stamp = " — " + dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }
            string region = string.IsNullOrWhiteSpace(entry.CurrentRegionName) ? "Unknown Region" : entry.CurrentRegionName;
            return $"[{tag}] {region} ({WorldRepository.FormatWorldTime(entry.WorldMinutes)}){stamp}";
        }

        private void DrawInterviewGui()
        {
            float w = Mathf.Min(820f, Screen.width - 40f);
            float x = (Screen.width - w) * 0.5f;
            GUI.Box(new Rect(x, 24f, w, Screen.height - 48f), "");
            GUI.Label(new Rect(x + 20f, 34f, w - 40f, 38f), "World & Character Creation Interview", _headerStyle);

            JObject snap = _interviewState?.Snapshot() ?? new JObject();
            string summary = $"Name: {(string)snap["username"] ?? "?"}  |  Theme: {(string)snap["style"] ?? "?"}  |  Concept: {(string)snap["character_concept"] ?? "?"}  |  Narrator: {(string)snap["ai_name"] ?? "?"}";
            GUI.Label(new Rect(x + 20f, 76f, w - 40f, 32f), summary, _bannerStyle);

            float feedH = Screen.height - 230f;
            DrawFeedBox(new Rect(x + 20f, 116f, w - 40f, feedH));

            float iy = Screen.height - 100f;
            GUI.SetNextControlName("ChatBox");
            _chatInput = GUI.TextField(new Rect(x + 20f, iy, w - 290f, 36f), _chatInput, 600, _inputStyle);

            GUI.enabled = !_busy && _interviewWaitingInput;
            if ((GUI.Button(new Rect(x + w - 262f, iy, 108f, 36f), "Send", _buttonStyle) ||
                 (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return && GUI.GetNameOfFocusedControl() == "ChatBox"))
                && !string.IsNullOrWhiteSpace(_chatInput))
            {
                string send = _chatInput;
                _chatInput = "";
                _ = SubmitInterviewOrChatAsync(send);
            }
            GUI.enabled = true;

            DrawVoiceMicButton(new Rect(x + w - 148f, iy, 128f, 36f));

            if (GUI.Button(new Rect(x + 20f, iy + 42f, 140f, 28f), "Back to Menu"))
            {
                StopVoiceCapture();
                _phase = GamePhase.MainMenu;
            }
            if (_busy)
                GUI.Label(new Rect(x + 180f, iy + 42f, w - 200f, 28f), _busyMessage, _feedStyle);
        }

        /// <summary>Loading screen: honest progress while a region's 3D models and animations are prepared.</summary>
        private void DrawPreparingGui()
        {
            float w = Mathf.Min(760f, Screen.width - 40f);
            float x = (Screen.width - w) * 0.5f;
            float y = Screen.height * 0.30f;
            GUI.Box(new Rect(x, y, w, 230f), "");
            GUI.Label(new Rect(x + 16f, y + 12f, w - 32f, 40f), _prepTitle, _headerStyle);

            SceneAssetLibrary.Progress progress = _prepShowsBackground ? _sceneAssets.Background : _sceneAssets.Foreground;
            PreparationStatus st = progress.Status;
            double now = progress.Preparer != null ? progress.Now : _sceneAssets.Now;
            string line1, line2 = "";
            if (_prepFailure != null)
            {
                line1 = "3D models and animations cannot be prepared: " + _prepFailure.Error;
                line2 = (_prepFailure.Request != null ? "Affected: " + _prepFailure.Request.DisplayName + ". " : "") +
                        "Fix the cause (local AI service, GPU, disk), then Retry.";
            }
            else if (_prepWaking)
            {
                line1 = "Waking the storyteller (loading the language model)…";
                line2 = $"{(int)(Time.realtimeSinceStartupAsDouble - _prepWakeStartedAt)} s — characters answer right away afterwards.";
            }
            else if (progress.CurrentStage == SceneAssetLibrary.Stage.Importing)
            {
                line1 = $"Loading 3D models {progress.ImportIndex} of {progress.ImportTotal}…";
            }
            else if (st != null && st.GenerateIndex > 0 && !string.IsNullOrEmpty(st.CurrentName))
            {
                string step = string.IsNullOrEmpty(st.CurrentStep) ? "" : st.CurrentStep + ", ";
                line1 = $"Generating {st.GenerateIndex} of {st.ToGenerate}: {st.CurrentName}  ({step}{(int)(now - st.CurrentStartedAt)} s)";
                line2 = !string.IsNullOrEmpty(st.WaitingReason)
                    ? st.WaitingReason + (st.WaitUntil > now ? $", retrying in {Mathf.Max(0, (int)(st.WaitUntil - now))} s" : "")
                    : (st.SeedAttempt > 1 ? $"Previous result was unusable; trying seed variant {st.SeedAttempt}." : "");
            }
            else if (st != null && !string.IsNullOrEmpty(st.WaitingReason))
            {
                line1 = $"Preparing {st.ToGenerate} 3D models and animations";
                line2 = st.WaitingReason + (st.WaitUntil > now ? $", retrying in {Mathf.Max(0, (int)(st.WaitUntil - now))} s" : "");
            }
            else
            {
                line1 = "Checking stored 3D models and animations…";
            }
            GUI.Label(new Rect(x + 24f, y + 64f, w - 48f, 48f), line1, _bannerStyle);
            if (line2.Length > 0) GUI.Label(new Rect(x + 24f, y + 114f, w - 48f, 40f), line2, _feedStyle);
            if (st != null)
            {
                string totals = $"{st.UniqueCount} unique 3D models (characters with animations): {st.Cached} already stored, {st.Generated} made now" +
                                (_prepShowsBackground ? " (prepared in the background while you played)" : "") +
                                $"  |  elapsed {(int)(now - st.StartedAt) / 60}:{(int)(now - st.StartedAt) % 60:D2}";
                GUI.Label(new Rect(x + 24f, y + 156f, w - 48f, 26f), totals, _feedStyle);
            }
            if (_prepFailure != null)
            {
                if (GUI.Button(new Rect(x + w * 0.5f - 170f, y + 186f, 160f, 34f), "Retry", _buttonStyle))
                    ChoosePreparation(PreparationChoice.Retry);
                if (GUI.Button(new Rect(x + w * 0.5f + 10f, y + 186f, 160f, 34f), "Back", _buttonStyle))
                    ChoosePreparation(PreparationChoice.Back);
            }
        }

        private void DrawWorld3DFloatingLabels()
        {
            if (_mainCamera == null || _playerObject == null) return;
            Vector3 playerPos = _playerObject.transform.position;
            foreach (WorldObjectView v in _spawnedViews.Values)
            {
                if (v == null) continue;
                Vector3 objPos = v.transform.position;
                if ((playerPos - objPos).sqrMagnitude > 26f * 26f) continue;

                Vector3 worldTop = objPos + new Vector3(0f, v.LabelHeight, 0f);
                Vector3 sp = _mainCamera.WorldToScreenPoint(worldTop);
                if (sp.z <= 0.1f) continue;

                float guiY = Screen.height - sp.y;
                bool isSelected = _selectedTarget != null && _selectedTarget.EntityId == v.EntityId;
                string txt = isSelected ? v.SelectedLabel : v.DisplayLabel;
                float bw = Mathf.Clamp(txt.Length * 8.5f + 16f, 84f, 250f);
                GUI.Box(new Rect(sp.x - bw * 0.5f, guiY - 24f, bw, 24f), txt, _tagStyle);
            }
        }

        private void DrawExplorationHud()
        {
            CharacterRecord player = _repo.Player;
            RegionRecord reg = _repo.CurrentRegion;
            string integrityId = ProgressionKernel.GetIntegrityResourceId(_repo.Manifest);
            ResourcePoolState hp = player != null && player.Progression.Resources.TryGetValue(integrityId, out ResourcePoolState p)
                ? p : new ResourcePoolState { Current = 10, Maximum = 10 };
            ResourceDefinition hpDef = _repo.Manifest.Resources.First(r => r.IsIntegrity);

            // Top bar
            GUI.Box(new Rect(8f, 8f, Screen.width - 16f, 44f), "");
            string themeShort = (_repo.Campaign.WorldTheme ?? "").Length > 34
                ? _repo.Campaign.WorldTheme.Substring(0, 34) + "…"
                : _repo.Campaign.WorldTheme;
            string topInfo = $"{reg?.Name} [{themeShort}]  |  {WorldRepository.FormatWorldTime(_repo.Campaign.WorldMinutes)}  |  {player?.Name} Lv.{player?.Progression.Level} (XP {player?.Progression.Xp} | LP {player?.Progression.LearningPoints} | AP {player?.Progression.AttributePoints})  |  {hpDef.Name}: {hp.Current}/{hp.Maximum}";
            GUI.Label(new Rect(18f, 11f, Screen.width - 540f, 38f), topInfo, _feedStyle);

            float bx = Screen.width - 515f;
            if (GUI.Button(new Rect(bx, 13f, 88f, 34f), "Sheet (F1)")) ToggleTab(HudTab.CharacterSheet);
            if (GUI.Button(new Rect(bx + 92f, 13f, 88f, 34f), "Items (F2)")) ToggleTab(HudTab.Inventory);
            if (GUI.Button(new Rect(bx + 184f, 13f, 92f, 34f), "Journal (F3)")) ToggleTab(HudTab.Journal);
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = _activeTab == HudTab.GodMode ? new Color(1f, 0.78f, 0.25f) : new Color(0.95f, 0.55f, 0.25f);
            if (GUI.Button(new Rect(bx + 280f, 13f, 116f, 34f), "GOD MODE (F4)")) ToggleTab(HudTab.GodMode);
            GUI.backgroundColor = prevBg;
            if (GUI.Button(new Rect(bx + 400f, 13f, 54f, 34f), "Save"))
            {
                _repo.SaveToDisk();
                AppendFeed("[Save] Saved to disk.");
            }
            bool guiWasEnabled = GUI.enabled;
            GUI.enabled = guiWasEnabled && !IsBusy;
            bool menu = GUI.Button(new Rect(bx + 458f, 13f, 50f, 34f), "Menu");
            GUI.enabled = guiWasEnabled;
            if (menu)
            {
                StopVoiceCapture();
                _speechCts?.Cancel();
                ReleaseVoiceClip();
                ReturnToMainMenu(""); // saves, and destroys the world so no clone outlives its template
                return;
            }

            // Narrator / subtitle banner
            if (!string.IsNullOrEmpty(_narratorBanner))
            {
                string bannerText = _narratorBanner.Length > 260 ? _narratorBanner.Substring(0, 257) + "…" : _narratorBanner;
                GUI.Box(new Rect(344f, 58f, Screen.width - 352f, 56f), bannerText, _bannerStyle);
            }

            // Left feed + controls guide
            GUI.Box(new Rect(8f, 58f, 330f, Screen.height - 66f), "");
            GUI.Label(new Rect(16f, 62f, 314f, 52f), _mouseLook ? ControlsMouseLook : ControlsFreeCursor, _feedStyle);
            DrawFeedBox(new Rect(14f, 116f, 318f, Screen.height - 268f));

            // Quick contextual target card (bottom-left inside panel)
            DrawTargetActionCard(new Rect(14f, Screen.height - 146f, 318f, 132f));

            // Bottom freeform / NPC dialogue bar
            float barX = 344f;
            float barW = Screen.width - 352f;
            float barY = Screen.height - 54f;
            GUI.Box(new Rect(barX, barY - 4f, barW, 50f), "");

            string modeLabel = "Action:";
            if (!string.IsNullOrEmpty(_activeNpcConversationId) && _repo.Characters.TryGetValue(_activeNpcConversationId, out CharacterRecord activeNpc))
            {
                modeLabel = $"To {activeNpc.Name}:";
                if (GUI.Button(new Rect(barX + 6f, barY + 2f, 64f, 36f), "End Talk"))
                    _activeNpcConversationId = "";
            }
            else
            {
                if (GUI.Button(new Rect(barX + 6f, barY + 2f, 64f, 36f), "Rest"))
                {
                    SimulationResult restRes = RpgSimulation.Rest(_repo, _repo.Campaign.PlayerEntityId, fullRest: false);
                    AppendFeed(restRes.Message);
                    _narratorBanner = restRes.Message;
                    _repo.SaveToDisk();
                }
            }

            GUI.Label(new Rect(barX + 76f, barY + 8f, 95f, 28f), modeLabel, _feedStyle);
            GUI.SetNextControlName("ChatBox");
            _chatInput = GUI.TextField(new Rect(barX + 172f, barY + 2f, barW - 418f, 36f), _chatInput, 600, _inputStyle);

            GUI.enabled = !_busy;
            bool enterInChat = Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return &&
                               GUI.GetNameOfFocusedControl() == "ChatBox";
            if ((GUI.Button(new Rect(barX + barW - 240f, barY + 2f, 104f, 36f), "Act / Say", _buttonStyle) || enterInChat)
                && !string.IsNullOrWhiteSpace(_chatInput))
            {
                string send = _chatInput;
                _chatInput = "";
                _ = SubmitInterviewOrChatAsync(send);
                _clearFocusRequested = true; // Back to mouse look; Enter opens the chat box again.
            }
            else if (enterInChat)
            {
                _clearFocusRequested = true; // Enter on an empty line closes the chat box.
            }
            GUI.enabled = true;

            DrawVoiceMicButton(new Rect(barX + barW - 130f, barY + 2f, 124f, 36f));

            if (_busy)
            {
                // An interactive reply may queue behind a running background 3D model: say so honestly.
                float waited = _interactiveCalls > 0 ? Time.realtimeSinceStartup - _interactiveStartedAt : 0f;
                string busyText = waited >= 3f ? _busyMessage + " (" + (int)waited + " s)" : _busyMessage;
                GUI.Box(new Rect(Screen.width * 0.5f - 190f, Screen.height - 96f, 380f, 34f), busyText, _bannerStyle);
            }
            if (_nearbyStatus.Length > 0)
                GUI.Label(new Rect(Screen.width - 408f, Screen.height - 96f, 400f, 34f), _nearbyStatus, _statusStyle);

            // Right-side drawer for Character Sheet, Inventory, Journal, or God Mode
            if (_activeTab != HudTab.None)
                DrawSideDrawer(new Rect(Screen.width - 438f, 120f, 430f, Screen.height - 182f));
        }

        private void DrawTargetActionCard(Rect rect)
        {
            WorldObjectView target = _selectedTarget != null ? _selectedTarget : FindNearestInteractable(4.5f);
            GUI.Box(rect, "");
            if (target == null)
            {
                GUI.Label(new Rect(rect.x + 8f, rect.y + 8f, rect.width - 16f, rect.height - 16f),
                    "Walk near anything labelled or Left-Click it to inspect, talk, pick up, fight, or travel.", _feedStyle);
                return;
            }

            GUI.Label(new Rect(rect.x + 8f, rect.y + 6f, rect.width - 16f, 22f),
                $"[{target.Kind}] {target.DisplayLabel}", _buttonStyle);
            GUI.Label(new Rect(rect.x + 8f, rect.y + 28f, rect.width - 16f, 56f), target.Subtitle, _feedStyle);

            GUI.enabled = !_busy;
            string verb = target.Kind == WorldObjectKind.Item ? "Pick Up (F)"
                : target.Kind == WorldObjectKind.Npc ? "Talk (F)"
                : target.Kind == WorldObjectKind.Monster ? "Attack (F)"
                : target.Kind == WorldObjectKind.Exit ? "Travel (F)"
                : "Use / Attempt Check (F)";
            if (GUI.Button(new Rect(rect.x + 8f, rect.y + 88f, rect.width - 16f, 36f), verb, _buttonStyle))
                TriggerPrimaryInteraction(target);
            GUI.enabled = true;
        }

        private void DrawSideDrawer(Rect rect)
        {
            GUI.Box(rect, "");
            CharacterRecord player = _repo.Player;
            if (player == null) return;

            if (_activeTab == HudTab.CharacterSheet)
            {
                GUI.Label(new Rect(rect.x + 12f, rect.y + 8f, rect.width - 24f, 28f),
                    $"Progression — Lv.{player.Progression.Level} (XP {player.Progression.Xp}/{ProgressionKernel.XpThresholdForLevel(Math.Min(20, player.Progression.Level + 1))})", _buttonStyle);
                float y = rect.y + 42f;
                GUI.Label(new Rect(rect.x + 12f, y, rect.width - 24f, 22f),
                    $"Attributes (Unspent AP: {player.Progression.AttributePoints}):", _feedStyle);
                y += 24f;
                foreach (AttributeDefinition attr in _repo.Manifest.Attributes)
                {
                    int val = player.Progression.Attributes.TryGetValue(attr.Id, out int r) ? r : 0;
                    GUI.Label(new Rect(rect.x + 16f, y, 270f, 24f), $"{attr.Name}: {val}/5", _feedStyle);
                    if (player.Progression.AttributePoints > 0 && val < 5 &&
                        GUI.Button(new Rect(rect.x + rect.width - 110f, y, 96f, 22f), "+1 AP"))
                    {
                        if (ProgressionKernel.SpendAttributePoint(player, _repo.Manifest, attr.Id, out string err))
                        {
                            AppendFeed($"[Progression] Increased {attr.Name} to {player.Progression.Attributes[attr.Id]}.");
                            _repo.SaveToDisk();
                        }
                        else AppendFeed("[Progression] " + err);
                    }
                    y += 26f;
                }

                y += 8f;
                GUI.Label(new Rect(rect.x + 12f, y, rect.width - 24f, 22f),
                    $"Skills (Unspent LP: {player.Progression.LearningPoints}):", _feedStyle);
                y += 24f;
                foreach (SkillDefinition sk in _repo.Manifest.Skills)
                {
                    player.Progression.Skills.TryGetValue(sk.Id, out SkillState st);
                    int rank = st?.Rank ?? 0;
                    string status = st == null || !st.Discovered
                        ? "undiscovered"
                        : (st.Available ? "ready" : $"practice {st.PracticeAttempts}/3 ({st.PracticeEpisodes.Count}/2 ep)");
                    GUI.Label(new Rect(rect.x + 16f, y, 275f, 26f), $"{sk.Name}: Rank {rank}/5 ({status})", _feedStyle);
                    if (st != null && st.Available && rank < 5 &&
                        GUI.Button(new Rect(rect.x + rect.width - 110f, y, 96f, 24f), $"Buy R{rank + 1}"))
                    {
                        SimulationResult study = RpgSimulation.StudySkillRank(_repo, player.Id, sk.Id);
                        AppendFeed("[Progression] " + study.Message);
                        if (study.Ok)
                        {
                            PlaySfx(_sfxSuccess);
                            _repo.SaveToDisk();
                        }
                    }
                    y += 28f;
                }
            }
            else if (_activeTab == HudTab.Inventory)
            {
                GUI.Label(new Rect(rect.x + 12f, rect.y + 8f, rect.width - 24f, 28f), "Inventory & Gear", _buttonStyle);
                float y = rect.y + 42f;
                if (player.InventoryItemIds.Count == 0)
                {
                    GUI.Label(new Rect(rect.x + 16f, y, rect.width - 32f, 40f), "Inventory is empty. Pick up yellow ITEM boxes in the world!", _feedStyle);
                    return;
                }
                for (int i = 0; i < player.InventoryItemIds.Count; i++)
                {
                    string itemId = player.InventoryItemIds[i];
                    if (!_repo.Items.TryGetValue(itemId, out ItemRecord item)) continue;
                    GUI.Box(new Rect(rect.x + 10f, y, rect.width - 20f, 58f), "");
                    GUI.Label(new Rect(rect.x + 16f, y + 4f, rect.width - 125f, 22f), item.Name, _buttonStyle);
                    GUI.Label(new Rect(rect.x + 16f, y + 26f, rect.width - 125f, 28f), item.Description, _feedStyle);
                    if (GUI.Button(new Rect(rect.x + rect.width - 100f, y + 12f, 84f, 32f), "Use"))
                    {
                        SimulationResult res = RpgSimulation.UseConsumableOrItem(_repo, player.Id, item.Id, _selectedTarget?.EntityId);
                        AppendFeed(res.Message);
                        _narratorBanner = res.Message;
                        _repo.SaveToDisk();
                        break;
                    }
                    y += 64f;
                }
            }
            else if (_activeTab == HudTab.Journal)
            {
                GUI.Label(new Rect(rect.x + 12f, rect.y + 8f, rect.width - 24f, 28f), "Situations & World Journal", _buttonStyle);
                float y = rect.y + 40f;
                if (!string.IsNullOrWhiteSpace(_repo.Campaign.Premise))
                {
                    GUI.Box(new Rect(rect.x + 10f, y, rect.width - 20f, 64f), "");
                    GUI.Label(new Rect(rect.x + 16f, y + 4f, rect.width - 32f, 20f), "Campaign Premise", _buttonStyle);
                    GUI.Label(new Rect(rect.x + 16f, y + 24f, rect.width - 32f, 38f), _repo.Campaign.Premise, _feedStyle);
                    y += 70f;
                }
                foreach (SituationRecord sit in _repo.DiscoveredSituations())
                {
                    GUI.Box(new Rect(rect.x + 10f, y, rect.width - 20f, 76f), "");
                    GUI.Label(new Rect(rect.x + 16f, y + 4f, rect.width - 32f, 22f), $"[{sit.Status}] {sit.Title}", _buttonStyle);
                    GUI.Label(new Rect(rect.x + 16f, y + 26f, rect.width - 32f, 46f), sit.Description, _feedStyle);
                    y += 82f;
                }
                GUI.Label(new Rect(rect.x + 12f, y + 6f, rect.width - 24f, 24f),
                    $"Visited Regions: {_repo.DiscoveredRegions().Count} | Committed Events: {_repo.Events.Count}", _feedStyle);
            }
            else if (_activeTab == HudTab.GodMode)
            {
                GUI.Label(new Rect(rect.x + 12f, rect.y + 8f, rect.width - 24f, 28f),
                    "GOD / CHEAT MODE — Unrestricted World Architect", _buttonStyle);
                GUI.Label(new Rect(rect.x + 12f, rect.y + 36f, rect.width - 24f, 52f),
                    "Ask the agentic LLM (by text or voice) to fix clipping, unstuck you, spawn missing items/NPCs/boxes, unlock exits, resolve quests, or reshape the world:", _feedStyle);

                GUI.SetNextControlName("GodBox");
                _godInput = GUI.TextField(new Rect(rect.x + 12f, rect.y + 94f, rect.width - 24f, 36f), _godInput, 600, _inputStyle);

                GUI.enabled = !_busy;
                if ((GUI.Button(new Rect(rect.x + 12f, rect.y + 136f, rect.width - 24f, 36f), "Execute Agentic God Command", _buttonStyle) ||
                     (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return && GUI.GetNameOfFocusedControl() == "GodBox"))
                    && !string.IsNullOrWhiteSpace(_godInput))
                {
                    string cmd = _godInput;
                    _godInput = "";
                    _ = SubmitGodCommandAsync(cmd);
                }

                float qy = rect.y + 184f;
                float hw = (rect.width - 30f) * 0.5f;
                if (GUI.Button(new Rect(rect.x + 12f, qy, hw, 32f), "Unstuck / Fix Clipping"))
                    _ = SubmitGodCommandAsync("Unstuck player to spawn point and clear any clipping props.");
                if (GUI.Button(new Rect(rect.x + 18f + hw, qy, hw, 32f), "Full Heal + 300 XP + 5 LP"))
                    _ = SubmitGodCommandAsync("Fully heal player.main and grant 300 XP and 5 LP.");
                qy += 38f;
                if (GUI.Button(new Rect(rect.x + 12f, qy, hw, 32f), "Spawn Skeleton Key"))
                    _ = SubmitGodCommandAsync("Spawn item \"Skeleton Key\" directly into player inventory.");
                if (GUI.Button(new Rect(rect.x + 18f + hw, qy, hw, 32f), "Unlock All Exits"))
                    _ = SubmitGodCommandAsync("Unlock all locked exits in the current region.");
                qy += 38f;
                if (GUI.Button(new Rect(rect.x + 12f, qy, rect.width - 24f, 32f), "Generate & Teleport to New Frontier Area"))
                    _ = SubmitGodCommandAsync("generate new area: Mysterious uncharted territory shaped by our adventure");
                GUI.enabled = true;
            }
        }

        private void DrawFeedBox(Rect rect)
        {
            float contentH = Mathf.Max(rect.height - 8f, _feedStyle.CalcHeight(_cachedFeedContent, rect.width - 28f) + 16f);
            _logScroll = GUI.BeginScrollView(rect, _logScroll, new Rect(0f, 0f, rect.width - 24f, contentH));
            GUI.Label(new Rect(4f, 4f, rect.width - 28f, contentH), _cachedFeedText, _feedStyle);
            GUI.EndScrollView();
        }

        private void DrawVoiceMicButton(Rect rect)
        {
            if (!_voiceEnabled)
            {
                if (GUI.Button(rect, "Voice: OFF")) _voiceEnabled = true;
                return;
            }
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = _pushToTalkRecording ? new Color(0.95f, 0.32f, 0.32f) : new Color(0.32f, 0.78f, 0.45f);
            if (GUI.Button(rect, _pushToTalkRecording ? "Stop Mic (STT)" : "Speak (Mic)", _buttonStyle))
            {
                if (_pushToTalkRecording) StopVoiceCapture();
                else _ = StartVoiceCaptureAsync();
            }
            GUI.backgroundColor = prev;
        }

        private void ToggleTab(HudTab tab) => _activeTab = _activeTab == tab ? HudTab.None : tab;

        private void AppendFeed(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            _feedLines.Add(line.Trim());
            while (_feedLines.Count > 60) _feedLines.RemoveAt(0);
            _cachedFeedText = string.Join("\n\n", _feedLines);
            _cachedFeedContent.text = _cachedFeedText;
            _logScroll.y = 999999f;
        }

        public void RefreshSaveSlots()
        {
            _saveSlots = WorldRepository.ListSaveSlots(Application.persistentDataPath, SaveRootOverride);
            var validIds = new HashSet<string>(_saveSlots.Select(s => s.SaveId), StringComparer.OrdinalIgnoreCase);
            foreach (string staleKey in _selectedSaveHistoryIndex.Keys.Where(k => !validIds.Contains(k)).ToList())
                _selectedSaveHistoryIndex.Remove(staleKey);
            foreach (SaveSlotSummary slot in _saveSlots)
            {
                if (_selectedSaveHistoryIndex.TryGetValue(slot.SaveId, out int idx) && slot.History.Count > 0 && idx >= slot.History.Count)
                    _selectedSaveHistoryIndex[slot.SaveId] = 0;
            }
        }

        private void PlaySfx(AudioClip clip)
        {
            if (_sfxSource != null && clip != null)
                _sfxSource.PlayOneShot(clip);
        }

        private void ReleaseVoiceClip()
        {
            if (_voiceSource != null) _voiceSource.clip = null;
            if (_playingVoiceClip != null) Destroy(_playingVoiceClip);
            _playingVoiceClip = null;
        }

        private static Vector3 ToVector3(Vec3Data v) => v == null ? Vector3.zero : new Vector3(v.X, v.Y, v.Z);

        private static uint RandomSeed()
        {
            byte[] b = new byte[4];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(b);
            uint s = BitConverter.ToUInt32(b, 0);
            return s == 0 ? 42u : s;
        }

        private static JObject DefaultRuntimeConfig() => new JObject
        {
            ["textOnly"] = false,
            ["service"] = new JObject
            {
                ["pythonExecutable"] = "../.venv/Scripts/python.exe",
                ["packageRoot"] = "../orchestrator"
            },
            ["vad"] = new JObject
            {
                ["model"] = "%LOCALAPPDATA%/EchoCradle/models/silero-vad/silero_vad.onnx",
                ["nativeDirectory"] = "../.venv/Lib/site-packages/sherpa_onnx/lib",
                ["threshold"] = 0.5,
                ["minSilenceSeconds"] = 0.35,
                ["minSpeechSeconds"] = 0.16,
                ["targetRms"] = 0.1,
                ["maxGain"] = 100,
                ["gainTimeSeconds"] = 0.2,
                ["peakLimit"] = 0.5
            },
            ["microphone"] = new JObject
            {
                ["device"] = "",
                ["sampleRate"] = 16000,
                ["blockSamples"] = 320,
                ["calibrationSeconds"] = 0.6,
                ["noiseFloorMultiple"] = 4,
                ["preRollSeconds"] = 0.5,
                ["onsetSeconds"] = 0.16,
                ["silenceSeconds"] = 0.85,
                ["maxUtteranceSeconds"] = 20,
                ["idleTimeoutSeconds"] = 180
            }
        };

        private static string DefaultOrchestratorGameConfigJson() => new JObject
        {
            ["schema_version"] = 1,
            ["resources"] = new JObject
            {
                ["device"] = "auto",
                ["game_vram_reserve_gib"] = 4.0,
                ["game_ram_reserve_gib"] = 0.0,
                ["vram_safety_margin_fraction"] = 0.1,
                ["residency"] = "staged"
            },
            ["pipelines"] = new JObject
            {
                ["agentic"] = "qwen4-35b-a3b-ud-q4kxl:cuda",
                ["tts"] = "kokoro-en-v0_19:cpu",
                ["stt"] = "sensevoice-small:cpu",
                ["image"] = "dreamshaper-8:cuda"
                // object_3d, image_to_3d and animation omitted = automatic: best eligible pipeline that fits the budget.
            },
            ["storage"] = new JObject
            {
                ["min_free_gib"] = 2.0,
                ["evict_unselected"] = false
            },
            ["provisioning"] = new JObject
            {
                ["startup_prefetch"] = true,
                ["priority"] = new JArray("stt", "tts", "agentic", "image", "object_3d", "image_to_3d", "animation")
            }
        }.ToString();

        private bool WantsToQuit()
        {
            if (_quitting && _shutdownTask != null && _shutdownTask.IsCompleted) return true;
            _quitting = true;
            _speechCts?.Cancel();
            StopVoiceCapture();
            if (_shutdownTask == null) _shutdownTask = ShutdownAndQuitAsync();
            return false;
        }

        private async Task ShutdownCompanionAsync()
        {
            _nearby.CancelAll();
            _appCts.Cancel();
            try { await Task.WhenAny(_nearby.Completion, Task.Delay(6000)); } // cancels its batch (bounded)
            catch (Exception) { }
            if (_preparationTask != null)
            {
                try { await _preparationTask; } // Completes promptly after cancellation.
                catch (Exception) { }
            }
            if (_companionBootstrapTask != null)
            {
                try { await _companionBootstrapTask; }
                catch (Exception) { }
            }
            if (_owner != null)
            {
                try { await _owner.CloseAsync(); }
                catch (Exception) { }
                _owner = null;
            }
            _companionReady = false;
        }

        private async Task ShutdownAndQuitAsync()
        {
            await ShutdownCompanionAsync();
            Application.wantsToQuit -= WantsToQuit;
            if (!_destroyed)
            {
#if UNITY_EDITOR
                UnityEditor.EditorApplication.isPlaying = false;
#else
                Application.Quit();
#endif
            }
        }

        private void OnDisable()
        {
            _speechCts?.Cancel();
            StopVoiceCapture();
            if (_cursorCaptured) SetCursorCaptured(false);
        }

        private void OnDestroy()
        {
            if (_destroyed) return;
            _destroyed = true;
            Application.wantsToQuit -= WantsToQuit;
            _speechCts?.Cancel();
            _speechCts?.Dispose();
            _speechCts = null;
            _nearby?.CancelAll();
            _appCts.Cancel();
            StopVoiceCapture();
            if (_sfxInteract != null) Destroy(_sfxInteract);
            if (_sfxCombat != null) Destroy(_sfxCombat);
            if (_sfxSuccess != null) Destroy(_sfxSuccess);
            if (_sfxTravel != null) Destroy(_sfxTravel);
            if (_worldRoot != null) Destroy(_worldRoot);
            if (_ownsCameraTuning && _cameraTuning != null) Destroy(_cameraTuning);
            ReleaseVoiceClip();
            _owner?.Dispose();
            _appCts.Dispose();
        }
    }
}
