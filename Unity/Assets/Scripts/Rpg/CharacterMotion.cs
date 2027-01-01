using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Plays the generated clips (Idle / Walk / Run / Jump / Attack, see experiment 0110
    /// animations.json) of an animated character visual. Idle loops by default; the game
    /// sets the gait while the character moves and can fire one-shot clips.
    ///
    /// Generated clips are not cycles (a "walk" starts standing and drifts at the end), so on
    /// creation each clip is sampled once (<see cref="CharacterClipAnalysis"/>): Walk and Run
    /// loop only their steady stretch, cross-fading two copies of the clip at the seam, and
    /// one-shots play only their main burst of motion (a jump lines its apex up with the jump).
    /// Idle is replaced by a seamless version people can see (<see cref="CharacterIdle"/>), and
    /// everybody is at another point of it.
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
        private const float OneShotFadeInSeconds = 0.08f;
        private const float SeamSeconds = 0.15f;
        private const float SampleSeconds = 0.05f;
        private const float BurstPadSeconds = 0.15f;
        private const string SeamCopySuffix = " (seam)";

        /// <summary>Analysis of one clip; shared by every character using the same clip.</summary>
        private sealed class ClipPlan
        {
            public string Name;
            public string SeamCopy;
            public bool Loops;
            public ClipWindow Window;
            public float Apex;
        }

        private static readonly Dictionary<AnimationClip, ClipPlan> Analysed = new Dictionary<AnimationClip, ClipPlan>();

        /// <summary>The visible version of each generated Idle; made here, so destroyed here.</summary>
        private static readonly Dictionary<AnimationClip, AnimationClip> Idles = new Dictionary<AnimationClip, AnimationClip>();

        private readonly Dictionary<string, ClipPlan> _plans = new Dictionary<string, ClipPlan>(StringComparer.Ordinal);
        private Animation _animation;
        private Gait _gait = Gait.Still;
        private string _loop = "";
        private ClipPlan _loopPlan;
        private AnimationState _loopState;
        private AnimationState _oneShot;
        private float _oneShotEnd;
        private float _idlePhase;

        public bool IsAnimated => _animation != null;
        public Gait CurrentGait => _gait;
        /// <summary>The loop clip now playing (Idle, Walk or Run), or empty.</summary>
        public string CurrentLoop => _loop;
        /// <summary>Where the loop clip now is, in seconds.</summary>
        public float LoopTime => _loopState != null ? Mathf.Repeat(_loopState.time, _loopState.length) : 0f;
        /// <summary>A one-shot (Jump, Attack) is playing over the loop.</summary>
        public bool IsPlayingOneShot => _oneShot != null;

        /// <summary>The part of <paramref name="clip"/> that is played (loop stretch or one-shot burst).</summary>
        public bool TryGetWindow(string clip, out ClipWindow window)
        {
            window = default;
            if (!_plans.TryGetValue(clip, out ClipPlan plan)) return false;
            window = plan.Window;
            return true;
        }

        private void Awake()
        {
            _animation = GetComponentInChildren<Animation>(true);
            if (_animation == null) return;
            _animation.playAutomatically = false;
            var states = new List<AnimationState>();
            foreach (AnimationState state in _animation) states.Add(state);
            foreach (AnimationState state in states)
            {
                bool oneShot = state.name == Jump || state.name == Attack;
                state.wrapMode = oneShot ? WrapMode.ClampForever : WrapMode.Loop;
                if (oneShot) state.layer = 1;
            }
            AnalyseClips();
            _idlePhase = CharacterIdle.PhaseOf(transform.parent != null ? transform.parent.name : name);
        }

        private void OnEnable() => PlayLoop(LoopFor(_gait), true);

        private void OnDisable()
        {
            _loopState = null;
            _oneShot = null;
        }

        private void Update()
        {
            if (_animation == null) return;
            if (_loopState != null && _loopPlan != null && _loopPlan.Loops)
            {
                ClipWindow window = _loopPlan.Window;
                float seam = Mathf.Max(window.Start, window.End - SeamSeconds);
                if (_loopState.time >= seam)
                {
                    // Hand over to the other copy at the loop start; the seam is cross-faded.
                    string next = _loopState.name == _loopPlan.Name ? _loopPlan.SeamCopy : _loopPlan.Name;
                    AnimationState nextState = _animation[next];
                    if (nextState != null)
                    {
                        float carry = _loopState.time - seam;
                        _animation.CrossFade(next, Mathf.Min(SeamSeconds, window.Length * 0.5f), PlayMode.StopSameLayer);
                        nextState.time = window.Start + carry;
                        _loopState = nextState;
                    }
                }
            }
            if (_oneShot != null && _oneShot.time >= _oneShotEnd)
            {
                _animation.Blend(_oneShot.name, 0f, FadeSeconds);
                _oneShot = null;
            }
        }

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
            ClipWindow window = _plans.TryGetValue(clip, out ClipPlan plan)
                ? plan.Window
                : new ClipWindow(0f, _animation[clip].length);
            PlayOneShot(clip, window);
        }

        /// <summary>Plays the jump clip for a jump that is <paramref name="airSeconds"/> in the air, apex aligned.</summary>
        public void PlayJump(float airSeconds)
        {
            if (!Has(Jump)) return;
            ClipWindow window = _plans.TryGetValue(Jump, out ClipPlan plan)
                ? CharacterClipAnalysis.JumpWindow(plan.Window, plan.Apex, airSeconds)
                : new ClipWindow(0f, _animation[Jump].length);
            PlayOneShot(Jump, window);
        }

        private void PlayOneShot(string clip, ClipWindow window)
        {
            AnimationState state = _animation[clip];
            _animation.CrossFade(clip, OneShotFadeInSeconds, PlayMode.StopSameLayer);
            state.time = window.Start;
            _oneShot = state;
            _oneShotEnd = window.End;
        }

        private static string LoopFor(Gait gait) => gait == Gait.Running ? Run : gait == Gait.Walking ? Walk : Idle;

        private void PlayLoop(string clip, bool immediate)
        {
            if (_animation == null) return;
            if (!Has(clip)) clip = Has(Walk) && clip == Run ? Walk : Idle;
            if (!Has(clip) || (clip == _loop && _loopState != null && _loopState.enabled)) return;
            _loop = clip;
            _plans.TryGetValue(clip, out _loopPlan);
            if (immediate) _animation.Play(clip, PlayMode.StopSameLayer);
            else _animation.CrossFade(clip, FadeSeconds, PlayMode.StopSameLayer);
            _loopState = _animation[clip];
            if (_loopPlan != null && _loopPlan.Loops) _loopState.time = _loopPlan.Window.Start;
            else if (clip == Idle) _loopState.time = Mathf.Repeat(Time.time + _idlePhase * _loopState.length, _loopState.length);
        }

        /// <summary>Samples Walk, Run, Jump and Attack once to find the part of each worth playing.</summary>
        private void AnalyseClips()
        {
            SkinnedMeshRenderer skin = GetComponentInChildren<SkinnedMeshRenderer>(true);
            Transform[] bones = skin != null ? skin.bones : Array.Empty<Transform>();
            Transform hips = bones.Length > 0 && bones[0] != null ? bones[0] : skin != null ? skin.rootBone : null;
            if (Analysed.Count > 64) // forget clips released with their regions
            {
                var released = new List<AnimationClip>();
                foreach (AnimationClip clip in Analysed.Keys)
                    if (clip == null) released.Add(clip);
                foreach (AnimationClip clip in released) Analysed.Remove(clip);
            }
            ShowIdle(bones);
            var log = new System.Text.StringBuilder();
            foreach (string name in new[] { Walk, Run, Jump, Attack })
            {
                AnimationState state = _animation[name];
                if (state == null || state.clip == null) continue;
                bool loops = name == Walk || name == Run;
                if (!Analysed.TryGetValue(state.clip, out ClipPlan plan))
                {
                    plan = Analyse(state.clip, name, loops, bones, hips);
                    Analysed[state.clip] = plan;
                }
                _plans[name] = plan;
                if (loops && plan.Loops && _animation[plan.SeamCopy] == null)
                {
                    _animation.AddClip(state.clip, plan.SeamCopy);
                    _animation[plan.SeamCopy].wrapMode = WrapMode.Loop;
                }
                log.Append(' ').Append(name).Append('=').Append(plan.Window.ToString());
            }
            if (log.Length > 0)
                Debug.Log("CHARACTER_CLIPS '" + (transform.parent != null ? transform.parent.name : name) + "'" + log);
        }

        /// <summary>Plays the visible version of the generated Idle under the same name.</summary>
        private void ShowIdle(Transform[] bones)
        {
            AnimationClip source = Has(Idle) ? _animation[Idle].clip : null;
            if (source == null) return;
            if (!Idles.TryGetValue(source, out AnimationClip idle))
            {
                if (Idles.Count > 64) // forget clips released with their regions
                {
                    var released = new List<AnimationClip>();
                    foreach (AnimationClip clip in Idles.Keys)
                        if (clip == null) released.Add(clip);
                    foreach (AnimationClip clip in released)
                    {
                        if (Idles[clip] != null) Destroy(Idles[clip]);
                        Idles.Remove(clip);
                    }
                }
                idle = CharacterIdle.Build(source, _animation.gameObject, bones);
                Idles[source] = idle;
            }
            if (idle == null) return;
            _animation.RemoveClip(Idle);
            _animation.AddClip(idle, Idle);
            _animation[Idle].wrapMode = WrapMode.Loop;
        }

        private ClipPlan Analyse(AnimationClip clip, string name, bool loops, Transform[] bones, Transform hips)
        {
            // Generated clips key their first frame one step in (0.05 s); at 0 s, and exactly at the
            // end where it wraps, the clip shows a different pose: a fake burst of motion. Sample
            // between the first key and just before the end, and never play those times.
            float first = Mathf.Min(SampleSeconds, clip.length);
            int frames = Mathf.Max(2, Mathf.FloorToInt((clip.length - first - 0.001f) / SampleSeconds) + 1);
            var poses = new Quaternion[frames][];
            var heights = new float[frames];
            GameObject target = _animation.gameObject;
            for (int i = 0; i < frames; i++)
            {
                clip.SampleAnimation(target, first + i * SampleSeconds);
                var pose = new Quaternion[bones.Length];
                for (int b = 0; b < bones.Length; b++)
                    pose[b] = bones[b] != null ? bones[b].localRotation : Quaternion.identity;
                poses[i] = pose;
                heights[i] = hips != null ? transform.InverseTransformPoint(hips.position).y : 0f;
            }
            var plan = new ClipPlan { Name = name, SeamCopy = name + SeamCopySuffix, Loops = loops };
            ClipWindow window;
            if (loops)
            {
                window = CharacterClipAnalysis.FindLoop(poses, heights, SampleSeconds);
                plan.Loops = window.Length >= CharacterClipAnalysis.MinLoopSeconds;
            }
            else
            {
                window = CharacterClipAnalysis.FindBurst(poses, SampleSeconds, BurstPadSeconds);
                plan.Apex = first + CharacterClipAnalysis.FindApex(heights, window, SampleSeconds);
            }
            plan.Window = new ClipWindow(first + window.Start, first + window.End);
            return plan;
        }
    }
}
