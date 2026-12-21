using System.Collections.Generic;
using UnityEngine;

namespace AdeapUnityDeliveryPilot
{
    public sealed class BeatClockRecoverySession : MonoBehaviour
    {
        public RecoverableBeatClock Clock { get; set; }
        public RecoverableBeatCues Cues { get; set; }

        public bool Begin(int trackId, double now, int count, double interval) =>
            Clock.BeginTrack(trackId, now, count, interval) && Cues.Begin(trackId);

        public bool TryDeliver(int trackId, double now, out int beatIndex)
        {
            beatIndex = -1;
            if (!Clock.TryTake(trackId, now, out int due) || !Cues.TryFire(trackId, due))
                return false;

            beatIndex = due;
            return true;
        }

        public bool TryRestoreCheckpoint(double[] clock, int[] cues, double resumeNow)
        {
            if (clock == null || cues == null)
                return false;
            if (clock.Length == 0)
                return cues.Length == 0 && Clock.Restore(clock, resumeNow) && Cues.Restore(cues);
            if (clock.Length != 5 || cues.Length == 0 || clock[0] != cues[0])
                return false;

            var indices = new HashSet<int>();
            int committedPrefix = 0;
            for (int i = 1; i < cues.Length; i++)
            {
                int index = cues[i];
                if (index < 0 || index >= clock[1] || index > clock[2] || !indices.Add(index))
                    return false;
                if (index < clock[2])
                    committedPrefix++;
            }

            if (committedPrefix != clock[2])
                return false;

            double[] prior = Clock.Capture(resumeNow);
            if (!Clock.Restore(clock, resumeNow))
                return false;
            if (Cues.Restore(cues))
                return true;

            Clock.Restore(prior, resumeNow);
            return false;
        }
    }
}
