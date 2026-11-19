using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Homebase.Core;

public static class Json
{
    /// <summary>camelCase, for storage and the web API.</summary>
    public static readonly JsonSerializerOptions Web = Make(JsonNamingPolicy.CamelCase);

    /// <summary>snake_case, for the assistant's MCP tools.</summary>
    public static readonly JsonSerializerOptions Tools = Make(JsonNamingPolicy.SnakeCaseLower);

    private static JsonSerializerOptions Make(JsonNamingPolicy policy) => new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = policy,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Web), Web)!;

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Web);

    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Web)!;

    /// <summary>"all_day" → "allDay", "allDay" stays.</summary>
    public static string ToCamel(string key)
    {
        if (!key.Contains('_')) return key.Length > 0 ? char.ToLowerInvariant(key[0]) + key[1..] : key;
        var parts = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts[0].ToLowerInvariant() + string.Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
    }
}

public interface IClock
{
    /// <summary>Current household wall-clock time.</summary>
    DateTime Now { get; }
}

public sealed class SystemClock(Func<TimeZoneInfo> zone) : IClock
{
    public DateTime Now => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone()), DateTimeKind.Unspecified);
}

public sealed class FixedClock(DateTime now) : IClock
{
    public DateTime Now { get; set; } = now;
}

/// <summary>Household time zone helpers for formatting and parsing ISO 8601 times.</summary>
public sealed class HouseholdTime(TimeZoneInfo zone)
{
    public TimeZoneInfo Zone { get; } = zone;

    /// <summary>The household's zone. An unknown ID is an error, never the server's own zone: in the cloud that's UTC,
    /// and every time would quietly shift.</summary>
    public static TimeZoneInfo FindZone(string id) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : throw new StoreException($"Unknown time zone '{id}'.");

    public string Format(DateTime local)
    {
        var offset = Zone.GetUtcOffset(local);
        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    public static string FormatDate(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Accepts "2026-11-15", "2026-11-15T09:00", or with an offset/Z (converted to household time).</summary>
    public DateTime Parse(string text)
    {
        text = text.Trim();
        var hasOffset = text.EndsWith('Z') || text.EndsWith('z') ||
                        (text.Length > 10 && (text.LastIndexOf('+') > 10 || text.LastIndexOf('-') > 10));
        if (hasOffset && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(dto, Zone).DateTime, DateTimeKind.Unspecified);
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        throw new StoreException($"Can't read the date/time '{text}'. Use ISO 8601, e.g. 2026-11-15T09:00.");
    }

    public DateTime Parse(JsonNode? node, string name) =>
        node is null ? throw new StoreException($"'{name}' is required.") : Parse(node.GetValue<string>());
}
