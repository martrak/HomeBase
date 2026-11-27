using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homebase.Core;

/// <summary>
/// Turns the assistant's loosely-typed JSON (snake_case, names or aliases instead of IDs, ISO times with
/// offsets, place names) into store objects, with explicit errors when something can't be resolved.
/// </summary>
public sealed class DraftReader(CalendarStore store)
{
    private readonly HouseholdTime _time = store.Time;
    private readonly IReadOnlyList<Member> _members = store.Members;
    private readonly IReadOnlyList<Place> _places = store.Places;

    public HouseholdTime Time => _time;

    public string ResolveMember(string token)
    {
        var t = token.Trim();
        var m = _members.FirstOrDefault(x => x.Id == t)
                ?? _members.FirstOrDefault(x => string.Equals(x.Name, t, StringComparison.OrdinalIgnoreCase))
                ?? _members.FirstOrDefault(x => x.Aliases.Any(a => string.Equals(a, t, StringComparison.OrdinalIgnoreCase)));
        if (m is not null) return m.Id;
        var known = string.Join(", ", _members.Select(x => $"{x.Name} ({x.Id})"));
        throw new StoreException($"unknown member '{token}'. Known members: {(known.Length > 0 ? known : "none yet")}. Ask the user, or propose_member to add them.");
    }

    public List<string> ResolveMembers(JsonNode? node) =>
        node switch
        {
            null => [],
            JsonArray arr => arr.Where(n => n is not null).Select(n => ResolveMember(n!.GetValue<string>())).Distinct().ToList(),
            JsonValue v => [ResolveMember(v.GetValue<string>())],
            _ => throw new StoreException("members must be a list of member IDs or names."),
        };

    public string? ResolvePlace(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var t = token.Trim();
        return (_places.FirstOrDefault(p => p.Id == t) ?? _places.FirstOrDefault(p => string.Equals(p.Name, t, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    public string RequirePlace(string token) =>
        ResolvePlace(token) ?? throw new StoreException($"Unknown place '{token}'. Known places: {string.Join(", ", _places.Select(p => $"{p.Name} ({p.Id})"))}.");

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o[key]?.ToString();
    private static bool? Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    private static int? Int(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : o[key] is JsonValue d && d.TryGetValue<double>(out var dd) ? (int)dd : null;

    private static T? Enum<T>(JsonObject o, string key) where T : struct, System.Enum
    {
        var s = Str(o, key);
        if (string.IsNullOrWhiteSpace(s)) return null;
        var norm = s.Replace("_", "").Replace("-", "");
        return System.Enum.TryParse<T>(norm, ignoreCase: true, out var v) ? v : throw new StoreException($"Bad {key} '{s}'. Allowed: {string.Join(", ", System.Enum.GetNames<T>().Select(n => JsonNamingPolicy.SnakeCaseLower.ConvertName(n)))}.");
    }

    /// <summary>Reads a full event draft.</summary>
    public CalendarEvent ReadEvent(JsonObject d)
    {
        var e = new CalendarEvent
        {
            Title = Str(d, "title") ?? "",
            Members = ResolveMembers(d["members"]),
            AllDay = Bool(d, "all_day") ?? false,
            Recurrence = Str(d, "recurrence"),
            TravelIn = Int(d, "travel_in"),
            TravelOut = Int(d, "travel_out"),
            Kind = Enum<EventKind>(d, "kind") ?? EventKind.Normal,
            Supervised = Bool(d, "supervised") ?? false,
            KidsAlong = Bool(d, "kids_along") ?? false,
            Transport = Enum<Transport>(d, "transport"),
            TransportNote = Str(d, "transport_note"),
            Notes = Str(d, "notes"),
            FollowUp = Str(d, "follow_up") is { Length: > 0 } f ? f.Trim() : null,
            Category = Str(d, "category"),
            Important = Bool(d, "important") ?? false,
            InFeed = Bool(d, "in_feed"),
            Source = Str(d, "source") is { } src ? (src.StartsWith("import") ? src : "assistant") : "assistant",
            SourceRef = Str(d, "source_ref"),
        };
        if (d["remind_minutes"] is JsonArray r) e.RemindMinutes = r.Select(n => n!.GetValue<int>()).ToList();
        if (d["checklist"] is { } list) e.Checklist = ReadChecklist(list);
        e.Start = _time.Parse(d["start"], "start");
        if (d["end"] is not null) e.End = _time.Parse(d["end"], "end");
        else if (Int(d, "duration_minutes") is int mins) e.End = e.Start.AddMinutes(mins);
        else e.End = e.AllDay ? e.Start.Date.AddDays(1) : e.Start.AddHours(1);
        ReadLocation(d, e);
        if (Str(d, "driver_out") is { } dout) e.DriverOut = ResolveMember(dout);
        if (Str(d, "driver_back") is { } dback) e.DriverBack = ResolveMember(dback);
        if (e.AllDay)
            e.Busy = Bool(d, "busy") ?? throw new StoreException(BusyRequired);
        return e;
    }

    public const string BusyRequired =
        "all-day events need busy: true if the members are out or unavailable all day (a trip, a show in another city, 'Grandma away'), " +
        "false if it's only a marker and they're around as usual. Don't infer it from the location: if the user hasn't said, ask them and wait. " +
        "A day off from work or school is propose_holiday, not an event.";

    private void ReadLocation(JsonObject d, CalendarEvent e)
    {
        var placeId = Str(d, "place_id");
        var location = Str(d, "location");
        var address = Str(d, "address");
        if (placeId is not null) e.PlaceId = RequirePlace(placeId);
        else if (location is not null)
        {
            e.PlaceId = ResolvePlace(location);
            if (e.PlaceId is null) e.Address = location;
        }
        if (address is not null) e.Address = address;
    }

    /// <summary>A checklist: [{ text, leg?, id? }], or plain strings (taken as "out" items).</summary>
    private static List<ChecklistItem> ReadChecklist(JsonNode node)
    {
        if (node is not JsonArray items) throw new StoreException("checklist must be a list of { text, leg }.");
        return items.Select(n => n switch
        {
            JsonValue v when v.TryGetValue<string>(out var text) => new ChecklistItem { Text = text },
            JsonObject o => new ChecklistItem { Text = Str(o, "text") ?? "", Leg = Str(o, "leg") ?? ChecklistItem.Out, Id = Str(o, "id") ?? "" },
            _ => throw new StoreException("checklist items are { text, leg }."),
        }).ToList();
    }

    /// <summary>Reads a change set into a camelCase patch the store can apply.</summary>
    public JsonObject ReadChanges(JsonObject changes)
    {
        var patch = new JsonObject();
        foreach (var (rawKey, value) in changes)
        {
            var key = rawKey.ToLowerInvariant();
            switch (key)
            {
                case "members":
                    patch["members"] = new JsonArray(ResolveMembers(value).Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());
                    break;
                case "start":
                case "end":
                    patch[key] = value is null ? null : JsonValue.Create(_time.Parse(value.GetValue<string>()).ToString("yyyy-MM-dd'T'HH:mm:ss"));
                    break;
                case "location":
                    {
                        var loc = value?.GetValue<string>();
                        var pid = ResolvePlace(loc);
                        patch["placeId"] = pid;
                        patch["address"] = pid is null ? loc : null;
                        break;
                    }
                case "place_id":
                    patch["placeId"] = value is null ? null : RequirePlace(value.GetValue<string>());
                    break;
                case "driver_out":
                case "driver_back":
                    patch[Json.ToCamel(key)] = value is null ? null : ResolveMember(value.GetValue<string>());
                    break;
                case "checklist":
                    patch["checklist"] = JsonSerializer.SerializeToNode(value is null ? [] : ReadChecklist(value), Json.Web);
                    break;
                case "kind":
                case "transport":
                    patch[key] = value is null ? null : JsonValue.Create(JsonNamingPolicy.SnakeCaseLower.ConvertName(value.GetValue<string>().Replace("-", "_")));
                    break;
                case "title": case "all_day": case "busy": case "recurrence": case "travel_in": case "travel_out": case "supervised":
                case "kids_along": case "transport_note": case "notes": case "follow_up": case "category": case "important": case "remind_minutes": case "address": case "in_feed":
                    patch[Json.ToCamel(key)] = value?.DeepClone();
                    break;
                default:
                    throw new StoreException($"Can't change '{rawKey}'.");
            }
        }
        if (patch["allDay"] is JsonValue ad && ad.TryGetValue<bool>(out var allDay) && allDay && patch["busy"] is null)
            throw new StoreException("Making an event all-day: " + BusyRequired);
        return patch;
    }

    public Member ReadMember(JsonObject d)
    {
        var m = new Member
        {
            Name = Str(d, "name") ?? "",
            Role = Enum<Role>(d, "role") ?? throw new StoreException("role is required: adult, child, caregiver or friend. Ask the user if it isn't clear."),
            CanDrive = Bool(d, "can_drive") ?? false,
            CanStayAlone = Bool(d, "can_stay_alone") ?? false,
            Color = Str(d, "color") ?? PickColor(),
        };
        if (d["aliases"] is JsonArray a) m.Aliases = a.Select(n => n!.GetValue<string>()).ToList();
        if (Str(d, "birthday") is { } b)
            m.Birthday = DateOnly.TryParse(b, System.Globalization.CultureInfo.InvariantCulture, out var bd) ? bd : throw new StoreException("birthday must be YYYY-MM-DD.");
        return m;
    }

    public static readonly string[] Palette = ["#2457d6", "#e0343f", "#12a06d", "#f08c00", "#8a4fd8", "#0f9fb0", "#e0527d", "#6a9a12", "#b5651d", "#4f5bd5"];

    private string PickColor() => Palette.FirstOrDefault(c => _members.All(m => !string.Equals(m.Color, c, StringComparison.OrdinalIgnoreCase))) ?? Palette[_members.Count % Palette.Length];

    public (DateTime From, DateTime To) ReadRange(JsonObject args, int defaultDays = 7)
    {
        var from = args["from"] is { } f ? _time.Parse(f.GetValue<string>()) : store.Clock.Now.Date;
        var to = args["to"] is { } t ? _time.Parse(t.GetValue<string>()) : from.AddDays(defaultDays);
        // A date-only "to" means through the end of that day.
        if (args["to"] is { } tt && tt.GetValue<string>().Trim().Length <= 10) to = to.AddDays(1);
        if (to <= from) throw new StoreException("invalid range: 'to' must be after 'from'.");
        if ((to - from).TotalDays > 400) throw new StoreException("invalid range: at most 400 days at a time.");
        return (from, to);
    }
}
