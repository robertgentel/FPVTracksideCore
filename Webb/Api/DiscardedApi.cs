using Newtonsoft.Json;
using RaceLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Webb.Api
{
    public class DiscardedRaceDto
    {
        public Guid EventId { get; set; }
        public Guid SnapshotId { get; set; }
        public DateTime Saved { get; set; }
        public string Operation { get; set; }
        public RaceDto Race { get; set; }
        public List<DetectionDto> Detections { get; set; }
    }

    public partial class RestApi
    {
        private Guid recordingEvent;

        // Guarded transfers create the private folder before adding any heats.
        // A standalone operator can also opt in by creating the folder. Once
        // active, a storage failure must not silently turn off capture.
        private bool HistoryEnabled()
        {
            Guid id = eventManager.EventId;
            if (id == Guid.Empty) return false;
            if (id == recordingEvent) return true;
            string root = attemptDirectory?.Invoke();
            if (root == null || !Directory.Exists(Path.Combine(root, "Discarded"))) return false;
            recordingEvent = id;
            return true;
        }

        private void DescribeDiscarded(Dictionary<string, int> capabilities)
        {
            if (!HistoryEnabled()) return;
            try
            {
                string dir = Path.Combine(attemptDirectory(), "Discarded");
                if (!Directory.Exists(dir) || !JournalPathAvailable(dir)) return;
                Discarded();
                capabilities["discardedRaces"] = 1;
            }
            catch (Exception ex) when (ex is ApiException || ex is IOException ||
                ex is UnauthorizedAccessException || ex is JsonException)
            {
                // Leave the direct history route available for diagnosis.
            }
        }

        // Capture before ResetRace clears detections and before RemoveRace clears
        // points. No I/O on the crossing path. A snapshot records intent, not proof
        // the subsequent reset succeeded (the process could stop in between).
        private void SaveDiscarded(Race race, string operation)
        {
            string root = attemptDirectory?.Invoke();
            if (!HistoryEnabled()) return;
            if (root == null || !Directory.Exists(root) || race.Event?.ID != eventManager.EventId)
                throw ApiException.Conflict("race history storage unavailable");
            var snapshot = new DiscardedRaceDto
            {
                EventId = eventManager.EventId, SnapshotId = Guid.NewGuid(), Saved = DateTime.Now,
                Operation = operation, Race = ToDto(race), Detections = Detections(race, null)
            };
            WriteSnapshot(Path.Combine(root, "Discarded"), snapshot);
        }

        private static void WriteSnapshot(string dir, DiscardedRaceDto snapshot)
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, snapshot.SnapshotId + ".json");
            using (var stream = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(ApiJson.Serialize(snapshot));
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(path + ".tmp", path);
        }

        private List<DiscardedRaceDto> Discarded()
        {
            var items = new List<DiscardedRaceDto>();
            string root = attemptDirectory?.Invoke();
            if (root == null) return items;
            string dir = Path.Combine(root, "Discarded");
            if (!Directory.Exists(dir)) return items;
            foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
            {
                var snapshot = JsonConvert.DeserializeObject<DiscardedRaceDto>(File.ReadAllText(file));
                if (snapshot?.EventId != eventManager.EventId || snapshot.Race == null ||
                    snapshot.SnapshotId.ToString() != Path.GetFileNameWithoutExtension(file) ||
                    snapshot.Detections == null || snapshot.Race.Id == Guid.Empty ||
                    (snapshot.Operation != "reset" && snapshot.Operation != "removed"))
                    throw ApiException.Conflict("invalid discarded race");
                items.Add(snapshot);
            }
            return items.OrderBy(x => x.Saved).ThenBy(x => x.SnapshotId).ToList();
        }
    }
}
