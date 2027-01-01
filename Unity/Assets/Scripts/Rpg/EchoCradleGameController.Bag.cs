using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.CharacterPreview;
using UnityEngine;
using Screen = UnityEngine.Device.Screen; // The same, and BagPreview can set its size.

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The player's bag (F2): a grid of pictures that are dragged to other squares, onto a person (a gift) or out into
    /// the world (put down), the weight and what it does, and the turning model of the chosen item. The rules are
    /// in <see cref="ItemBag"/> and <see cref="RpgSimulation"/>; this is only their picture.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        private const float BagCell = 40f, TurnDegreesPerSecond = 40f;
        private const string BagHint = "Drag: move, give to a person, or put down outside. R: turn. Right-click: use. Shift: take one.";
        private const string TooHeavyToRun = "You carry too much to run.";
        private const string TooHeavyToMove = "You carry too much to move. Open the bag (F2) and drag something out, give it away or use it up.";
        private static readonly int GlowColor = Shader.PropertyToID("_GlowColor");

        /// <summary>One pile as it is drawn.</summary>
        private sealed class BagPile
        {
            public readonly List<ItemRecord> Items = new List<ItemRecord>();
            public ItemRecord First;
            public int X, Y, Width, Height;
            public bool Turned;
            public AppearanceRequest Look;
            public Texture Photo;
            public string Facts;
        }

        private enum DragOver { Nothing, Bag, World, Person, PersonTooFar, Foe }

        private sealed class BagDrag
        {
            public BagPile From;
            public readonly List<ItemRecord> Items = new List<ItemRecord>();
            public Vector2 Start, Grip; // Grip: from the upper left corner of the item to the pointer, in squares.
            public bool Moving, Turned;
            public int LostFrames;
            public DragOver Over;
            public WorldObjectView Target;
            public string Label = "";
        }

        private readonly List<BagPile> _bagPiles = new List<BagPile>();
        private readonly Dictionary<string, AppearanceRequest> _bagLooks = new Dictionary<string, AppearanceRequest>();
        private readonly Dictionary<string, int> _bagModelTries = new Dictionary<string, int>();
        private readonly List<Renderer> _glowing = new List<Renderer>();
        private List<ItemRecord> _carried = new List<ItemRecord>();
        private ItemPictures _pictures;
        private MaterialPropertyBlock _glow;
        private WorldRepository _bagRepo;
        private int _bagVersion = -1;
        private int _bagGrams;
        private Burden _burden;
        private CancellationTokenSource _bagCts;
        private bool _bagIsWaiting;
        private Task _showingStored = Task.CompletedTask;
        private string _bagTitle = "Bag", _bagWeightText = "", _bagSelectedId = "";
        private BagDrag _bagDrag;
        private GUIStyle _pileStyle, _bagNameStyle, _pileStyledFor;
        private Rect _busyArea, _bagGrid;

        /// <summary>Play-tests hold an item here instead of with the mouse (<see cref="HoldItem"/>), in screen pixels from below.</summary>
        public Vector3? BagPointer { get; set; }

        /// <summary>The square in the bag as a screen point, for <see cref="BagPointer"/>.</summary>
        public Vector3 BagSquare(float x, float y) => new Vector3(_bagGrid.x + x * BagCell, Screen.height - _bagGrid.y - y * BagCell);

        /// <summary>How many different things lie in the bag without a photo.</summary>
        public int BagPhotosMissing
        {
            get
            {
                int missing = 0;
                foreach (BagPile pile in _bagPiles) if (pile.Photo == null) missing++;
                return missing;
            }
        }

        /// <summary>Starts dragging the pile with this item, as the mouse would.</summary>
        public bool HoldItem(string itemId)
        {
            foreach (BagPile pile in _bagPiles)
                foreach (ItemRecord item in pile.Items)
                    if (item.Id == itemId)
                    {
                        _bagSelectedId = pile.First.Id;
                        _bagDrag = new BagDrag { From = pile, Turned = pile.Turned, Moving = true, Grip = new Vector2(pile.Width, pile.Height) * 0.5f };
                        _bagDrag.Items.AddRange(pile.Items);
                        return true;
                    }
            return false;
        }

        /// <summary>Lets go of it where <see cref="BagPointer"/> is.</summary>
        public void ReleaseItem()
        {
            Vector2 mouse = Flipped(BagPointer ?? Input.mousePosition);
            FindDragTarget(_bagGrid, mouse);
            Release(_bagDrag, _bagGrid, mouse);
            CancelBagDrag();
        }

        /// <summary>Puts the player two metres beside somebody.</summary>
        public void PlacePlayerBeside(WorldObjectView view)
        {
            Vector3 at = view.transform.position + Vector3.right * 2f;
            _playerObject.transform.position = at;
            lock (_repo.SyncRoot) _repo.Player.Position = new Vec3Data(at.x, 0f, at.z);
            StandOnGround();
        }

        public Vector3 PlayerAt => _playerObject.transform.position;

        private static Vector2 Flipped(Vector3 screen) => new Vector2(screen.x, Screen.height - screen.y);

        private Vector2 BagMouse => BagPointer.HasValue ? Flipped(BagPointer.Value) : Event.current.mousePosition;

        /// <summary>What the weight in the bag does to the player right now (also for play-tests).</summary>
        public Burden PlayerBurden => _burden;

        // ---------------- State ----------------

        /// <summary>Every frame: follows changes of the world, makes missing photos and turns the chosen model.</summary>
        private void UpdateBag()
        {
            if (_bagRepo != _repo || _bagVersion != _repo.SceneVersion) RefreshBag();
            _pictures ??= new ItemPictures();
            bool made = false;
            BagPile selected = null;
            for (int i = 0; i < _bagPiles.Count; i++)
            {
                BagPile pile = _bagPiles[i];
                if (pile.First.Id == _bagSelectedId) selected = pile;
                ItemSize size = ItemMeasures.SizeOf(pile.First);
                pile.Photo = _pictures.Photo(pile.Look.Key, size);
                if (pile.Photo != null || made) continue;
                GlbTemplate model = _sceneAssets.ModelOf(pile.Look);
                if (model == null) continue;
                _pictures.Take(pile.Look.Key, size, model);
                pile.Photo = _pictures.Photo(pile.Look.Key, size);
                made = true; // One per frame.
            }
            if (_activeTab == HudTab.Inventory && selected != null)
            {
                GlbTemplate model = _sceneAssets.ModelOf(selected.Look);
                if (model != null) _bagTurning = _pictures.Turning(model, Time.unscaledTime * TurnDegreesPerSecond % 360f);
                else _bagTurning = null;
            }
            else _bagTurning = null;
            UpdateBagDrag();
        }

        private Texture _bagTurning;

        private void RefreshBag()
        {
            if (_bagRepo != _repo) CloseBag();
            _bagRepo = _repo;
            _bagPiles.Clear();
            lock (_repo.SyncRoot)
            {
                _bagVersion = _repo.SceneVersion;
                _carried = _repo.Player == null ? new List<ItemRecord>() : RpgSimulation.Carried(_repo, _repo.Player);
                foreach (ItemRecord item in _carried)
                {
                    if (item.Bag == null) continue; // Cannot happen: everything carried has a spot.
                    BagPile pile = null;
                    foreach (BagPile other in _bagPiles) if (ItemBag.SamePile(other.First, item)) pile = other;
                    if (pile == null)
                    {
                        (int width, int height) = ItemMeasures.Squares(item, item.Bag.Turned);
                        pile = new BagPile { First = item, X = item.Bag.X, Y = item.Bag.Y, Width = width, Height = height, Turned = item.Bag.Turned, Look = LookOf(item) };
                        _bagPiles.Add(pile);
                    }
                    pile.Items.Add(item);
                }
            }
            foreach (BagPile pile in _bagPiles)
                pile.Facts = (pile.Items.Count > 1 ? pile.Items.Count + " pieces, " : "") +
                             Kilos(ItemMeasures.Grams(pile.First)) + " kg" + (pile.Items.Count > 1 ? " each" : "") +
                             (pile.First.Consumable ? ". Right-click to use it up." : "");
            _bagGrams = ItemBag.Grams(_carried);
            _burden = ItemBag.BurdenOf(_bagGrams);
            _bagWeightText = Kilos(_bagGrams) + " of " + Kilos(ItemBag.LimitGrams) + " kg" +
                             (_burden == Burden.NoRunning ? ": too heavy to run" : _burden == Burden.NoMoving ? ": too heavy to move" : "");
        }

        private AppearanceRequest LookOf(ItemRecord item)
        {
            string key = item.Name + "\n" + item.Description;
            if (!_bagLooks.TryGetValue(key, out AppearanceRequest look)) _bagLooks[key] = look = SceneAppearance.ForItem(item, _repo.Campaign);
            return look;
        }

        private static string Kilos(int grams) => (grams / 1000f).ToString("0.#", CultureInfo.InvariantCulture);

        /// <summary>The world is left: pictures and state of its bag go too.</summary>
        private void CloseBag()
        {
            CancelBagDrag();
            _pictures?.Dispose();
            _pictures = null;
            _bagTurning = null;
            _bagPiles.Clear();
            _bagLooks.Clear();
            _bagModelTries.Clear();
            _carried = new List<ItemRecord>();
            _bagRepo = null;
            _bagVersion = -1;
            _bagGrams = 0;
            _burden = Burden.None;
            _bagSelectedId = "";
        }

        /// <summary>Gives the things of a loaded save a place in the bag; what does not fit lies beside the player.</summary>
        private async Task PackBagAsync(WorldRepository repo)
        {
            if (repo.IsCopy) return; // The host did it.
            List<ItemRecord> left = await Task.Run(() => RpgSimulation.PackBag(repo)); // May compute the ground.
            foreach (ItemRecord item in left) AppendFeed($"[Bag] {item.Name} does not fit in your bag. It lies on the ground near you.");
        }

        /// <summary>
        /// The models of carried things, beside the work on the places around: writing a place takes minutes, and the
        /// player looks at the bag now. Only a place the player waits for at its border goes first.
        /// </summary>
        private async Task BagWorkAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_phase == GamePhase.Exploring && PendingAppearances > 0) await ShowStoredAsync(token);
                    if (_phase == GamePhase.Exploring && !await BagModelsAsync(true, token) && _wantedPlace == null) await BagModelsAsync(false, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) { Debug.LogWarning("BAG models failed: " + error); }
                try { await Task.Delay(400, token); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>
        /// Who or what is here with a finished model that is not loaded yet, such as a friend who just came, is shown
        /// at once. Nothing is made for it, so it does not wait for the models that are being made.
        /// </summary>
        private async Task ShowStoredAsync(CancellationToken token)
        {
            var stored = new List<(string, AppearanceRequest)>();
            foreach (AppearanceRequest request in RegionAppearancePlan.Build(_repo, _repo.CurrentRegionId).Unique)
                if (_sceneAssets.ModelOf(request) == null && _sceneAssets.FinishedModel(request.Key, request.Kind == AppearanceKind.Character) != null &&
                    !(_bagModelTries.TryGetValue(request.Key, out int tries) && tries >= MaxModelTries)) stored.Add((request.Key, request));
            if (stored.Count == 0) return;
            _showingStored = _sceneAssets.PrepareRegionAsync(RegionAppearancePlan.Of(stored), token);
            await _showingStored;
            foreach ((string key, AppearanceRequest request) in stored)
                if (_sceneAssets.ModelOf(request) == null) _bagModelTries[key] = (_bagModelTries.TryGetValue(key, out int n) ? n : 0) + 1;
            Debug.Log("STORED_MODELS shown=" + stored.Count);
            RequestSceneRefresh();
        }

        /// <summary>
        /// All models of carried things that are not there yet, in one go: the picture model and the 3D model take
        /// turns on the graphics card, and every change costs more than a picture.
        /// </summary>
        /// <param name="stored">Only those that were made before and have to be loaded; else those that have to be made.</param>
        private async Task<bool> BagModelsAsync(bool stored, CancellationToken token)
        {
            List<BagPile> missing = null;
            for (int i = 0; i < _bagPiles.Count; i++)
            {
                BagPile pile = _bagPiles[i];
                if (_sceneAssets.ModelOf(pile.Look) != null || _bagModelTries.TryGetValue(pile.Look.Key, out int tries) && tries >= MaxModelTries) continue;
                if (_sceneAssets.CountStored(new[] { pile.Look.Key }) > 0 == stored) (missing ??= new List<BagPile>()).Add(pile);
            }
            if (missing == null) return false;
            RegionAppearancePlan plan = RegionAppearancePlan.Of(missing.ConvertAll(p => (p.First.Id, p.Look)));
            _bagIsWaiting = true;
            try
            {
                // The models of a place where the player is not can wait. What is finished stays stored.
                RegionRecord here = _repo.CurrentRegion;
                if (_modelsCts != null && _wantedPlace == null && !_making.Serves(here.PlaceX, here.PlaceY)) _modelsCts.Cancel();
                while (_sceneAssets.IsPreparingBackground) await Awaitable.NextFrameAsync(token);
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    _bagCts = stop;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    if (!stored) _bagTitle = missing.Count == 1 ? "Bag (making 1 picture)" : "Bag (making " + missing.Count + " pictures)";
                    try { await _sceneAssets.PrepareRegionAsync(plan, stop.Token, background: true); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { return true; }
                    finally
                    {
                        _bagCts = null;
                        _bagTitle = "Bag";
                    }
                    Debug.Log($"BAG_MODELS count={missing.Count} stored={stored} seconds={clock.Elapsed.TotalSeconds:F1}");
                    foreach (BagPile pile in missing)
                        if (_sceneAssets.ModelOf(pile.Look) == null) _bagModelTries[pile.Look.Key] = (_bagModelTries.TryGetValue(pile.Look.Key, out int n) ? n : 0) + 1;
                }
            }
            finally { _bagIsWaiting = false; }
            return true;
        }

        // ---------------- Weight ----------------

        /// <summary>Asked when the player wants to walk. Says why when the weight forbids it.</summary>
        private bool MayWalk(ref bool running)
        {
            if (_burden == Burden.None) return true;
            if (_burden == Burden.NoMoving || running) SayTooHeavy();
            running = false;
            return _burden != Burden.NoMoving;
        }

        private void SayTooHeavy()
        {
            _borderMessage = _burden == Burden.NoMoving ? TooHeavyToMove : TooHeavyToRun;
            _borderMessageUntil = Time.realtimeSinceStartup + 1.5f;
        }

        /// <summary>A line under the banner while the weight slows the player down; with the bag open its meter says it.</summary>
        private void DrawBurdenNote()
        {
            if (_burden == Burden.None || _activeTab == HudTab.Inventory) return;
            float free = Screen.width - 352f - (_activeTab == HudTab.None || _activeTab == HudTab.Map ? 0f : 436f), width = Mathf.Min(300f, free);
            DrawWeight(new Rect(344f + (free - width) * 0.5f, _hudTop + 2f, width, 26f));
        }

        private void DrawWeight(Rect rect)
        {
            const float end = 1.2f; // The bar ends at 120 %.
            if (Event.current.type == EventType.Repaint)
            {
                Color color = _burden == Burden.None ? new Color(0.30f, 0.50f, 0.28f, 0.95f)
                    : _burden == Burden.NoRunning ? new Color(0.80f, 0.50f, 0.10f, 0.95f) : new Color(0.75f, 0.14f, 0.12f, 0.95f);
                float share = Mathf.Clamp01(_bagGrams / (ItemBag.LimitGrams * end));
                if (_skin != null) _skin.DrawBar(rect, share, color);
                else
                {
                    MenuSkin.Fill(rect, new Color(0f, 0f, 0f, 0.6f));
                    MenuSkin.Fill(new Rect(rect.x, rect.y, rect.width * share, rect.height), color);
                }
                for (int step = 0; step < 2; step++) // Where running and where moving ends.
                    MenuSkin.Fill(new Rect(rect.x + rect.width * (1f + 0.1f * step) / end, rect.y + 5f, 2f, rect.height - 10f), new Color(1f, 1f, 1f, 0.55f));
            }
            GUI.Label(rect, _bagWeightText, _barStyle);
        }

        // ---------------- Panel ----------------

        private void DrawBag(Rect room)
        {
            EnsureBagStyles();
            BagPile selected = null;
            foreach (BagPile pile in _bagPiles) if (pile.First.Id == _bagSelectedId) selected = pile;

            const float grid = ItemBag.Columns * BagCell, gridHeight = ItemBag.Rows * BagCell, above = 42f + gridHeight + 42f;
            float hintH = TextHeight(BagHint, _feedStyle, grid);
            string name = selected == null ? "" : selected.First.Name, facts = selected == null ? "" : selected.Facts;
            string about = selected != null ? selected.First.Description
                : _bagPiles.Count == 0 ? "Your bag is empty. Walk to something that lies around and press F to pick it up." : "Click something to see it from all sides.";
            float TextsHigh(float w) => (name.Length == 0 ? 0f : TextHeight(name, _bagNameStyle, w) + TextHeight(facts, _feedStyle, w) + 10f) + TextHeight(about, _feedStyle, w);

            // The model beside its text, or above it when there is room for a big one.
            const float small = 150f;
            float need = above + Mathf.Max(small, TextsHigh(grid - small - 10f)) + hintH + 20f;
            // A long message above may leave too little room: the bag then covers a part of it.
            float top = Mathf.Max(8f, Mathf.Min(room.y, room.yMax - need));
            var panel = new Rect(room.x, top, room.width, room.yMax - top);
            DrawBox(panel);
            GUI.Label(new Rect(panel.x + 12f, panel.y + 8f, panel.width - 24f, 28f), _bagTitle, _buttonStyle);
            var squares = new Rect(panel.x + (panel.width - grid) * 0.5f, panel.y + 42f, grid, gridHeight);
            _bagGrid = squares;
            DrawBagSquares(squares);
            DrawWeight(new Rect(squares.x, squares.yMax + 8f, grid, 26f));

            var below = new Rect(squares.x, panel.y + above, grid, panel.yMax - hintH - 12f - panel.y - above);
            float textsWide = TextsHigh(grid);
            bool stacked = selected != null && below.height > textsWide + 230f;
            float side = stacked ? Mathf.Min(300f, below.height - textsWide - 8f) : small;
            float textX = below.x, textY = below.y, textW = grid;
            if (selected != null)
            {
                var frame = new Rect(stacked ? below.x + (grid - side) * 0.5f : below.x, below.y, side, side);
                DrawCard(frame);
                if (Event.current.type == EventType.Repaint)
                {
                    if (_bagTurning != null) GUI.DrawTexture(frame, _bagTurning, ScaleMode.ScaleToFit, true);
                    else DrawPicture(frame, selected, false, 1f);
                }
                if (stacked) textY += side + 8f;
                else
                {
                    textX += side + 10f;
                    textW -= side + 10f;
                }
                textY = DrawText(textX, textY, textW, name, _bagNameStyle) + 2f;
                textY = DrawText(textX, textY, textW, facts, _feedStyle) + 6f;
            }
            DrawText(textX, textY, textW, about, _feedStyle);
            DrawText(squares.x, panel.yMax - hintH - 8f, grid, BagHint, _feedStyle);

            HandleBagMouse(squares);
            DrawDragged(squares);
        }

        private void EnsureBagStyles()
        {
            if (_pileStyle != null && _pileStyledFor == _feedStyle) return;
            _pileStyledFor = _feedStyle;
            _pileStyle = new GUIStyle(_barStyle) { alignment = TextAnchor.LowerRight, fontSize = 13, padding = new RectOffset(0, 3, 0, 1) };
            _bagNameStyle = new GUIStyle(_feedStyle) { fontSize = 16, fontStyle = FontStyle.Bold };
        }

        private void DrawBagSquares(Rect grid)
        {
            if (Event.current.type != EventType.Repaint) return;
            MenuSkin.Fill(grid, new Color(0f, 0f, 0f, 0.45f));
            var line = new Color(1f, 1f, 1f, 0.10f);
            for (int x = 0; x <= ItemBag.Columns; x++) MenuSkin.Fill(new Rect(grid.x + x * BagCell, grid.y, 1f, grid.height), line);
            for (int y = 0; y <= ItemBag.Rows; y++) MenuSkin.Fill(new Rect(grid.x, grid.y + y * BagCell, grid.width, 1f), line);

            Vector2 mouse = BagMouse;
            bool dragging = _bagDrag != null && _bagDrag.Moving;
            foreach (BagPile pile in _bagPiles)
            {
                Rect at = SquaresOf(grid, pile.X, pile.Y, pile.Width, pile.Height);
                int left = pile.Items.Count;
                if (dragging)
                    foreach (ItemRecord moved in _bagDrag.Items) if (pile.Items.Contains(moved)) left--;
                bool lit = pile.First.Id == _bagSelectedId || !dragging && at.Contains(mouse);
                MenuSkin.Fill(at, lit ? new Color(0.95f, 0.80f, 0.40f, 0.24f) : new Color(0.55f, 0.62f, 0.75f, 0.14f));
                DrawPicture(at, pile, pile.Turned, left > 0 ? 1f : 0.25f);
                if (left > 1) DrawPileSize(at, left);
            }
            if (!dragging || !grid.Contains(mouse)) return;
            (int w, int h) = ItemMeasures.Squares(_bagDrag.Items[0], _bagDrag.Turned);
            (int toX, int toY) = SquareUnder(grid, mouse);
            bool fits = ItemBag.CanPlace(_carried, _bagDrag.Items, toX, toY, _bagDrag.Turned);
            Rect mark = SquaresOf(grid, Mathf.Max(0, toX), Mathf.Max(0, toY), Mathf.Min(w, ItemBag.Columns - toX), Mathf.Min(h, ItemBag.Rows - toY));
            MenuSkin.Fill(mark, fits ? new Color(0.3f, 0.9f, 0.35f, 0.35f) : new Color(0.95f, 0.2f, 0.15f, 0.38f));
        }

        private static Rect SquaresOf(Rect grid, int x, int y, int width, int height) =>
            new Rect(grid.x + x * BagCell + 1f, grid.y + y * BagCell + 1f, Mathf.Max(0, width) * BagCell - 1f, Mathf.Max(0, height) * BagCell - 1f);

        /// <summary>The square the upper left corner of the dragged item is nearest to.</summary>
        private (int, int) SquareUnder(Rect grid, Vector2 mouse) => (
            Mathf.RoundToInt((mouse.x - grid.x) / BagCell - _bagDrag.Grip.x), Mathf.RoundToInt((mouse.y - grid.y) / BagCell - _bagDrag.Grip.y));

        /// <summary>The photo, or while there is none a tile in the item's colour with its name.</summary>
        private void DrawPicture(Rect rect, BagPile pile, bool turned, float alpha)
        {
            Color before = GUI.color;
            GUI.color = new Color(before.r, before.g, before.b, before.a * alpha);
            if (pile.Photo == null)
            {
                ColorRgbData c = pile.First.Color;
                MenuSkin.Fill(new Rect(rect.x + 3f, rect.y + 3f, rect.width - 6f, rect.height - 6f), new Color(c.R * 0.45f, c.G * 0.45f, c.B * 0.45f, 0.9f));
                GUI.Label(rect, pile.First.Name, _placeholderStyle ??= new GUIStyle(GUI.skin.label)
                    { fontSize = 10, wordWrap = true, alignment = TextAnchor.MiddleCenter, padding = new RectOffset(4, 4, 4, 4), normal = { textColor = Color.white } });
            }
            else if (turned)
            {
                Matrix4x4 matrix = GUI.matrix;
                GUIUtility.RotateAroundPivot(90f, rect.center);
                GUI.DrawTexture(new Rect(rect.center.x - rect.height * 0.5f, rect.center.y - rect.width * 0.5f, rect.height, rect.width), pile.Photo, ScaleMode.ScaleToFit, true);
                GUI.matrix = matrix;
            }
            else GUI.DrawTexture(rect, pile.Photo, ScaleMode.ScaleToFit, true);
            GUI.color = before;
        }

        private GUIStyle _placeholderStyle;

        private static readonly string[] PileNumbers = MakeNumbers();

        private static string[] MakeNumbers()
        {
            var numbers = new string[ItemBag.PileLimit + 1];
            for (int i = 0; i < numbers.Length; i++) numbers[i] = i.ToString(CultureInfo.InvariantCulture);
            return numbers;
        }

        private void DrawPileSize(Rect at, int count)
        {
            string text = PileNumbers[Mathf.Min(count, PileNumbers.Length - 1)];
            Color before = GUI.color;
            GUI.color = Color.black;
            GUI.Label(new Rect(at.x + 1f, at.y + 1f, at.width, at.height), text, _pileStyle);
            GUI.color = before;
            GUI.Label(at, text, _pileStyle);
        }

        // ---------------- Dragging ----------------

        private void HandleBagMouse(Rect grid)
        {
            int id = GUIUtility.GetControlID(0x0BA6, FocusType.Passive);
            HandleBagMouse(grid, id, Event.current.GetTypeForControl(id));
        }

        private void HandleBagMouse(Rect grid, int id, EventType type)
        {
            Event e = Event.current;
            switch (type)
            {
                case EventType.MouseDown:
                    if (!grid.Contains(e.mousePosition) || e.button > 1) return;
                    _clearFocusRequested = true; // R belongs to the bag now, not to the chat box.
                    BagPile pile = null;
                    foreach (BagPile p in _bagPiles) if (SquaresOf(grid, p.X, p.Y, p.Width, p.Height).Contains(e.mousePosition)) pile = p;
                    _bagSelectedId = pile?.First.Id ?? "";
                    GUIUtility.hotControl = id;
                    e.Use();
                    if (pile == null) return;
                    if (e.button == 1)
                    {
                        UseFromBag(pile.Items[pile.Items.Count - 1]);
                        return;
                    }
                    _bagDrag = new BagDrag
                    {
                        From = pile, Turned = pile.Turned, Start = e.mousePosition,
                        Grip = new Vector2((e.mousePosition.x - grid.x) / BagCell - pile.X, (e.mousePosition.y - grid.y) / BagCell - pile.Y)
                    };
                    if (e.shift) _bagDrag.Items.Add(pile.Items[pile.Items.Count - 1]);
                    else _bagDrag.Items.AddRange(pile.Items);
                    return;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id) return;
                    if (_bagDrag != null && (e.mousePosition - _bagDrag.Start).sqrMagnitude > 16f) _bagDrag.Moving = true;
                    e.Use();
                    return;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl != id) return;
                    GUIUtility.hotControl = 0;
                    e.Use();
                    BagDrag drag = _bagDrag;
                    if (drag == null) return;
                    if (drag.Moving)
                    {
                        FindDragTarget(grid, e.mousePosition);
                        Release(drag, grid, e.mousePosition);
                    }
                    CancelBagDrag();
                    return;
                case EventType.KeyDown:
                    if (e.keyCode != KeyCode.R || _bagDrag == null || !_bagDrag.Moving) return;
                    (int w, int h) = ItemMeasures.Squares(_bagDrag.Items[0], false);
                    if (w != h)
                    {
                        _bagDrag.Turned = !_bagDrag.Turned;
                        // The pointer keeps holding the middle: every square stays near it.
                        _bagDrag.Grip = _bagDrag.Turned ? new Vector2(h * 0.5f, w * 0.5f) : new Vector2(w * 0.5f, h * 0.5f);
                    }
                    e.Use();
                    return;
                case EventType.Repaint:
                    if (_bagDrag != null && _bagDrag.Moving) FindDragTarget(grid, BagMouse);
                    return;
            }
        }

        private void FindDragTarget(Rect grid, Vector2 mouse)
        {
            DragOver over = DragOver.Nothing;
            WorldObjectView target = null;
            if (grid.Contains(mouse)) over = DragOver.Bag;
            else if ((BagPointer.HasValue || PointerOverWorld()) && !(_busy && _busyArea.Contains(mouse)))
            {
                over = DragOver.World;
                WorldObjectView view = ViewAt(BagPointer ?? Input.mousePosition);
                if (view != null && (view.Kind == WorldObjectKind.Npc || view.Kind == WorldObjectKind.Monster || view.Kind == WorldObjectKind.Player))
                {
                    target = view;
                    Vector3 away = view.transform.position - _playerObject.transform.position;
                    away.y = 0f;
                    over = view.Kind == WorldObjectKind.Monster ? DragOver.Foe
                        : away.sqrMagnitude <= RpgSimulation.GiveReach * RpgSimulation.GiveReach ? DragOver.Person : DragOver.PersonTooFar;
                }
            }
            if (over == _bagDrag.Over && target == _bagDrag.Target) return;
            _bagDrag.Over = over;
            _bagDrag.Target = target;
            _bagDrag.Label = over == DragOver.Person ? "Give to " + target.DisplayLabel
                : over == DragOver.PersonTooFar ? target.DisplayLabel + " is too far away"
                : over == DragOver.Foe ? target.DisplayLabel + " takes no gifts"
                : over == DragOver.World ? "Put down" : "";
            Highlight(over == DragOver.Person ? target : null);
        }

        /// <summary>The person who gets the gift shines warmly.</summary>
        private void Highlight(WorldObjectView view)
        {
            foreach (Renderer part in _glowing) if (part != null) part.SetPropertyBlock(null);
            _glowing.Clear();
            if (view == null) return;
            Transform root = _spawnedViews.TryGetValue(view.EntityId, out WorldObjectView whole) && whole != null ? whole.transform : view.transform;
            root.GetComponentsInChildren(_glowing);
            _glow ??= new MaterialPropertyBlock();
            _glow.SetColor(GlowColor, new Color(0.34f, 0.26f, 0.10f));
            foreach (Renderer part in _glowing) part.SetPropertyBlock(_glow);
        }

        private void DrawDragged(Rect grid)
        {
            if (_bagDrag == null || !_bagDrag.Moving || Event.current.type != EventType.Repaint) return;
            Vector2 mouse = BagMouse;
            (int w, int h) = ItemMeasures.Squares(_bagDrag.Items[0], _bagDrag.Turned);
            var at = new Rect(mouse.x - _bagDrag.Grip.x * BagCell, mouse.y - _bagDrag.Grip.y * BagCell, w * BagCell, h * BagCell);
            DrawPicture(at, _bagDrag.From, _bagDrag.Turned, 0.9f);
            if (_bagDrag.Items.Count > 1) DrawPileSize(at, _bagDrag.Items.Count);
            if (_bagDrag.Label.Length == 0) return;
            _measured.text = _bagDrag.Label;
            float width = _tagStyle.CalcSize(_measured).x + 16f;
            DrawTag(new Rect(Mathf.Clamp(mouse.x - width * 0.5f, 4f, Screen.width - width - 4f), at.yMax + 6f, width, 24f), _bagDrag.Label);
        }

        private void Release(BagDrag drag, Rect grid, Vector2 mouse)
        {
            var ids = new List<string>();
            foreach (ItemRecord item in drag.Items) ids.Add(item.Id);
            switch (drag.Over)
            {
                case DragOver.Bag:
                    (int x, int y) = SquareUnder(grid, mouse);
                    _bagSelectedId = drag.Items[0].Id;
                    _ = ArrangeAsync(new PlayerCommand { Kind = CommandKind.Arrange, Ids = ids, X = x, Y = y, Turned = drag.Turned });
                    break;
                case DragOver.Person:
                    _ = SettleAsync(new PlayerCommand { Kind = CommandKind.Give, Target = drag.Target.EntityId, Ids = ids });
                    break;
                case DragOver.PersonTooFar:
                    Tell($"{drag.Target.DisplayLabel} is too far away. Go closer to give the {drag.Items[0].Name}.", false);
                    break;
                case DragOver.Foe:
                    Tell($"{drag.Target.DisplayLabel} takes no gifts. You keep the {drag.Items[0].Name}.", false);
                    break;
                case DragOver.World:
                    _ = SettleAsync(new PlayerCommand { Kind = CommandKind.Drop, Ids = ids, At = SpotInReach() });
                    break;
            }
        }

        private void UseFromBag(ItemRecord item) => _ = SettleAsync(new PlayerCommand { Kind = CommandKind.UseItem, Target = item.Id });

        private async Task ArrangeAsync(PlayerCommand command)
        {
            ActResult moved = await DoAsync(command);
            _bagVersion = -1; // The world did not change, the bag did.
            if (!moved.Ok) Tell(moved.Message, false);
        }

        private async Task SettleAsync(PlayerCommand command)
        {
            ActResult result = await DoAsync(command);
            Tell(result.Message, result.Ok);
        }

        private void Tell(string message, bool good)
        {
            AppendFeed(message);
            _narratorBanner = message;
            PlaySfx(good ? _sfxSuccess : _sfxInteract);
        }

        /// <summary>A free spot within reach with no wall in between; null when there is none: then the rules look further.</summary>
        private Vec3Data SpotInReach()
        {
            bool onLand = _repo.FloorOf(_repo.PlayerId) <= 0.05f;
            PlaceGround ground = CurrentGround;
            Vector3 here = _playerObject.transform.position;
            here.y = _groundY;
            for (int i = 0; i < 8; i++)
            {
                float angle = (_playerYaw + (i % 2 == 0 ? 22.5f : -22.5f) * i) * Mathf.Deg2Rad; // In front first, then to both sides.
                Vector3 at = here + new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * 0.9f;
                if (TouchesStructure(at) || Physics.Linecast(here + Vector3.up * 0.5f, at + Vector3.up * 0.5f, 1 << StructureLayer, QueryTriggerInteraction.Ignore)) continue;
                if (WouldCollideWithSolidProp(_repo.CurrentRegion, at, 0.3f)) continue;
                float floor = ground.HeightAt(at.x, at.z);
                if (Physics.Raycast(at + Vector3.up * 0.75f, Vector3.down, out RaycastHit hit, 1.25f, 1 << StructureLayer, QueryTriggerInteraction.Ignore)) floor = Mathf.Max(floor, hit.point.y);
                else if (!onLand || !ground.IsDry(at.x, at.z)) continue;
                bool free = true;
                foreach (WorldObjectView view in _spawnedViews.Values)
                    if (view != null && view.Kind != WorldObjectKind.Player && (view.transform.position - new Vector3(at.x, floor, at.z)).sqrMagnitude < 0.2f) free = false;
                if (free) return new Vec3Data(at.x, floor - ground.HeightAt(at.x, at.z), at.z);
            }
            return null;
        }

        /// <summary>The button may come up where the game does not hear it, or the panel may be closed while dragging.</summary>
        private void UpdateBagDrag()
        {
            if (_bagDrag == null) return;
            _bagDrag.LostFrames = BagPointer.HasValue || Input.GetMouseButton(0) ? 0 : _bagDrag.LostFrames + 1;
            if (_activeTab != HudTab.Inventory || _bagDrag.LostFrames > 3) CancelBagDrag();
        }

        /// <summary>The dragged item goes back to its squares. True when something was dragged.</summary>
        private bool CancelBagDrag()
        {
            bool moving = _bagDrag != null && _bagDrag.Moving;
            if (_bagDrag != null) Highlight(null);
            _bagDrag = null;
            return moving;
        }
    }
}
