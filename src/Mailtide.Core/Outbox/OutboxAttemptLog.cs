using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailtide.Core.Outbox;

internal static partial class OutboxAttemptLog
{
    public static string Encode(IReadOnlyList<OutboxAttemptInfo> attempts) =>
        JsonSerializer.Serialize(attempts.Select(ToEntry).ToArray(), AttemptJson.Default.EntryArray);

    public static IReadOnlyList<OutboxAttemptInfo>? Read(string encoded, OutboxItemState persisted)
    {
        Entry[]? entries;
        try
        {
            entries = JsonSerializer.Deserialize(encoded, AttemptJson.Default.EntryArray);
        }
        catch (JsonException)
        {
            return null;
        }
        if (entries is null || !Enum.IsDefined(persisted))
            return null;

        // A store upgraded from before attempt logging starts with []. Its
        // first logged event can be any legal transition from the old row.
        OutboxItemState? previous = null;
        var history = new List<OutboxAttemptInfo>(entries.Length);
        foreach (var entry in entries)
        {
            if (entry is null)
                return null;
            previous = previous is { } state
                ? OutboxStateMachine.Next(state, entry.Kind)
                : FirstState(entry.Kind);
            if (previous is null)
                return null;
            history.Add(new(entry.At, entry.Kind, entry.Error));
        }
        return previous is null || previous == persisted ? history : null;
    }

    private static OutboxItemState? FirstState(OutboxAttemptKind kind)
    {
        if (kind == OutboxAttemptKind.Queued)
            return OutboxItemState.Queued;
        foreach (var state in Enum.GetValues<OutboxItemState>())
            if (OutboxStateMachine.Next(state, kind) is { } next)
                return next;
        return null;
    }

    private static Entry ToEntry(OutboxAttemptInfo attempt) =>
        new() { At = attempt.At, Kind = attempt.Kind, Error = attempt.Error };

    [JsonSerializable(typeof(Entry[]))]
    private sealed partial class AttemptJson : JsonSerializerContext;

    private sealed class Entry
    {
        [JsonRequired]
        public DateTimeOffset At { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter<OutboxAttemptKind>))]
        [JsonRequired]
        public OutboxAttemptKind Kind { get; set; }

        public string? Error { get; set; }
    }
}
