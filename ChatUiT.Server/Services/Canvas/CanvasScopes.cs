namespace ChatUiT.Server.Services.Canvas;

/// <summary>The scopes the Canvas developer key grants. The authorization request asks for all of them.</summary>
public static class CanvasScopes
{
    public static readonly IReadOnlyList<string> All =
    [
        "url:GET|/api/v1/courses",
        "url:GET|/api/v1/courses/:id",
        "url:GET|/api/v1/courses/:course_id/assignments",
        "url:GET|/api/v1/courses/:course_id/assignments/:id",
        "url:GET|/api/v1/courses/:course_id/students/submissions",
        "url:GET|/api/v1/courses/:course_id/assignments/:assignment_id/submissions/:user_id",
        "url:GET|/api/v1/courses/:course_id/modules",
        "url:GET|/api/v1/courses/:course_id/modules/:module_id/items",
        "url:GET|/api/v1/courses/:course_id/pages",
        "url:GET|/api/v1/courses/:course_id/pages/:url_or_id",
        "url:GET|/api/v1/courses/:course_id/files",
        "url:GET|/api/v1/courses/:course_id/files/:id",
        "url:GET|/api/v1/announcements",
        "url:GET|/api/v1/courses/:course_id/discussion_topics/:topic_id"
    ];

    /// <summary>The scopes as the space-separated <c>scope</c> parameter.</summary>
    public static string Parameter => string.Join(' ', All);
}
