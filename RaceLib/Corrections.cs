using System;

namespace RaceLib
{
    public partial class RaceManager
    {
        // Only explicit edits to finished races enter the journal. No disk I/O
        // from incoming live crossings. A marshal edit can remove, replace and
        // revalidate many laps. Observe the whole command as one correction.
        public event Action<Race, string, Guid, string> CorrectionBoundary;

        [ThreadStatic]
        private static Correction activeCorrection;

        public IDisposable BeginCorrection(Race race, string operation)
        {
            var observe = CorrectionBoundary;
            if (observe == null || race == null || !race.Ended || activeCorrection?.Race == race ||
                RecordAttempts?.Invoke() != true)
                return null;
            return new Correction(race, operation, observe);
        }

        private sealed class Correction : IDisposable
        {
            private readonly Correction previous;
            private readonly Action after;
            public Race Race { get; }

            public Correction(Race race, string operation, Action<Race, string, Guid, string> observe)
            {
                Guid id = Guid.NewGuid();
                observe(race, operation, id, "before");
                Race = race;
                previous = activeCorrection;
                activeCorrection = this;
                after = () => observe(race, operation, id, "after");
            }

            public void Dispose()
            {
                if (activeCorrection != this) return;
                activeCorrection = previous;
                // Captures observed state even on exceptions. Not a receipt.
                after();
            }
        }
    }
}
