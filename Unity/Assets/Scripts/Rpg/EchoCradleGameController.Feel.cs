using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>How it feels to move and to hit: forgiving jumps, bodies that give way, a short stop on a blow, tracks.</summary>
    public sealed partial class EchoCradleGameController
    {
        // A jump still works this long after the edge, and when Space came this long before the landing.
        private const float JumpGraceSeconds = 0.12f;
        private const float BlowSeconds = 0.28f, StopSeconds = 0.07f;

        private readonly Squash _playerSquash = new Squash(), _hitSquash = new Squash();
        private GroundTracks _tracks;
        private float _leftGroundAt = float.NegativeInfinity, _jumpWantedAt = float.NegativeInfinity;
        private bool _jumped;
        private string _blowTarget = "";
        private float _blowAt, _stopUntil;
        private bool _stopped;

        /// <summary>Stands on the ground, or walked over an edge a moment ago.</summary>
        private bool CanJump => _burden != Burden.NoMoving &&
            (!PlayerAirborne || !_jumped && Time.time - _leftGroundAt < JumpGraceSeconds);

        private void AskForJump()
        {
            if (_burden == Burden.NoMoving) SayTooHeavy();
            else _jumpWantedAt = Time.time;
        }

        private void TryWantedJump()
        {
            if (Time.time - _jumpWantedAt <= JumpGraceSeconds && TryJump()) _jumpWantedAt = float.NegativeInfinity;
        }

        private void OnLanded(float speed)
        {
            _jumped = false;
            if (speed > HardLanding && KnockDown(_playerObject.transform.forward * 2f)) return;
            if (speed < 1.5f) return;
            _playerSquash.Push(-speed * 0.12f);
            if (speed > 7f) _tracks?.Impact(_playerObject.transform.position, 0.4f, Time.time);
        }

        /// <summary>The player strikes: the clip plays now, the blow lands a moment later.</summary>
        private void Strike(string targetId, bool hits)
        {
            if (_playerMotion != null) _playerMotion.Trigger(CharacterMotion.Attack);
            _blowTarget = hits ? targetId : "";
            _blowAt = Time.time + BlowSeconds;
        }

        private void UpdateFeel()
        {
            if (_stopped && Time.unscaledTime >= _stopUntil) EndStop();
            if (_playerObject == null) return;
            _tracks ??= new GroundTracks();
            Transform player = _playerObject.transform;
            _tracks.Walk(player.position, player.forward, !PlayerAirborne && !InWater(player.position), Time.time);
            _tracks.BeginWalkers();
            _tracks.Walker(player.position, 0.75f);
            foreach (WorldObjectView view in _spawnedViews.Values)
            {
                if (view == null || view.Kind == WorldObjectKind.Prop || view.Kind == WorldObjectKind.Item || view.EntityId == _repo.PlayerId) continue;
                Vector3 at = view.transform.position;
                if ((at - player.position).sqrMagnitude < 900f) _tracks.Walker(at, 0.75f);
            }
            _tracks.EndWalkers();

            _playerSquash.Step(PlayerDown ? null : player, Time.deltaTime);
            WorldObjectView target = null;
            if (_blowTarget.Length > 0) _spawnedViews.TryGetValue(_blowTarget, out target);
            if (_blowAt > 0f && Time.time >= _blowAt)
            {
                _blowAt = 0f;
                if (target != null)
                {
                    _hitSquash.Push(-1f);
                    _tracks.Impact(target.transform.position, 0.5f, Time.time);
                    _stopped = true;
                    _stopUntil = Time.unscaledTime + StopSeconds;
                    Time.timeScale = 0.02f;
                }
            }
            _hitSquash.Step(target != null ? target.transform : null, Time.deltaTime);
        }

        private void EndStop()
        {
            if (_stopped) Time.timeScale = 1f;
            _stopped = false;
        }

        private bool InWater(Vector3 feet) => CurrentGround != null && CurrentGround.WaterAt(feet.x, feet.z) > feet.y + 0.02f;

        /// <summary>While somebody talks with the player, the world behind them gets soft.</summary>
        private void FocusOnTalk(Vector3 eye)
        {
            float metres = 0f;
            if (InConversation && _activeNpcConversationId.Length > 0 && _spawnedViews.TryGetValue(_activeNpcConversationId, out WorldObjectView view) && view != null)
                metres = Vector3.Distance(eye, view.transform.position);
            _sky?.Look.Focus(metres > 14f ? 0f : metres);
        }

        private void ForgetFeel()
        {
            EndStop();
            _blowTarget = "";
            _blowAt = 0f;
            _tracks?.Dispose();
            _tracks = null;
        }
    }
}
