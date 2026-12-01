using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Plays the generated clips (Idle / Walk / Run / Jump / Attack, see experiment 0110
    /// animations.json) of an animated character visual. Idle loops by default; the game
    /// sets the gait while the character moves and can fire one-shot clips.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class CharacterMotion : MonoBehaviour
    {
        public const string Idle = "Idle";
        public const string Walk = "Walk";
        public const string Run = "Run";
        public const string Jump = "Jump";
        public const string Attack = "Attack";

        public enum Gait
        {
            Still,
            Walking,
            Running
        }

        private const float FadeSeconds = 0.2f;

        private Animation _animation;
        private Gait _gait = Gait.Still;
        private string _loop = "";

        public bool IsAnimated => _animation != null;
        public Gait CurrentGait => _gait;

        private void Awake()
        {
            _animation = GetComponentInChildren<Animation>(true);
            if (_animation == null) return;
            _animation.playAutomatically = false;
            foreach (AnimationState state in _animation)
            {
                bool oneShot = state.name == Jump || state.name == Attack;
                state.wrapMode = oneShot ? WrapMode.Once : WrapMode.Loop;
                if (oneShot) state.layer = 1;
            }
        }

        private void OnEnable() => PlayLoop(LoopFor(_gait), true);

        public bool Has(string clip) => _animation != null && _animation[clip] != null;

        public void SetGait(Gait gait)
        {
            if (gait == _gait) return;
            _gait = gait;
            PlayLoop(LoopFor(gait), false);
        }

        /// <summary>Plays a one-shot clip (Jump, Attack) over the current loop.</summary>
        public void Trigger(string clip)
        {
            if (!Has(clip)) return;
            _animation.CrossFade(clip, FadeSeconds, PlayMode.StopSameLayer);
        }

        private static string LoopFor(Gait gait) => gait == Gait.Running ? Run : gait == Gait.Walking ? Walk : Idle;

        private void PlayLoop(string clip, bool immediate)
        {
            if (_animation == null) return;
            if (!Has(clip)) clip = Has(Walk) && clip == Run ? Walk : Idle;
            if (!Has(clip) || (clip == _loop && _animation.IsPlaying(clip))) return;
            _loop = clip;
            if (immediate) _animation.Play(clip, PlayMode.StopSameLayer);
            else _animation.CrossFade(clip, FadeSeconds, PlayMode.StopSameLayer);
        }
    }
}
