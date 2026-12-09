using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Agents.M365.Functions;

public sealed record ListOneNoteSectionsArgs(
    [property: Description("Notebook id from list_onenote_notebooks.")]
    string NotebookId);

public sealed class ListOneNoteSectionsFunction : Tool<ListOneNoteSectionsArgs>
{
    private readonly GraphClient _graph;

    public ListOneNoteSectionsFunction(GraphClient graph) => _graph = graph;

    public override string Id => "list_onenote_sections";
    public override string DisplayName => "List OneNote sections";
    public override DataClassification Classification => DataClassification.Red;
    public override string Description => "List the sections in a OneNote notebook, including sections inside section groups, with ids. sectionGroup is the section group path of a nested section.";
    public override IReadOnlyList<string> RequiredScopes => OneNoteSupport.ReadScopes;

    protected override async Task<ToolResult> ExecuteAsync(ListOneNoteSectionsArgs args, ToolInvocation invocation, CancellationToken ct)
    {
        var (root, onenote, notebookId) = OneNoteSupport.Split(args.NotebookId, "notebookId");
        var filter = $"$filter=parentNotebook/id eq '{notebookId}'&$expand=parentSectionGroup($select=id)";
        var sectionsTask = GetAllAsync(invocation.Context, $"{onenote}/sections?{filter}&$select=id,displayName,lastModifiedDateTime", ct);
        var groupsTask = GetAllAsync(invocation.Context, $"{onenote}/sectionGroups?{filter}&$select=id,displayName", ct);
        await Task.WhenAll(sectionsTask, groupsTask);

        var groups = groupsTask.Result.ToDictionary(g => g.Str("id")!, g => (Name: g.Str("displayName"), Parent: g.Str("parentSectionGroup", "id")));
        var sections = sectionsTask.Result
            .Select(s => new { id = OneNoteSupport.Id(root, s.Str("id")!), name = s.Str("displayName"), sectionGroup = GroupPath(groups, s.Str("parentSectionGroup", "id")), lastModified = s.Str("lastModifiedDateTime") })
            .OrderBy(s => s.sectionGroup != null)
            .ThenBy(s => s.sectionGroup)
            .ThenBy(s => s.name)
            .ToList();

        return ToolResult.Ok(new { notebookId = args.NotebookId, count = sections.Count, sections });
    }

    /// <summary>Every item of a Graph collection, following its next pages.</summary>
    private async Task<List<JsonElement>> GetAllAsync(ToolExecutionContext context, string path, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        for (string? next = path; next != null;)
        {
            var response = await _graph.GetAsync(context, next, OneNoteSupport.ReadScopes, ct);
            items.AddRange(response.Items());
            next = GraphClient.NextPage(response);
        }

        return items;
    }

    /// <summary>"Group / Subgroup" for a section group id, or null for a section directly in the notebook.</summary>
    private static string? GroupPath(Dictionary<string, (string? Name, string? Parent)> groups, string? groupId)
    {
        var names = new List<string?>();
        for (var id = groupId; id != null && groups.TryGetValue(id, out var group) && names.Count < groups.Count; id = group.Parent)
        {
            names.Insert(0, group.Name);
        }

        return names.Count == 0 ? null : string.Join(" / ", names);
    }
}
