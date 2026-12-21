using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace AdeapUnityCooldown.Tests
{
    public sealed class InteractionCooldownTests
    {
        private GameObject _gameObject;
        private InteractionCooldown _cooldown;

        [SetUp]
        public void SetUp()
        {
            _gameObject = new GameObject(nameof(InteractionCooldownTests));
            _cooldown = _gameObject.AddComponent<InteractionCooldown>();
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(_gameObject);
        }

        [Test]
        public void AcceptsAfterCooldown()
        {
            const float durationSeconds = 2.5f;
            _cooldown.CooldownSeconds = durationSeconds;
            float configuredSeconds = _cooldown.CooldownSeconds;

            (double atSeconds, bool expected, bool observed, string message) Observe(
                double atSeconds, bool expected, string message)
            {
                return (atSeconds, expected, _cooldown.TryInteract(atSeconds), message);
            }

            // Capture all four observations before assertions can stop a failing test.
            var steps = new[]
            {
                Observe(10, true, "The first interaction should succeed."),
                Observe(12.5, true, "The configured cooldown has expired."),
                Observe(14.99, false, "An accepted interaction starts a new cooldown."),
                Observe(15, true, "The next cooldown has expired.")
            };

            try
            {
                Assert.That(configuredSeconds, Is.EqualTo(durationSeconds), "The component should retain the configured cooldown.");
                var mismatches = steps.Where(step => step.observed != step.expected).Select(step => step.message);
                Assert.That(mismatches.ToArray(), Is.Empty, "The cooldown should follow the four interaction expectations.");
            }
            finally
            {
                var serializedSteps = steps.Select(step => FormattableString.Invariant(
                    $"{{\"atSeconds\":{step.atSeconds:R},\"expected\":{(step.expected ? "true" : "false")},\"observed\":{(step.observed ? "true" : "false")}}}"));
                TestContext.Out.WriteLine(FormattableString.Invariant(
                    $"ADEAP_COOLDOWN_WITNESS_V1 {{\"cooldownSeconds\":{configuredSeconds:R},\"steps\":[{string.Join(",", serializedSteps)}]}}"));
            }
        }

        [Test]
        public void IgnoresDuringCooldown()
        {
            // Rounding the last accepted double to float delays this boundary.
            _cooldown.CooldownSeconds = 1f;
            Assert.That(_cooldown.TryInteract(0.1), Is.True);
            Assert.That(_cooldown.TryInteract(1.1), Is.True, "A fractional start must not delay expiry.");

            _cooldown.CooldownSeconds = 3.75f;
            Assert.That(_cooldown.TryInteract(10), Is.True, "The first interaction should succeed.");
            Assert.That(_cooldown.TryInteract(10), Is.False, "A repeat at the same time should be ignored.");
            Assert.That(_cooldown.TryInteract(13.74), Is.False, "The configured cooldown is still active.");
        }
    }
}
