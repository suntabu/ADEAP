using UnityEngine;

namespace AdeapUnityCooldown
{
    public sealed class InteractionCooldown : MonoBehaviour
    {
        [SerializeField]
        private float _cooldownSeconds = 1f;

        private bool _hasInteracted;

        public float CooldownSeconds
        {
            get => _cooldownSeconds;
            set => _cooldownSeconds = value;
        }

        public bool TryInteract(double nowSeconds)
        {
            if (_hasInteracted)
            {
                return false;
            }

            _hasInteracted = true;
            return true;
        }
    }
}
