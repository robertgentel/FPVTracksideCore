using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Webb.Api
{
    public class AppendRequest : MeetingPlanRequest
    {
        [Doc("Stable request GUID required when applying a plan.")] public Guid? RequestId { get; set; }
        [Doc("Token from GET /meeting?guard=true", Required = true)] public string Guard { get; set; }
    }

    public partial class RestApi
    {
        // Calculated only on demand. The guard covers edits from the desktop
        // and Seeder too. Comparison and mutation run on the same UI turn.
        private string Guard(MeetingDto meeting)
        {
            var value = new { meeting, stages = stages.Store.All() };
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(ApiJson.Serialize(value))));
        }

        private void RequireGuard(string guard)
        {
            if (RaceManager.RaceRunning || RaceManager.PreRaceStartDelay || guard != Guard(Snapshot(true)))
                throw ApiException.Conflict("meeting changed or racing in progress; preview again");
        }

        private Guid ExistingPilot(string reference)
        {
            if (!Guid.TryParse(reference, out Guid id) || id == Guid.Empty || !eventManager.Event.Pilots.Any(p => p.ID == id))
                throw ApiException.BadRequest("an event pilot GUID is required");
            return id;
        }

        private object Append(ApiRequest r)
        {
            var plan = r.BodyAs<AppendRequest>();
            if (!plan.DryRun && !plan.RequestId.HasValue)
                throw ApiException.BadRequest("requestId is required to apply a plan");
            if (plan.RequestId.HasValue)
            {
                var previous = ReadAppend(plan.RequestId.Value);
                if (previous != null)
                {
                    // A replay returns historical GUIDs, even after the meeting
                    // guard has moved on. Never apply anything on this path.
                    if (plan.DryRun || previous.Receipt == null || previous.RequestHash != RequestHash(plan))
                        throw ApiException.Conflict("requestId in use or unresolved; inspect the receipt and meeting");
                    return previous.Receipt;
                }
            }
            RequireGuard(plan.Guard);
            if (plan.RemoveMissing || plan.Pilots?.Count > 0 || plan.Rounds == null || plan.Rounds.Count == 0)
                throw ApiException.BadRequest("append only accepts new rounds");
            ValidatePlan(plan);
            foreach (var round in plan.Rounds)
            {
                if (Rounds().Any(existing => existing.ExternalID == round.ExternalId))
                    throw ApiException.Conflict("round already exists");
                if (round.Races == null || round.Races.Count == 0)
                    throw ApiException.BadRequest("empty round");
                foreach (var race in round.Races)
                {
                    if (RaceManager.Races.Any(existing => existing.Valid && existing.ExternalID == race.ExternalId))
                        throw ApiException.Conflict("race already exists");
                    var ids = new HashSet<Guid>();
                    if (race.Pilots == null || race.Pilots.Count == 0)
                        throw ApiException.BadRequest("empty race");
                    foreach (var seat in race.Pilots)
                        if (!ids.Add(ExistingPilot(seat.Pilot)) || ChannelRef(seat.Channel) == null)
                            throw ApiException.BadRequest("distinct event pilots and explicit channels required");
                }
            }
            return AppendOnce(plan);
        }
    }
}
