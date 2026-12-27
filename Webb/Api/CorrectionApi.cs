using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RaceLib;
using System;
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
            public Guid? ActorId;
            public string Actor;
            public string AuthVia;
            public string Reason;
        }

        [ThreadStatic] private static CorrectionEditor editor;

        private static object RunEventHandler(ApiRoute route, ApiRequest request)
        {
            var previous = editor;
            try
            {
                var caller = request.Caller;
                var user = caller.Via == "session" || caller.Via == "key" ? caller.User : null;
                editor = route.Writes ? new CorrectionEditor
                {
                    AuthVia = caller.Via, ActorId = user?.Id,
                    Actor = user != null && SafeCorrectionText(user.Name) ? user.Name : null
                } : null;
                return route.Handler(request);
            }
            finally { editor = previous; }
        }

        private static bool SafeCorrectionText(string text)
        {
            return !string.IsNullOrWhiteSpace(text) && text.Length <= 240 &&
                !Regex.IsMatch(text, @"[\p{Cc}\p{Zl}\p{Zp}\u202A-\u202E\u2066-\u2069]") &&
                !Regex.IsMatch(text, @"ft[sk]_[A-Za-z0-9_-]{6,}|\bBearer\s+|\b(?:password|api[-_ ]?key|token)\s*[:=]",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                !ApiAuth.ConfiguredTokens().Any(token => text.Contains(token));
        }

        private static T CorrectionBody<T>(ApiRequest request) where T : new()
        {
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

        private void SaveCorrection(Race race, string operation, Guid correctionId, string phase)
        {
            string root = attemptDirectory?.Invoke();
            if (root == null) return;
            if (race.Event?.ID != eventManager.EventId)
                throw ApiException.Conflict("the edited race belongs to another event");

            // This subtree is already excluded from unauthenticated static files.
            var author = operation == "marshal" ? null : editor;
            var item = new CorrectionSnapshotDto
            {
                EventId = eventManager.EventId, SnapshotId = Guid.NewGuid(), Saved = DateTime.UtcNow,
                Operation = operation, CorrectionId = correctionId, Phase = phase,
                Source = operation == "marshal" ? "marshal" : author == null ? "local" : "rest",
                ActorId = author?.ActorId, Actor = author?.Actor, AuthVia = author?.AuthVia, Reason = author?.Reason,
                Race = ToDto(race), Detections = Detections(race, null)
            };
            WriteSnapshot(Path.Combine(root, "Discarded", "Corrections"), item);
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
                if (item?.EventId != eventManager.EventId || item.Race == null || item.CorrectionId == Guid.Empty ||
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
