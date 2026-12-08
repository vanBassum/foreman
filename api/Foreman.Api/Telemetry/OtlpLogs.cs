using System.Globalization;
using System.Text.Json;

namespace Foreman.Api.Telemetry;

/// <summary>A log record of an OTLP/JSON export, with its resource's attributes and its own, as text.</summary>
public sealed record OtlpLogRecord(IReadOnlyDictionary<string, string> Resource, IReadOnlyDictionary<string, string> Attributes,
    string? Body, string? EventName, ulong TimeUnixNano);

/// <summary>
/// Reads an OTLP/JSON logs export (ExportLogsServiceRequest, opentelemetry-proto's JSON mapping): resourceLogs →
/// scopeLogs → logRecords. Only simple attribute values are kept; arrays and maps are not needed here.
/// </summary>
public static class OtlpLogs
{
    public static List<OtlpLogRecord> Read(JsonElement export)
    {
        var records = new List<OtlpLogRecord>();
        foreach (var resourceLogs in Array(export, "resourceLogs"))
        {
            var resource = resourceLogs.TryGetProperty("resource", out var r) ? Attributes(r) : new Dictionary<string, string>();
            foreach (var scopeLogs in Array(resourceLogs, "scopeLogs"))
                foreach (var record in Array(scopeLogs, "logRecords"))
                    records.Add(new OtlpLogRecord(
                        resource,
                        Attributes(record),
                        record.TryGetProperty("body", out var body) ? Value(body) : null,
                        record.TryGetProperty("eventName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                        Nanos(record, "timeUnixNano") is > 0 and var time ? time : Nanos(record, "observedTimeUnixNano")));
        }
        return records;
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : [];

    private static Dictionary<string, string> Attributes(JsonElement owner)
    {
        var attributes = new Dictionary<string, string>();
        foreach (var attribute in Array(owner, "attributes"))
        {
            if (!attribute.TryGetProperty("key", out var key) || key.GetString() is not { } k) continue;
            if (attribute.TryGetProperty("value", out var value) && Value(value) is { } v) attributes[k] = v;
        }
        return attributes;
    }

    /// <summary>An AnyValue as text. int64 comes as a string in OTLP/JSON, but a number is taken too.</summary>
    private static string? Value(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in value.EnumerateObject())
            switch (property.Name)
            {
                case "stringValue": return property.Value.GetString();
                case "intValue":
                case "doubleValue":
                    return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText();
                case "boolValue": return property.Value.GetBoolean() ? "true" : "false";
            }
        return null;
    }

    private static ulong Nanos(JsonElement record, string name)
    {
        if (!record.TryGetProperty(name, out var value)) return 0;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var nanos) ? nanos : 0;
    }
}
