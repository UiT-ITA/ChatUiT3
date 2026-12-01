using System.ComponentModel;
using System.Text.Json.Serialization;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public sealed record GetAssignmentArgs(
    [property: JsonPropertyName("course_id")]
    [property: Description("Course id from canvas_list_courses.")]
    string CourseId,
    [property: JsonPropertyName("assignment_id")]
    [property: Description("Assignment id from canvas_list_assignments.")]
    string AssignmentId);

public sealed class GetAssignmentFunction : CanvasFunction<GetAssignmentArgs>
{
    public GetAssignmentFunction(CanvasClient canvas) : base(canvas)
    {
    }

    public override string Id => "canvas_get_assignment";
    public override string DisplayName => "Get Canvas assignment";
    public override string Description => "Read one assignment in Canvas: the description as text, due date, availability, grading type, points, rubric and submission types.";

    protected override async Task<ToolResult> RunAsync(GetAssignmentArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var courseId = RequireId(args.CourseId, "course_id");
        var assignmentId = RequireId(args.AssignmentId, "assignment_id");
        var assignment = await Canvas.GetAsync(context.UserId, $"/api/v1/courses/{courseId}/assignments/{assignmentId}", ct);

        return ToolResult.Ok(new
        {
            courseId,
            id = Str(assignment, "id"),
            name = Str(assignment, "name"),
            description = HtmlToText(Str(assignment, "description")),
            dueAt = Str(assignment, "due_at"),
            unlockAt = Str(assignment, "unlock_at"),
            lockAt = Str(assignment, "lock_at"),
            gradingType = Str(assignment, "grading_type"),
            pointsPossible = Number(assignment, "points_possible"),
            submissionTypes = Strings(assignment, "submission_types"),
            allowedExtensions = Strings(assignment, "allowed_extensions"),
            allowedAttempts = Number(assignment, "allowed_attempts"),
            rubric = Array(assignment, "rubric").Select(criterion => new
            {
                id = Str(criterion, "id"),
                description = Str(criterion, "description"),
                longDescription = Str(criterion, "long_description"),
                points = Number(criterion, "points"),
                ratings = Array(criterion, "ratings").Select(rating => new
                {
                    description = Str(rating, "description"),
                    longDescription = Str(rating, "long_description"),
                    points = Number(rating, "points")
                }).ToList()
            }).ToList(),
            url = Str(assignment, "html_url")
        });
    }
}
