using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>What physics does in the game: the player pushes loose things, is thrown over, lies there and gets up.</summary>
    public sealed partial class EchoCradleGameController
    {
        /// <summary>Metres per second of a landing that throws the player over; a normal jump lands with 7, this is a fall of about 4 m.</summary>
        private const float HardLanding = 13f;
        private const float LeastDownSeconds = 1.3f, MostDownSeconds = 6f, KnockoutDelaySeconds = 0.35f;

        private PlayerPush _push;
        private CharacterRagdoll _ragdoll;
        private float _downSince, _knockAt, _lyingSince;
        private Vector3 _lyingAt;
        private int _knockoutsSeen;
        private WorldRepository _knockoutsOf;
        private bool _looseUnsaved;
        private float _storeLooseAt;

        /// <summary>Kilograms the player can push.</summary>
        public float PlayerStrength => ProgressionKernel.PushStrength(_repo?.Player, _repo?.Manifest);

        private PlayerPush Push => _push ??= new PlayerPush();

        /// <summary>The player lies on the ground or is just getting up: no walking, no jumping.</summary>
        public bool PlayerDown => _ragdoll != null && (_ragdoll.IsDown || _ragdoll.IsRising);
        /// <summary>The body of the player while it lies there (play-tests).</summary>
        public CharacterRagdoll PlayerRagdoll => _ragdoll;
        /// <summary>The loose things of the current place, or null (play-tests).</summary>
        public LooseThings CurrentLooseThings => CurrentShownPlace?.Loose;

        private ShownPlace CurrentShownPlace => _repo?.CurrentRegion is RegionRecord here && _places.TryGetValue((here.PlaceX, here.PlaceY), out ShownPlace place) ? place : null;

        private void FixedUpdate()
        {
            if (_phase != GamePhase.Exploring || _repo == null || _playerObject == null) return;
            Vector3 feet = _playerObject.transform.position;
            Push.Strength = PlayerStrength;
            Push.Follow(feet, !PlayerDown);
            if (PlayerDown)
            {
                if (_ragdoll.IsDown) LooseThing.WakeAround(new Bounds(_ragdoll.Hips, Vector3.one * 1.2f), 0f, Push.Strength);
            }
            else
            {
                LooseThing hit = Push.Hit(feet);
                if (hit != null) KnockDown(hit.Body.linearVelocity * Mathf.Min(1f, hit.Body.mass / 75f));
            }
            MoveSolidBodies();
            bool settled = false;
            foreach (ShownPlace place in _places.Values) settled |= place.Loose != null && place.Loose.Step(Time.fixedDeltaTime);
            if (!settled && Time.time < _storeLooseAt) return;
            _storeLooseAt = Time.time + 1f;
            foreach (ShownPlace place in _places.Values) StoreLoose(place);
        }

        /// <summary>Where the pushed things are goes into the world, and with the next save to disk.</summary>
        private void StoreLoose(ShownPlace place)
        {
            if (place.Loose == null || _repo == null) return;
            bool any = false;
            foreach (LooseThing thing in place.Loose.All) any |= thing != null && thing.WasMoved;
            if (!any) return;
            lock (_repo.SyncRoot) place.Loose.Store();
            _looseUnsaved = true;
        }

        private void OnApplicationQuit()
        {
            if (!_looseUnsaved || _repo == null || _phase != GamePhase.Exploring || _automated) return;
            try { _repo.SaveToDisk(); }
            catch (Exception error) { Debug.LogWarning("Not saved while closing: " + error.Message); }
        }

        /// <summary>Throws the player over. False when that is not possible now.</summary>
        public bool KnockDown(Vector3 velocity)
        {
            if (_phase != GamePhase.Exploring || _playerObject == null || PlayerDown || _playerMotion == null) return false;
            if (!_playerMotion.TryGetComponent(out _ragdoll)) _ragdoll = _playerMotion.gameObject.AddComponent<CharacterRagdoll>();
            _playerSquash.Step(null, 0f); // Limbs need a body in its own shape.
            Push.Follow(_playerObject.transform.position, false);
            if (!_ragdoll.Fall(velocity)) return false;
            _jumpOffset = _jumpVelocity = 0f;
            _jumped = false;
            _downSince = Time.time;
            return true;
        }

        private void UpdatePlayerDown()
        {
            int knockouts = _repo.KnockoutsOf(_repo.PlayerId);
            if (_knockoutsOf != _repo) (_knockoutsOf, _knockoutsSeen) = (_repo, knockouts);
            if (_knockoutsSeen != knockouts)
            {
                _knockoutsSeen = knockouts;
                _knockAt = Time.time + KnockoutDelaySeconds;
            }
            if (_knockAt > 0f && Time.time >= _knockAt && _playerObject != null)
            {
                _knockAt = 0f;
                KnockDown(_playerObject.transform.forward * -2.5f + Vector3.up);
            }
            if (_ragdoll == null || !_ragdoll.IsDown) return;
            float lying = Time.time - _downSince;
            if ((_ragdoll.Hips - _lyingAt).sqrMagnitude > 0.04f * 0.04f) (_lyingAt, _lyingSince) = (_ragdoll.Hips, Time.time);
            if (lying < LeastDownSeconds || lying < MostDownSeconds && Time.time - _lyingSince < 0.5f) return;
            _ragdoll.Rise(StandWhereTheBodyLies);
        }

        private void StandWhereTheBodyLies()
        {
            const float edge = Place * 0.5f - 0.5f;
            Vector3 from = _playerObject.transform.position, to = _ragdoll.Hips;
            to.x = Mathf.Clamp(to.x, -edge, edge);
            to.z = Mathf.Clamp(to.z, -edge, edge);
            float height = Mathf.Max(to.y, CurrentGround.HeightAt(to.x, to.z));
            // Lying against a wall: back towards where the player stood, until there is room to stand.
            for (int i = 0; i <= 10; i++)
            {
                Vector3 at = Vector3.Lerp(to, from, i / 10f);
                _groundY = Mathf.Lerp(height, from.y, i / 10f);
                _playerObject.transform.position = at;
                if (!TouchesStructure(at)) break;
            }
            StandOnGround();
            _jumpOffset = _jumpVelocity = 0f;
            Vector3 stand = _playerObject.transform.position;
            stand.y = _groundY;
            _playerObject.transform.position = stand;
            StorePlayerPosition(stand);
        }

        /// <summary>What the camera follows: the body while it lies there.</summary>
        private Vector3 PlayerFocus => _ragdoll != null && _ragdoll.IsDown ? _ragdoll.Hips - Vector3.up * 0.6f
            : _playerObject.transform.position - Vector3.up * (_jumpOffset * 0.5f);
    }
}
