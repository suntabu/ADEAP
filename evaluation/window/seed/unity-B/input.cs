using UnityEngine;

namespace AdeapUnityCooldown
{
    public sealed class InteractionCooldown : MonoBehaviour
    {
        [SerializeField]
        private float _cooldownSeconds = 1f;

        private bool _hasInteracted;
        private float _lastInteractionTime;

        public float CooldownSeconds
        {
            get => _cooldownSeconds;
            set => _cooldownSeconds = value;
        }

        public bool TryInteract(double nowSeconds)
        {
            if (_hasInteracted)
            {
                double elapsed = nowSeconds - _lastInteractionTime;
                if (elapsed < _cooldownSeconds)
                {
                    return false;
                }
            }

            _hasInteracted = true;
            _lastInteractionTime = (float)nowSeconds;
            return true;
        }
    }
}