using System.Security.Cryptography;
using System.Text.Json;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Core.Importing;

/// <summary>
/// Produces a stable content fingerprint for the parsed event payload. The
/// document hash alone is not sufficient for an approval contract because a
/// caller could reuse the same source hash with a different event list.
/// </summary>
public static class ImportPayloadFingerprint
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    public static string Compute(IReadOnlyList<ScheduleEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var ordered = events
            .OrderBy(item => item.Id)
            .ThenBy(item => item.ReconciliationKey, StringComparer.Ordinal)
            .ToArray();
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ordered, JsonOptions)));
    }
}
