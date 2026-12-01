using ChatUiT.Server.Services.Canvas.Functions;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas;

/// <summary>The Canvas toolbox: reads the student's own courses, assignments, feedback and course content. It has no write tools.</summary>
public static class CanvasToolbox
{
    public const string Id = "canvas";

    public static readonly Type[] Functions =
    [
        typeof(ListCoursesFunction),
        typeof(ListAssignmentsFunction),
        typeof(GetAssignmentFunction),
        typeof(GetSubmissionFeedbackFunction),
        typeof(ListCourseContentFunction),
        typeof(ReadContentFunction)
    ];

    public static IToolbox Build(IServiceProvider services) => new Toolbox
    {
        Id = Id,
        DisplayName = "Canvas",
        Description = "Read the student's own courses, assignments, submissions, grades and feedback, and course content (modules, pages, files, syllabus, announcements) in Canvas.",
        Tools = Functions.Select(type => (ITool)services.GetRequiredService(type)).ToList()
    };
}
