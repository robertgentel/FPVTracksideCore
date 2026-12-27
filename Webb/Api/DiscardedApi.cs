using Newtonsoft.Json;
using RaceLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Webb.Api
{
    [Doc("Turn on history for the open event.")]
    public class EnableHistoryRequest
    {
        [Doc("Expected open event ID from the API root.", Required = true)] public Guid EventId { get; set; }
    }

    [Doc("History setting for this event.")]
    public class EventHistoryDto
    {
        [Doc("Event to which this setting applies.")] public Guid EventId { get; set; }
        [Doc("Capture resets and corrections from now on.")] public bool HistoryEnabled { get; set; }
        [Doc("A race had started before capture was enabled. Earlier changes are missing.")] public bool HistoryStartedLate { get; set; }
    }

    public class DiscardedRaceDto
    {
        [Doc("Event containing the race.")] public Guid EventId { get; set; }
        [Doc("Unique ID of this observation.")] public Guid SnapshotId { get; set; }
        [Doc("Time the snapshot was taken.")] public DateTime Saved { get; set; }
        [Doc("Operation that triggered capture.")] public string Operation { get; set; }
        [Doc("Race as observed at capture time.")] public RaceDto Race { get; set; }
        [Doc("All crossings, including invalid detections.")] public List<DetectionDto> Detections { get; set; }
    }

    public partial class RestApi
    {
        private Guid recordingEvent;
        private int historyErrors;
        public int HistoryErrors => Volatile.Read(ref historyErrors);

        // Only synchronous API writes may refuse an operation on storage failure.
        [ThreadStatic] private static RestApi writingApi;

        private object RunEventHandler(ApiRoute route, ApiRequest request)
        {
            if (!route.Writes) return route.Handler(request);
            var previous = writingApi;
            try
            {
                writingApi = this;
                return route.Handler(request);
            }
            finally { writingApi = previous; }
        }

        private void CaptureHistory(Action capture, bool refuseOnFailure)
        {
            try { capture(); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref historyErrors);
                try { Tools.Logger.RaceLog.LogException(this, "Race history unavailable", ex); }
                catch { /* Logging may use the same full disk. */ }
                if (refuseOnFailure) throw;
            }
        }

        // Only the setting and the late-start warning are persistent. Neither
        // reading the API root nor starting a race opts anyone into history.
        private const string LateMarker = "StartedLate";
        private Guid lateHistoryEvent;

        private bool HistoryStartedLate()
        {
            var id = eventManager.EventId;
            if (id == Guid.Empty || !HistoryEnabled()) return false;
            if (lateHistoryEvent == id) return true;
            string root = attemptDirectory?.Invoke();
            if (root == null || !File.Exists(Path.Combine(root, "Discarded", LateMarker))) return false;
            lateHistoryEvent = id;
            return true;
        }

        private object EnableHistory(ApiRequest request)
        {
            var expected = request.BodyAs<EnableHistoryRequest>().EventId;
            if (expected == Guid.Empty) throw ApiException.BadRequest("eventId is required");
            if (expected != eventManager.EventId) throw ApiException.Conflict("the open event changed");
            string root = attemptDirectory?.Invoke();
            if (!Directory.Exists(root)) throw ApiException.Conflict("race history storage unavailable");
            string folder = Path.Combine(root, "Discarded");

            // The normal event handler runs on the UI thread. Publish the
            // directory and warning together so an interrupted enable can be
            // retried without losing the warning or moving existing snapshots.
            if (!Directory.Exists(folder))
            {
                if (File.Exists(folder)) throw ApiException.Conflict("race history storage unavailable");
                bool late = HistoryStartedLate() || RaceManager.GetRaces(r => r.Started ||
                    r.AttemptNumber > 0 || r.StartedBeforeReset).Any();
                string pending = Path.Combine(root, ".history-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(pending);
                    if (late)
                    {
                        using (var marker = new FileStream(Path.Combine(pending, LateMarker), FileMode.CreateNew, FileAccess.Write))
                        {
                            marker.WriteByte(1);
                            marker.Flush(true);
                        }
                    }
                    Directory.Move(pending, folder);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    try { File.Delete(Path.Combine(pending, LateMarker)); Directory.Delete(pending); }
                    catch (Exception cleanup) when (cleanup is IOException || cleanup is UnauthorizedAccessException) { }
                    throw ApiException.Conflict("race history storage unavailable");
                }
            }
            if (!JournalPathAvailable(folder)) throw ApiException.Conflict("race history storage unavailable");
            recordingEvent = expected;
            return new EventHistoryDto { EventId = expected, HistoryEnabled = true, HistoryStartedLate = HistoryStartedLate() };
        }

        // Guarded transfers create the private folder before adding any heats.
        // A standalone operator can enable it from the API. Once
        // active, a storage failure must not silently turn off capture.
        private bool HistoryEnabled()
        {
            Guid id = eventManager.EventId;
            if (id == Guid.Empty) return false;
            if (id == recordingEvent) return true;
            string root = attemptDirectory?.Invoke();
            if (root == null) return false;
            string folder = Path.Combine(root, "Discarded");
            if (!Directory.Exists(folder) && !File.Exists(folder)) return false;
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
            CaptureHistory(() => CaptureDiscarded(race, operation), writingApi == this);
        }

        private void CaptureDiscarded(Race race, string operation)
        {
            string root = attemptDirectory?.Invoke();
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
            string temp = path + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(ApiJson.Serialize(snapshot));
                    writer.Flush();
                    stream.Flush(true);
                }
                File.Move(temp, path);
            }
            catch
            {
                try { File.Delete(temp); }
                catch { /* Preserve the original storage error. */ }
                throw;
            }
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
