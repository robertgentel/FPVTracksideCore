using Microsoft.Xna.Framework;
using RaceLib;
using System.Linq;
using UI.Nodes;
using Xunit;

namespace UI.Tests
{
    [Collection("Sandbox")]
    public class LateLapTests
    {
        private sealed class Editor : LapEditorNode
        {
            public Editor(RaceManager manager, Race race, Pilot pilot)
                : base(manager, race, pilot, race.GetLaps(l => l.Pilot == pilot), Color.Red) { }

            public void AddAndSave()
            {
                AddManualLaps(new[] { 3.0 });
                OkButton_OnClick(null);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void LateLapBelongsToTheEditedHeat(bool useEditor)
        {
            using var demo = new SandboxEvent();
            var manager = demo.Manager.RaceManager;
            var selected = manager.CurrentRace;
            var pilot = selected.Pilots.First();
            var race = manager.GetRaces(pilot).Single(r => r.Ended);
            var laps = race.GetLaps(l => l.Pilot == pilot).ToArray();
            var time = laps.Max(l => l.End).AddSeconds(3);

            if (useEditor)
            {
                var settings = ApplicationProfileSettings.Instance;
                var theme = Theme.Current;
                try
                {
                    typeof(ApplicationProfileSettings).GetProperty("Instance").SetValue(null, new ApplicationProfileSettings());
                    typeof(Theme).GetProperty("Current").SetValue(null, new Theme { Shadows = false });
                    foreach (var property in typeof(Theme).GetProperties().Where(p => p.PropertyType == typeof(Tools.ToolColor)))
                        if (property.GetValue(Theme.Current) == null)
                            property.SetValue(Theme.Current, new Tools.ToolColor(50, 50, 50));
                    new Editor(manager, race, pilot).AddAndSave();
                }
                finally
                {
                    typeof(Theme).GetProperty("Current").SetValue(null, theme);
                    typeof(ApplicationProfileSettings).GetProperty("Instance").SetValue(null, settings);
                }
            }
            else
                manager.AddManualLapWithRace(race, pilot, time, manager.GetCurrentLapNumberWithRace(pilot, race) + 1);

            Assert.Same(selected, manager.CurrentRace);
            Assert.Empty(selected.Detections);
            Assert.Equal(laps.Length + 1, race.GetLaps(l => l.Pilot == pilot).Count());
            Assert.Contains(race.Detections, d => d.Pilot == pilot && d.Time == time);
        }
    }
}
