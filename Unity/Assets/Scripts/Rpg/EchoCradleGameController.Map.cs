using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>The minimap at the lower left of the view, and the large map (M).</summary>
    public sealed partial class EchoCradleGameController
    {
        private const float MapFrame = 8f; // The painted frame reaches this far into its box.

        private readonly WorldMapView _map = new WorldMapView();
        private float _mapUpdateAt;

        /// <summary>Above the bar at the bottom, beside the panel on the left: nothing else is there.</summary>
        private static Rect MinimapRect
        {
            get
            {
                float side = Mathf.Round(Mathf.Clamp(Screen.height * 0.22f, 150f, 250f));
                return new Rect(350f, Screen.height - 68f - side, side, side);
            }
        }

        private void UpdateMap()
        {
            RegionRecord here = _repo.CurrentRegion;
            if (_playerObject == null || here == null) return;
            Vector3 at = _playerObject.transform.position;
            _map.PlayerAt = MapWindow.WorldOf(here.PlaceX, here.PlaceY, at.x, at.z);
            _map.PlayerFacing = _playerYaw;
            if (Time.unscaledTime < _mapUpdateAt) return;
            _mapUpdateAt = Time.unscaledTime + 0.25f;
            _map.Squares.Update(_repo);
            FindMapMarkers(here);
        }

        /// <summary>Everybody who stands in an explored place around the player.</summary>
        private void FindMapMarkers(RegionRecord here)
        {
            _map.Markers.Clear();
            lock (_repo.SyncRoot)
                foreach (CharacterRecord somebody in _repo.Characters.Values)
                {
                    if (somebody.Id == _repo.PlayerId || _repo.IsAway(somebody) || somebody.IsDefeated || somebody.Position == null ||
                        !_repo.Regions.TryGetValue(somebody.RegionId ?? "", out RegionRecord region) || !SquareMaps.IsExplored(region, here) ||
                        Mathf.Abs(region.PlaceX - here.PlaceX) > 1 || Mathf.Abs(region.PlaceY - here.PlaceY) > 1) continue;
                    float x = somebody.Position.X, z = somebody.Position.Z;
                    if (region == here)
                    {
                        // Here the scene knows best: where they stand now, and who has no model yet.
                        if (!_spawnedViews.TryGetValue(somebody.Id, out WorldObjectView view) || view == null) continue;
                        x = view.transform.position.x;
                        z = view.transform.position.z;
                    }
                    _map.Markers.Add(new MapMarker { At = MapWindow.WorldOf(region.PlaceX, region.PlaceY, x, z), IsCreature = somebody.Kind == EntityKind.Monster || somebody.IsHostile, IsPlayer = somebody.Kind == EntityKind.Player });
                }
        }

        private void DrawMinimap()
        {
            Rect rect = MinimapRect;
            DrawBox(rect);
            _map.DrawMinimap(Inside(rect), _feedStyle);
        }

        /// <summary>As big as the view allows; its height does not change with the status lines below it.</summary>
        private void DrawLargeMap()
        {
            const float left = 350f, lines = 48f, status = 44f;
            float height = Screen.height - 68f - status - _hudTop, width = Mathf.Min(height - lines, Screen.width - left - 14f);
            var rect = new Rect(Mathf.Round(left + (Screen.width - left - 14f - width) * 0.5f), _hudTop + 6f, width, height);
            DrawBox(rect);
            _map.DrawLarge(Inside(rect), _repo.CurrentRegion, _feedStyle);
        }

        private static Rect Inside(Rect rect) =>
            new Rect(rect.x + MapFrame, rect.y + MapFrame, rect.width - 2f * MapFrame, rect.height - 2f * MapFrame);

        /// <summary>A click there is no click into the world.</summary>
        private bool PointerOverMap(Vector3 mouse) =>
            _activeTab == HudTab.Map || MinimapRect.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
    }
}
