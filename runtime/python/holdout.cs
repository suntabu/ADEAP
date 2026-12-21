using NUnit.Framework;
using UnityEngine;
namespace AdeapUnityCooldown.Tests
{
    public class AdditionalChecks
    {
        [Test]
        public void RejectionDoesNotMoveExpiry()
        {
            var go = new GameObject();
            try
            {
                var c = go.AddComponent<InteractionCooldown>();
                c.CooldownSeconds = 1.25f;
                Assert.True(c.TryInteract(40.125));
                Assert.False(c.TryInteract(41.374999));
                Assert.True(c.TryInteract(41.375));
                Assert.False(c.TryInteract(41.375));
                Assert.True(c.TryInteract(42.625));
            }
            finally { Object.DestroyImmediate(go); }
        }
    }
}
