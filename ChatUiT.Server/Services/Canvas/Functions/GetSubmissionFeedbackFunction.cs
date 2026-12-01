using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public sealed record GetSubmissionFeedbackArgs(
    [property: JsonPropertyName("course_id")]
    [property: Description("Course id from canvas_list_courses. Leave out for all active courses.")]
    string? CourseId,
    [property: JsonPropertyName("assignment_id")]
    [property: Description("Assignment id. Needs course_id. Leave out for every graded assignment in the course.")]
    string? AssignmentId,
    [property: JsonPropertyName("graded_since")]
    [property: Description("Only submissions graded at or after this ISO 8601 date or date-time.")]
    string? GradedSince);

public sealed class GetSubmissionFeedbackFunction : CanvasFunction<GetSubmissionFeedbackArgs>
{
    private const string Include = "include[]=submission_comments&include[]=rubric_assessment&include[]=assignment";

    public GetSubmissionFeedbackFunction(CanvasClient canvas) : base(canvas)
    {
    }

    public override string Id => "canvas_get_submission_feedback";
    public override string DisplayName => "Get Canvas feedback";
    public override string Description => "Read the student's own graded submissions in Canvas: the grade as Canvas stores it (pass/fail, points or letter), the teacher's comments and the rubric assessment. For one assignment, one course, or all active courses.";

    protected override async Task<ToolResult> RunAsync(GetSubmissionFeedbackArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var courseId = OptionalId(args.CourseId, "course_id");
        var assignmentId = OptionalId(args.AssignmentId, "assignment_id");
        if (assignmentId != null && courseId == null)
        {
            throw new ToolArgumentException("assignment_id needs course_id.");
        }

        var gradedSince = string.Empty;
        if (!string.IsNullOrWhiteSpace(args.GradedSince))
        {
            if (!DateTimeOffset.TryParse(args.GradedSince.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var since))
            {
                throw new ToolArgumentException("graded_since must be an ISO 8601 date or date-time.");
            }

            gradedSince = $"&graded_since={Uri.EscapeDataString(since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))}";
        }

        if (assignmentId != null)
        {
            var submission = await Canvas.GetAsync(context.UserId, $"/api/v1/courses/{courseId}/assignments/{assignmentId}/submissions/self?{Include}{gradedSince}", ct);
            return ToolResult.Ok(new { submissions = new[] { Map(courseId!, submission) } });
        }

        List<(string Id, string? Name)> courses = courseId != null
            ? [(courseId, null)]
            : (await ListCoursesAsync(context.UserId, CanvasCourseState.Active, ct))
                .Select(course => (Id: Str(course, "id")!, Name: Str(course, "name")))
                .ToList();

        var (perCourse, skipped) = await ForEachCourseAsync(courses, async course =>
            (await Canvas.GetAllAsync(context.UserId, $"/api/v1/courses/{course.Id}/students/submissions?workflow_state=graded&{Include}{gradedSince}", ct))
                .Select(submission => Map(course.Id, submission))
                .ToList(), skipUnreadable: courseId == null, ct);

        var submissions = perCourse.SelectMany(items => items).ToList();
        return skipped.Count > 0
            ? ToolResult.Ok(new { submissions, skippedCourses = skipped, note = SkippedCoursesNote })
            : ToolResult.Ok(new { submissions });
    }

    private static object Map(string courseId, JsonElement submission)
    {
        var assignment = Prop(submission, "assignment");
        var rubric = Array(assignment, "rubric")
            .GroupBy(criterion => Str(criterion, "id") ?? string.Empty)
            .ToDictionary(group => group.Key, group => Str(group.First(), "description"));
        var assessment = Prop(submission, "rubric_assessment");

        return new
        {
            courseId,
            assignmentId = Str(submission, "assignment_id"),
            assignmentName = Str(assignment, "name"),
            gradingType = Str(assignment, "grading_type"),
            pointsPossible = Number(assignment, "points_possible"),
            workflowState = Str(submission, "workflow_state"),
            grade = Str(submission, "grade"),
            score = Number(submission, "score"),
            gradedAt = Str(submission, "graded_at"),
            submittedAt = Str(submission, "submitted_at"),
            late = Bool(submission, "late"),
            missing = Bool(submission, "missing"),
            comments = Array(submission, "submission_comments").Select(comment => new
            {
                author = Str(comment, "author_name"),
                createdAt = Str(comment, "created_at"),
                comment = Str(comment, "comment")
            }).ToList(),
            rubricAssessment = assessment.ValueKind == JsonValueKind.Object
                ? assessment.EnumerateObject().Select(criterion => new
                {
                    criterion = rubric.GetValueOrDefault(criterion.Name) ?? criterion.Name,
                    points = Number(criterion.Value, "points"),
                    comments = Str(criterion.Value, "comments")
                }).ToList()
                : null,
            url = Str(assignment, "html_url")
        };
    }
}
