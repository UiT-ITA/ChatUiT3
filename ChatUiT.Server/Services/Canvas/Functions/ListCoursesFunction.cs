using System.ComponentModel;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public sealed record ListCoursesArgs(
    [property: Description("Which courses: active (default), completed, or all.")]
    CanvasCourseState? State,
    [property: Description("Only courses whose term name contains this text, e.g. \"Høst 2026\". Case-insensitive.")]
    string? Term);

public sealed class ListCoursesFunction : CanvasFunction<ListCoursesArgs>
{
    public ListCoursesFunction(CanvasClient canvas) : base(canvas)
    {
    }

    public override string Id => "canvas_list_courses";
    public override string DisplayName => "List Canvas courses";
    public override string Description => "List the student's own courses in Canvas with id, name, course code and term. Use the course id with the other Canvas tools.";

    protected override async Task<ToolResult> RunAsync(ListCoursesArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var courses = await ListCoursesAsync(context.UserId, args.State ?? CanvasCourseState.Active, ct);
        var term = args.Term?.Trim();
        var result = courses
            .Where(course => string.IsNullOrEmpty(term) || Str(course, "term", "name")?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
            .Select(CourseSummary)
            .ToList();

        return ToolResult.Ok(new { courses = result });
    }
}
