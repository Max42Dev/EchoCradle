using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A body that gives way and springs back: flatter and wider after a landing or a blow, longer when it jumps.</summary>
    public sealed class Squash
    {
        private const float Stiffness = 260f, Damping = 17f, Most = 0.22f;
        private float _value, _speed;
        private Transform _body;
        private Vector3 _scale;

        /// <summary>Change of height now: -0.1 = 10 % flatter.</summary>
        public float Value => _value;

        /// <param name="strength">Below 0 presses the body flat, above 0 stretches it; 1 is strong.</param>
        public void Push(float strength) => _speed += Mathf.Clamp(strength, -1f, 1f) * 3f;

        /// <summary>Call every frame; the body may be another one after a place was rebuilt.</summary>
        public void Step(Transform body, float deltaTime)
        {
            if (body != _body)
            {
                if (_body != null) _body.localScale = _scale;
                _body = body;
                if (body != null) _scale = body.localScale;
            }
            if (body == null || _value == 0f && _speed == 0f) return;
            // Small steps: the spring stays calm at any frame rate.
            for (float left = Mathf.Min(deltaTime, 0.1f); left > 0f; left -= 0.008f)
            {
                float dt = Mathf.Min(left, 0.008f);
                _speed += (-Stiffness * _value - Damping * _speed) * dt;
                _value = Mathf.Clamp(_value + _speed * dt, -Most, Most);
            }
            if (Mathf.Abs(_value) < 0.0005f && Mathf.Abs(_speed) < 0.005f) _value = _speed = 0f;
            float wide = 1f / Mathf.Sqrt(1f + _value); // The body keeps its volume.
            body.localScale = Vector3.Scale(_scale, new Vector3(wide, 1f + _value, wide));
        }
    }
}
