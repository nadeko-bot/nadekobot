namespace NadekoBot.Modules.Utility.AiAgent;

public sealed class DataToolSearchService(Lazy<IAiToolRegistry> toolRegistry) : INService
{
    // The tool set is fixed for the lifetime of the process.
    private readonly Lazy<KeywordIndex<IAiTool>> _index = new(() => new(
        toolRegistry.Value.GetDataTools().Values.ToArray(),
        static x => new([x.Name.Replace('_', ' ')], x.Description)));

    public IAiTool[] Search(string query, int topK = 5)
        => _index.Value.Search(query, topK);
}
