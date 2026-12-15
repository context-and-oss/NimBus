namespace NimBus.MessageStore.States;

public class SearchResponse
{
    public IEnumerable<UnresolvedEvent> Events { get; set; } = null!;
    public string? ContinuationToken { get; set; }
}
