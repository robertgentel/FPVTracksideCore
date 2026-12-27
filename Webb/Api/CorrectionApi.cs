using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RaceLib;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Webb.Api
{
    public class CorrectionSnapshotDto : DiscardedRaceDto
    {
        [Doc("Groups the two observations of one edit.")] public Guid CorrectionId { get; set; }
        [Doc("Observation boundary, not proof of success. A missing after may mean interruption.")] public string Phase { get; set; }
        [Doc("Edit source: rest, local or marshal. Null for legacy evidence.")] public string Source { get; set; }
        [Doc("Authenticated web user ID, when known.")] public Guid? ActorId { get; set; }
        [Doc("Authenticated web user name at the time of the edit, when known.")] public string Actor { get; set; }
        [Doc("REST authentication method, when applicable.")] public string AuthVia { get; set; }
        [Doc("Optional operator explanation.")] public string Reason { get; set; }
    }

    public partial class RestApi
    {
        // Only the synchronous UI-thread write can own a correction. Never pass
        // credentials, the request, or a user object to the history writer.
        private sealed class CorrectionEditor
        {
            public RestApi Api;
            public Guid? ActorId;
            public string Actor;
            public string AuthVia;
            public string Reason;
        }

        [ThreadStatic] private static CorrectionEditor editor;

        private object RunEventHandler(ApiRoute route, ApiRequest request)
        {
            if (!route.Writes || !HistoryEnabled()) return route.Handler(request);
            var previous = editor;
            try
            {
                var caller = request.Caller;
                var user = caller.Via == "session" || caller.Via == "key" ? caller.User : null;
                editor = new CorrectionEditor
                {
                    Api = this, AuthVia = caller.Via, ActorId = user?.Id,
                    Actor = user != null && SafeCorrectionText(user.Name) ? user.Name : null
                };
                return route.Handler(request);
            }
            finally { editor = previous; }
        }

        private static bool SafeCorrectionText(string text)
        {
            return !string.IsNullOrWhiteSpace(text) && text.Length <= 240 &&
                !Regex.IsMatch(text, @"[\p{Cc}\p{Zl}\p{Zp}\u202A-\u202E\u2066-\u2069]") &&
                !Regex.IsMatch(text, @"ft[sk]_|Bearer\s+|\b(?:password|api[-_ ]?key|token)\s*[:=]",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                !ApiAuth.ConfiguredTokens().Any(token => text.Contains(token));
        }

        private static T CorrectionBody<T>(ApiRequest request) where T : new()
        {
            if (editor == null) return request.BodyAs<T>();
            // A number or boolean must not silently become an explanation.
            // Reject ambiguous duplicate properties before touching the race.
            if (string.IsNullOrWhiteSpace(request.Body)) return new T();
            try
            {
                using var reader = new JsonTextReader(new StringReader(request.Body)) { DateParseHandling = DateParseHandling.None };
                var json = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw ApiException.BadRequest("unexpected text after request");
                var fields = json.Properties().Where(p => p.Name.Equals("reason", StringComparison.OrdinalIgnoreCase)).ToList();
                if (fields.Count > 1) throw ApiException.BadRequest("duplicate reason");
                var reason = fields.FirstOrDefault()?.Value;
                if (reason != null && reason.Type != JTokenType.Null)
                {
                    if (reason.Type != JTokenType.String || !SafeCorrectionText((string)reason))
                        throw ApiException.BadRequest("reason must be one line of 1-240 characters without credentials");
                    editor.Reason = ((string)reason).Trim();
                }
                return json.ToObject<T>(ApiJson.Serializer);
            }
            catch (JsonException) { throw ApiException.BadRequest("invalid correction request"); }
        }

        private void DescribeCorrections(Dictionary<string, int> capabilities)
        {
            if (!capabilities.ContainsKey("discardedRaces")) return;
            try
            {
                if (!JournalPathAvailable(Path.Combine(attemptDirectory(), "Discarded", "Corrections"))) return;
                Corrections();
                capabilities["correctionHistory"] = 1;
                capabilities["correctionAttribution"] = 1;
            }
            catch (Exception ex) when (ex is ApiException || ex is IOException ||
                ex is UnauthorizedAccessException || ex is JsonException)
            {
                // Keep both flags off if the evidence cannot be read.
            }
        }

        // Keep the published before file until the edit has actually completed.
        // The timer can deliver a marshal update on a different thread.
        private readonly ConcurrentDictionary<Guid, (string State, string Path)> pendingCorrections = new();

        private void SaveCorrection(Race race, string operation, Guid correctionId, string phase)
        {
            var author = operation != "marshal" && editor?.Api == this ? editor : null;
            CaptureHistory(() => CaptureCorrection(race, operation, correctionId, phase, author),
                phase == "before" && author != null);
        }

        private void CaptureCorrection(Race race, string operation, Guid correctionId, string phase, CorrectionEditor author)
        {
            pendingCorrections.TryRemove(correctionId, out var before);
            string root = attemptDirectory?.Invoke();
            if (root == null || !Directory.Exists(root) || race.Event?.ID != eventManager.EventId)
                throw ApiException.Conflict("the edited race belongs to another event");

            // This subtree is already excluded from unauthenticated static files.
            var item = new CorrectionSnapshotDto
            {
                EventId = eventManager.EventId, SnapshotId = Guid.NewGuid(), Saved = DateTime.UtcNow,
                Operation = operation, CorrectionId = correctionId, Phase = phase,
                Source = operation == "marshal" ? "marshal" : author == null ? "local" : "rest",
                ActorId = author?.ActorId, Actor = author?.Actor, AuthVia = author?.AuthVia, Reason = author?.Reason,
                Race = ToDto(race), Detections = Detections(race, null)
            };
            string dir = Path.Combine(root, "Discarded", "Corrections");
            string state = ApiJson.Serialize(new { item.Race, item.Detections });
            if (phase == "after" && before.State == state)
            {
                if (before.Path != null) File.Delete(before.Path);
                return;
            }

            // A failed local write must not turn an unchanged edit into an orphan after.
            if (phase == "before" && author == null)
                pendingCorrections[correctionId] = (state, null);
            WriteSnapshot(dir, item);
            if (phase == "before")
                pendingCorrections[correctionId] = (state, Path.Combine(dir, item.SnapshotId + ".json"));
        }

        private List<CorrectionSnapshotDto> Corrections()
        {
            var items = new List<CorrectionSnapshotDto>();
            string root = attemptDirectory?.Invoke();
            if (root == null) return items;
            string dir = Path.Combine(root, "Discarded", "Corrections");
            if (!Directory.Exists(dir)) return items;
            foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
            {
                var item = JsonConvert.DeserializeObject<CorrectionSnapshotDto>(File.ReadAllText(file));
                if (item?.EventId != eventManager.EventId || item.Race == null || item.Race.Id == Guid.Empty ||
                    item.Race.Laps == null || item.Race.Results == null || item.Race.Pilots == null ||
                    item.Detections == null || string.IsNullOrWhiteSpace(item.Operation) ||
                    item.CorrectionId == Guid.Empty ||
                    item.SnapshotId.ToString() != Path.GetFileNameWithoutExtension(file) ||
                    (item.Phase != "before" && item.Phase != "after"))
                    throw ApiException.Conflict("invalid correction snapshot");
                items.Add(item);
            }
            return items.OrderBy(item => item.Saved).ThenBy(item => item.Phase == "before" ? 0 : 1)
                .ThenBy(item => item.SnapshotId).ToList();
        }
    }
}
