using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public enum CanvasContentType
{
    Modules,
    Pages,
    Files,
    Syllabus,
    Announcements
}

public sealed record ListCourseContentArgs(
    [property: JsonPropertyName("course_id")]
    [property: Description("Course id from canvas_list_courses. Leave out for all active courses.")]
    string? CourseId,
    [property: Description("What to list: modules with their items, pages, files, syllabus, or announcements from the last year.")]
    CanvasContentType Type,
    [property: Description("Only content whose name or title contains this text.")]
    string? Search);

public sealed class ListCourseContentFunction : CanvasFunction<ListCourseContentArgs>
{
    private const int MinCanvasSearchLength = 2;

    private readonly TimeProvider _time;

    public ListCourseContentFunction(CanvasClient canvas, TimeProvider time) : base(canvas) => _time = time;

    public override string Id => "canvas_list_course_content";
    public override string DisplayName => "List Canvas course content";
    public override string Description => "List the content of the student's courses in Canvas: modules and their items, pages, files, the syllabus, or announcements from the last year. Read an item with canvas_read_content.";

    protected override async Task<ToolResult> RunAsync(ListCourseContentArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var courseId = OptionalId(args.CourseId, "course_id");
        List<(string Id, string? Name)> courses = courseId != null
            ? [(courseId, null)]
            : (await ListCoursesAsync(context.UserId, CanvasCourseState.Active, ct))
                .Select(course => (Id: Str(course, "id")!, Name: Str(course, "name")))
                .ToList();
        var search = string.IsNullOrWhiteSpace(args.Search) ? null : args.Search.Trim();

        if (args.Type == CanvasContentType.Announcements)
        {
            return ToolResult.Ok(new { announcements = await AnnouncementsAsync(context.UserId, courses, search, ct) });
        }

        var (perCourse, skipped) = await ForEachCourseAsync(courses, course => args.Type switch
        {
            CanvasContentType.Modules => ModulesAsync(context.UserId, course, search, ct),
            CanvasContentType.Pages => PagesAsync(context.UserId, course, search, ct),
            CanvasContentType.Files => FilesAsync(context.UserId, course, search, ct),
            _ => SyllabusAsync(context.UserId, course, search, ct)
        }, skipUnreadable: courseId == null, ct);

        var content = perCourse.SelectMany(items => items).ToList();
        return skipped.Count > 0
            ? ToolResult.Ok(new { content, skippedCourses = skipped, note = SkippedCoursesNote })
            : ToolResult.Ok(new { content });
    }

    private async Task<List<object>> ModulesAsync(string userId, (string Id, string? Name) course, string? search, CancellationToken ct)
    {
        var modules = await Canvas.GetAllAsync(userId, $"/api/v1/courses/{course.Id}/modules?include[]=items", ct);
        var result = new List<object>();
        foreach (var module in modules)
        {
            var items = Prop(module, "items").ValueKind == JsonValueKind.Array
                ? Array(module, "items").ToList()
                : await Canvas.GetAllAsync(userId, $"/api/v1/courses/{course.Id}/modules/{RequireId(Str(module, "id"), "module id")}/items", ct);

            var moduleName = Str(module, "name");
            var moduleMatches = Matches(search, moduleName);
            var shown = items
                .Where(item => moduleMatches || Matches(search, Str(item, "title")))
                .Select(item => new
                {
                    type = Str(item, "type"),
                    title = Str(item, "title"),
                    contentId = Str(item, "content_id"),
                    pageUrl = Str(item, "page_url"),
                    externalUrl = Str(item, "external_url"),
                    url = Str(item, "html_url")
                })
                .ToList();

            if (moduleMatches || shown.Count > 0)
            {
                result.Add(new { courseId = course.Id, courseName = course.Name, type = "module", id = Str(module, "id"), name = moduleName, items = shown });
            }
        }

        return result;
    }

    private async Task<List<object>> PagesAsync(string userId, (string Id, string? Name) course, string? search, CancellationToken ct)
    {
        var path = $"/api/v1/courses/{course.Id}/pages";
        if (search is { Length: >= MinCanvasSearchLength })
        {
            path += $"?search_term={Uri.EscapeDataString(search)}";
        }

        return (await Canvas.GetAllAsync(userId, path, ct))
            .Where(page => Matches(search, Str(page, "title")))
            .Select(page => (object)new
            {
                courseId = course.Id,
                courseName = course.Name,
                type = "page",
                id = Str(page, "url"),
                title = Str(page, "title"),
                updatedAt = Str(page, "updated_at")
            })
            .ToList();
    }

    private async Task<List<object>> FilesAsync(string userId, (string Id, string? Name) course, string? search, CancellationToken ct)
    {
        var path = $"/api/v1/courses/{course.Id}/files";
        if (search is { Length: >= MinCanvasSearchLength })
        {
            path += $"?search_term={Uri.EscapeDataString(search)}";
        }

        return (await Canvas.GetAllAsync(userId, path, ct))
            .Where(file => Matches(search, Str(file, "display_name"), Str(file, "filename")))
            .Select(file => (object)new
            {
                courseId = course.Id,
                courseName = course.Name,
                type = "file",
                id = Str(file, "id"),
                name = Str(file, "display_name"),
                contentType = Str(file, "content-type"),
                size = Number(file, "size"),
                updatedAt = Str(file, "updated_at")
            })
            .ToList();
    }

    private async Task<List<object>> SyllabusAsync(string userId, (string Id, string? Name) course, string? search, CancellationToken ct)
    {
        var details = await Canvas.GetAsync(userId, $"/api/v1/courses/{course.Id}?include[]=syllabus_body", ct);
        var name = Str(details, "name");
        var hasSyllabus = !string.IsNullOrWhiteSpace(HtmlToText(Str(details, "syllabus_body")));
        return hasSyllabus && Matches(search, name)
            ? [new { courseId = course.Id, courseName = name, type = "syllabus", title = "Syllabus" }]
            : [];
    }

    private async Task<List<object>> AnnouncementsAsync(string userId, List<(string Id, string? Name)> courses, string? search, CancellationToken ct)
    {
        if (courses.Count == 0)
        {
            return [];
        }

        var today = _time.GetUtcNow().UtcDateTime.Date;
        var contextCodes = string.Join("&", courses.Select(course => $"context_codes[]=course_{course.Id}"));
        var start = today.AddYears(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var names = courses.ToDictionary(course => $"course_{course.Id}", course => course.Name);

        return (await Canvas.GetAllAsync(userId, $"/api/v1/announcements?{contextCodes}&start_date={start}&end_date={end}", ct))
            .Where(announcement => Matches(search, Str(announcement, "title"), HtmlToText(Str(announcement, "message"))))
            .Select(announcement =>
            {
                var contextCode = Str(announcement, "context_code") ?? string.Empty;
                return (object)new
                {
                    courseId = contextCode.StartsWith("course_", StringComparison.Ordinal) ? contextCode["course_".Length..] : null,
                    courseName = names.GetValueOrDefault(contextCode),
                    type = "announcement",
                    id = Str(announcement, "id"),
                    title = Str(announcement, "title"),
                    postedAt = Str(announcement, "posted_at"),
                    author = Str(announcement, "author", "display_name")
                };
            })
            .ToList();
    }
}
