using System.IO;
using System.Linq;
using System.Reflection;
using Timing;
using Webb.Api;
using Xunit;

namespace UI.Tests
{
    [Collection("Sandbox")]
    public class CorrectionHistoryTests
    {
        [Fact]
        public void StorageFailureDoesNotBlockLocalOrMarshalEdits()
        {
            using var demo = new SandboxEvent();
            using var api = new RestApi(demo.Manager, null, null, () => demo.Root);
            var manager = demo.Manager.RaceManager;
            var race = manager.GetRaces(r => r.Ended).First();
            var lap = race.Laps.First(l => l.Number > 0);
            string folder = Path.Combine(demo.Root, "Discarded");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Corrections"), "blocked");

            manager.SetLapValidity(lap, false);
            Assert.False(lap.Detection.Valid);
            Assert.Equal(2, api.HistoryErrors);

            var timer = manager.TimingSystemManager.AllSystems.OfType<DummyTimingSystem>().First();
            var receive = (MarshallEventDelegate)typeof(DummyTimingSystem).GetField("OnMarshallEvent",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(timer);
            var laps = race.GetLaps(l => l.Pilot == lap.Pilot).OrderBy(l => l.End)
                .Select(l => new MarshalLap { RaceTime = l.EndRaceTime, Valid = true }).ToArray();
            receive(timer, new MarshalData { RaceID = race.ID, PilotID = lap.Pilot.ID, Laps = laps });
            Assert.True(lap.Detection.Valid);
            Assert.Equal(4, api.HistoryErrors);
        }
    }
}
