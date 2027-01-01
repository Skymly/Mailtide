using System.Text.Json.Serialization;

namespace Mailtide.Core;

/// <summary>A named, local search bound to one Account and one stable Mailbox.</summary>
public sealed record SavedSearch(
    Guid Id, Guid Revision, Guid AccountId, Guid MailboxId, string Name, string Query,
    string OriginalName, string OriginalPath, MailboxRole? OriginalRole);

public sealed record SavedSearchCatalog(IReadOnlyList<SavedSearch> Items, int UnreadableCount);

public sealed record SavedSearchResult(
    MailboxInfo Mailbox, string EffectiveQuery, IReadOnlyList<MessageInfo> Messages);

public sealed class SavedSearchUnavailableException(string message) : InvalidOperationException(message);

internal sealed record SavedSearchPreference(int Version, SavedSearch Search);

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SavedSearchPreference))]
internal sealed partial class SavedSearchJson : JsonSerializerContext;
