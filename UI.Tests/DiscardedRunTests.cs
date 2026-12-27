using System.IO;
using Webb.Api;
using Xunit;

namespace UI.Tests
{
    [Collection("Sandbox")]
    public class DiscardedRunTests
    {
        [Fact]
        public void StorageFailureDoesNotBlockLocalResetOrRemoval()
        {
            using var demo = new SandboxEvent();
            using var api = new RestApi(demo.Manager, null, null, () => demo.Root);
            var manager = demo.Manager.RaceManager;
            var races = manager.GetRaces(r => r.Ended);
            string folder = Path.Combine(demo.Root, "Discarded");
            Directory.CreateDirectory(folder);
            Assert.True(manager.RecordAttempts());
            Directory.Delete(folder);
            File.WriteAllText(folder, "blocked");

            manager.ResetRace(races[0]);
            Assert.Empty(races[0].Detections);
            Assert.Equal(1, api.HistoryErrors);
            manager.RemoveRace(races[1], false);
            Assert.DoesNotContain(races[1], manager.GetRaces(r => r.Valid));
            Assert.Equal(2, api.HistoryErrors);
        }
    }
}
