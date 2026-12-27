using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Webb.Api
{
    public class AppendReceiptDto
    {
        public Guid EventId { get; set; }
        public Guid RequestId { get; set; }
        [Doc("An interrupted append may have written some races.", Values = new[] { "complete", "uncertain" })]
        public string State { get; set; }
        [Doc("Original result on completion, otherwise null. Check the current grid separately.")]
        public MeetingSyncResultDto Receipt { get; set; }
    }

    public partial class RestApi
    {
        // Diagnostic notifications only. The sandbox can stop its own
        // synthetic event at a precise boundary without timing a network race.
        public event Action<string> AppendCheckpoint;

        private string AppendDirectory()
        {
            string root = attemptDirectory?.Invoke();
            return root == null ? null : Path.Combine(root, "Discarded", "Appends");
        }

        private void DescribeAppend(System.Collections.Generic.Dictionary<string, int> capabilities)
        {
            try
            {
                string dir = AppendDirectory();
                if (dir == null || !JournalPathAvailable(dir)) return;
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                    {
                        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var key) ||
                            ReadAppend(key) == null) return;
                    }
                }
                capabilities["guardedAppend"] = 1;
                capabilities["appendReceipts"] = 1;
            }
            catch (Exception ex) when (ex is ApiException || ex is IOException || ex is UnauthorizedAccessException)
            {
                // The normal receipt route still reports the specific error.
            }
        }

        private sealed class AppendRecord
        {
            public Guid EventId { get; set; }
            public Guid RequestId { get; set; }
            public int Version { get; set; }
            public AppendRequest Request { get; set; }
            public string RequestHash { get; set; }
            public int[] RoundIds { get; set; }
            public int[] RaceIds { get; set; }
            public MeetingSyncResultDto Receipt { get; set; }
        }

        private static string RequestHash(AppendRequest plan)
        {
            string canonical = JsonConvert.SerializeObject(plan, Formatting.None, ApiJson.Settings);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }

        private static bool ValidReservation(AppendRecord record)
        {
            if (record.RoundIds == null || record.RoundIds.Length == 0 || record.RaceIds == null ||
                record.RaceIds.Length == 0 || string.IsNullOrEmpty(record.RequestHash))
                return false;
            // First-generation records retained only the fingerprint and IDs.
            if (record.Version == 0) return record.Request == null;
            var plan = record.Request;
            return record.Version == 1 && plan != null && !plan.DryRun &&
                plan.RequestId == record.RequestId && RequestHash(plan) == record.RequestHash &&
                plan.Rounds != null && plan.Rounds.All(r => r?.Races != null && r.Races.All(h => h != null)) &&
                record.RoundIds.SequenceEqual(plan.Rounds.Select(r => r.ExternalId)) &&
                record.RaceIds.SequenceEqual(plan.Rounds.SelectMany(r => r.Races).Select(h => h.ExternalId));
        }

        private static bool Complete(AppendRecord record)
        {
            var result = record.Receipt;
            if (result == null || result.DryRun || result.Warnings?.Count != 0 || result.Pilots?.Count != 0 ||
                result.Rounds == null || result.Races == null ||
                result.Changed != record.RoundIds.Length + record.RaceIds.Length)
                return false;
            var items = result.Rounds.Concat(result.Races).ToList();
            return items.All(x => x != null && x.Action == "created" && x.Id.GetValueOrDefault() != Guid.Empty) &&
                items.Select(x => x.Id).Distinct().Count() == items.Count &&
                result.Rounds.Select(x => x.ExternalId).SequenceEqual(record.RoundIds) &&
                result.Races.Select(x => x.ExternalId).SequenceEqual(record.RaceIds);
        }

        private AppendRecord ReadAppend(Guid requestId)
        {
            if (requestId == Guid.Empty)
                throw ApiException.BadRequest("requestId must be a non-empty GUID");
            string dir = AppendDirectory();
            if (dir == null)
                throw ApiException.Conflict("no event directory for append receipts");
            string path = Path.Combine(dir, requestId + ".json");
            AppendRecord record;
            try
            {
                record = JsonConvert.DeserializeObject<AppendRecord>(File.ReadAllText(path));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (JsonException) { record = null; }
            if (record == null || record.EventId != eventManager.EventId || record.RequestId != requestId ||
                !ValidReservation(record) ||
                (record.Receipt != null && !Complete(record)))
                throw ApiException.Conflict("invalid append record; inspect the event files");
            return record;
        }

        private object AppendReceipt(ApiRequest r)
        {
            var saved = ReadAppend(r.GuidParam("requestId"));
            if (saved == null)
                throw ApiException.NotFound("append request");
            return new AppendReceiptDto
            {
                EventId = saved.EventId, RequestId = saved.RequestId,
                State = saved.Receipt == null ? "uncertain" : "complete", Receipt = saved.Receipt
            };
        }

        // Flush first, then publish by renaming within the same directory.
        // Reserving a new key must never replace an existing record.
        private static void PublishAppend(string dir, AppendRecord record)
        {
            string path = Path.Combine(dir, record.RequestId + ".json");
            string temp = path + "." + Guid.NewGuid() + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(ApiJson.Serialize(record)));
                stream.Flush(true);
            }
            File.Move(temp, path, record.Receipt != null);
        }

        private MeetingSyncResultDto AppendOnce(AppendRequest plan)
        {
            string dir = AppendDirectory();
            if (dir == null || !Directory.Exists(attemptDirectory()) || !JournalPathAvailable(dir))
                throw ApiException.Conflict("append receipt storage unavailable");
            var record = new AppendRecord
            {
                EventId = eventManager.EventId, RequestId = plan.RequestId.GetValueOrDefault(),
                RoundIds = plan.Rounds.Select(r => r.ExternalId).ToArray(),
                RaceIds = plan.Rounds.SelectMany(r => r.Races).Select(h => h.ExternalId).ToArray()
            };

            // A fresh key must not bypass a reservation, even if someone
            // removed the grid or restored older race files after completion.
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var key))
                        throw ApiException.Conflict("unexpected append record; inspect the event files");
                    var prior = ReadAppend(key);
                    if (prior == null || prior.RoundIds.Intersect(record.RoundIds).Any() ||
                        prior.RaceIds.Intersect(record.RaceIds).Any())
                        throw ApiException.Conflict("an earlier append reserves these external IDs");
                }
            }
            if (plan.DryRun) return ApplyPlan(plan);

            Directory.CreateDirectory(dir);
            record.Version = 1;
            record.Request = plan;
            record.RequestHash = RequestHash(plan);
            PublishAppend(dir, record);
            AppendCheckpoint?.Invoke("reserved");
            // From here on any error leaves the reservation in place. The
            // underlying round and race writes are not a single transaction.
            record.Receipt = ApplyPlan(plan, AppendCheckpoint);
            AppendCheckpoint?.Invoke("applied");
            if (!Complete(record))
                throw ApiException.Conflict("incomplete append; inspect the current meeting");
            PublishAppend(dir, record);
            AppendCheckpoint?.Invoke("complete");
            return record.Receipt;
        }
    }
}
