using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public enum CanvasAssignmentStatus
{
    All,
    Upcoming,
    Missing,
    Submitted,
    Graded,
    Late
}

public sealed record ListAssignmentsArgs(
    [property: JsonPropertyName("course_id")]
    [property: Description("Course id from canvas_list_courses. Leave out for all courses in state.")]
    string? CourseId,
    [property: Description("When course_id is left out, which courses: active (default), completed, or all.")]
    CanvasCourseState? State,
    [property: Description("Only assignments with this status: all (default), upcoming (due later, not handed in), missing, submitted, graded, or late.")]
    CanvasAssignmentStatus? Status,
    [property: JsonPropertyName("due_after")]
    [property: Description("Only assignments due at or after this ISO 8601 date or date-time.")]
    string? DueAfter,
    [property: JsonPropertyName("due_before")]
    [property: Description("Only assignments due at or before this ISO 8601 date or date-time.")]
    string? DueBefore);

public sealed class ListAssignmentsFunction : CanvasFunction<ListAssignmentsArgs>
{
    private readonly TimeProvider _time;

    public ListAssignmentsFunction(CanvasClient canvas, TimeProvider time) : base(canvas) => _time = time;

    public override string Id => "canvas_list_assignments";
    public override string DisplayName => "List Canvas assignments";
    public override string Description => "List the student's assignments in Canvas with due date, points and the status of the student's own submission (upcoming, missing, submitted, graded, late). For one course or for all the student's courses. Filter by status and due date.";

    protected override async Task<ToolResult> RunAsync(ListAssignmentsArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var dueAfter = ParseDate(args.DueAfter, "due_after", endOfDay: false);
        var dueBefore = ParseDate(args.DueBefore, "due_before", endOfDay: true);
        var courseId = OptionalId(args.CourseId, "course_id");
        var status = args.Status ?? CanvasAssignmentStatus.All;
        var now = _time.GetUtcNow();

        List<(string Id, string? Name)> courses = courseId != null
            ? [(courseId, null)]
            : (await ListCoursesAsync(context.UserId, args.State ?? CanvasCourseState.Active, ct))
                .Select(course => (Id: Str(course, "id")!, Name: Str(course, "name")))
                .ToList();

        var (perCourse, skipped) = await ForEachCourseAsync(courses, async course =>
        {
            var assignments = await Canvas.GetAllAsync(context.UserId, $"/api/v1/courses/{course.Id}/assignments?include[]=submission", ct);
            return assignments.Select(assignment => (course, assignment)).ToList();
        }, skipUnreadable: courseId == null, ct);

        var result = perCourse
            .SelectMany(items => items)
            .Select(item =>
            {
                var submission = Prop(item.assignment, "submission");
                var statuses = Statuses(item.assignment, submission, now);
                return (item.course, item.assignment, submission, statuses, due: ParseCanvasDate(Str(item.assignment, "due_at")));
            })
            .Where(item => status == CanvasAssignmentStatus.All || item.statuses.Contains(StatusName(status)))
            .Where(item => dueAfter == null || (item.due != null && item.due >= dueAfter))
            .Where(item => dueBefore == null || (item.due != null && item.due <= dueBefore))
            .OrderBy(item => item.due ?? DateTimeOffset.MaxValue)
            .Select(item => new
            {
                courseId = item.course.Id,
                courseName = item.course.Name,
                id = Str(item.assignment, "id"),
                name = Str(item.assignment, "name"),
                dueAt = Str(item.assignment, "due_at"),
                pointsPossible = Number(item.assignment, "points_possible"),
                gradingType = Str(item.assignment, "grading_type"),
                submissionTypes = Strings(item.assignment, "submission_types"),
                status = item.statuses,
                grade = Str(item.submission, "grade"),
                score = Number(item.submission, "score"),
                url = Str(item.assignment, "html_url")
            })
            .ToList();

        return skipped.Count > 0
            ? ToolResult.Ok(new { assignments = result, skippedCourses = skipped, note = SkippedCoursesNote })
            : ToolResult.Ok(new { assignments = result });
    }

    /// <summary>The statuses of the student's submission: missing, late, graded, submitted, and upcoming when due later and not handed in.</summary>
    public static List<string> Statuses(JsonElement assignment, JsonElement submission, DateTimeOffset now)
    {
        var statuses = new List<string>();
        var submittedAt = Str(submission, "submitted_at");
        var due = ParseCanvasDate(Str(assignment, "due_at"));

        if (due != null && due > now && submittedAt == null)
        {
            statuses.Add(StatusName(CanvasAssignmentStatus.Upcoming));
        }

        if (Bool(submission, "missing"))
        {
            statuses.Add(StatusName(CanvasAssignmentStatus.Missing));
        }

        if (submittedAt != null)
        {
            statuses.Add(StatusName(CanvasAssignmentStatus.Submitted));
        }

        if (Str(submission, "workflow_state") == "graded")
        {
            statuses.Add(StatusName(CanvasAssignmentStatus.Graded));
        }

        if (Bool(submission, "late"))
        {
            statuses.Add(StatusName(CanvasAssignmentStatus.Late));
        }

        return statuses;
    }

    private static string StatusName(CanvasAssignmentStatus status) => status.ToString().ToLowerInvariant();

    private static DateTimeOffset? ParseCanvasDate(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;

    private static DateTimeOffset? ParseDate(string? value, string name, bool endOfDay)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            throw new ToolArgumentException($"{name} must be an ISO 8601 date or date-time.");
        }

        var dateOnly = value.Trim().Length <= 10;
        return endOfDay && dateOnly ? date.AddDays(1).AddTicks(-1) : date;
    }
}
