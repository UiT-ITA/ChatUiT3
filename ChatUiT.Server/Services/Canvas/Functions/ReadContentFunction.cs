using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.TokenCounting;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas.Functions;

public enum CanvasReadType
{
    Page,
    File,
    Announcement,
    Syllabus
}

public sealed record ReadContentArgs(
    [property: JsonPropertyName("course_id")]
    [property: Description("Course id from canvas_list_courses.")]
    string CourseId,
    [property: Description("What to read: page, file, announcement, or syllabus.")]
    CanvasReadType Type,
    [property: Description("The id from canvas_list_course_content: the page url, the file id or the announcement id. Leave out for the syllabus.")]
    string? Id,
    [property: Description("For a PDF or PowerPoint file: only these pages or slides, e.g. \"3\" or \"2-7\". Use this for long files.")]
    string? Pages);

public sealed class ReadContentFunction : CanvasFunction<ReadContentArgs>
{
    public const string FileUnreadable = "This file cannot be read from Canvas. Give the user the link to open it in Canvas instead.";

    private readonly FileConversionService _converter;

    public ReadContentFunction(CanvasClient canvas, FileConversionService converter) : base(canvas) => _converter = converter;

    public override string Id => "canvas_read_content";
    public override string DisplayName => "Read Canvas content";
    public override string Description => "Read a page, an announcement or the syllabus of a course in Canvas as text, or a file: PDF, Word, PowerPoint, Excel, text and images. Images and pictures in files are attached. For long PDF and PowerPoint files, read a range of pages or slides.";

    protected override async Task<ToolResult> RunAsync(ReadContentArgs args, ToolExecutionContext context, CancellationToken ct)
    {
        var courseId = RequireId(args.CourseId, "course_id");
        return args.Type switch
        {
            CanvasReadType.Page => await ReadPageAsync(context.UserId, courseId, args.Id, ct),
            CanvasReadType.Announcement => await ReadAnnouncementAsync(context.UserId, courseId, RequireId(args.Id, "id"), ct),
            CanvasReadType.Syllabus => await ReadSyllabusAsync(context.UserId, courseId, ct),
            _ => await ReadFileAsync(context.UserId, courseId, RequireId(args.Id, "id"), args.Pages, ct)
        };
    }

    private async Task<ToolResult> ReadPageAsync(string userId, string courseId, string? pageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pageId))
        {
            throw new ToolArgumentException("id is required for a page.");
        }

        var page = await Canvas.GetAsync(userId, $"/api/v1/courses/{courseId}/pages/{Uri.EscapeDataString(pageId.Trim())}", ct);
        return ToolResult.Ok(new
        {
            courseId,
            title = Str(page, "title"),
            updatedAt = Str(page, "updated_at"),
            content = HtmlToText(Str(page, "body")),
            url = Str(page, "html_url")
        });
    }

    private async Task<ToolResult> ReadAnnouncementAsync(string userId, string courseId, string topicId, CancellationToken ct)
    {
        var topic = await Canvas.GetAsync(userId, $"/api/v1/courses/{courseId}/discussion_topics/{topicId}", ct);
        return ToolResult.Ok(new
        {
            courseId,
            title = Str(topic, "title"),
            postedAt = Str(topic, "posted_at"),
            author = Str(topic, "author", "display_name"),
            content = HtmlToText(Str(topic, "message")),
            url = Str(topic, "html_url")
        });
    }

    private async Task<ToolResult> ReadSyllabusAsync(string userId, string courseId, CancellationToken ct)
    {
        var course = await Canvas.GetAsync(userId, $"/api/v1/courses/{courseId}?include[]=syllabus_body", ct);
        return ToolResult.Ok(new
        {
            courseId,
            courseName = Str(course, "name"),
            content = HtmlToText(Str(course, "syllabus_body"))
        });
    }

    private async Task<ToolResult> ReadFileAsync(string userId, string courseId, string fileId, string? pagesText, CancellationToken ct)
    {
        PageRange? pages = null;
        if (!string.IsNullOrWhiteSpace(pagesText))
        {
            pages = PageRange.Parse(pagesText) ?? throw new ToolArgumentException("pages must be a page number or a range such as 2-7.");
        }

        var file = await Canvas.GetAsync(userId, $"/api/v1/courses/{courseId}/files/{fileId}", ct);
        var name = Str(file, "display_name") ?? Str(file, "filename") ?? string.Empty;
        var size = Number(file, "size") ?? 0;
        var metadata = new { courseId, id = fileId, name, contentType = Str(file, "content-type"), size };

        var kind = FileKinds.Resolve(name, Str(file, "content-type"));
        if (kind == null)
        {
            return ToolResult.Ok(new { metadata, content = (string?)null, note = "This file type cannot be read. Give the user the link to open it in Canvas instead." });
        }

        if (size > FileKinds.MaxFileBytes)
        {
            return ToolResult.Ok(new { metadata, content = (string?)null, note = $"The file is larger than {FileKinds.MaxFileBytes / (1024 * 1024)} MB and cannot be read." });
        }

        var download = await Canvas.DownloadFileAsync(Str(file, "url"), FileKinds.MaxFileBytes, ct);
        if (download == null)
        {
            return ToolResult.Ok(new { metadata, content = (string?)null, note = FileUnreadable });
        }

        ConvertedFile converted;
        try
        {
            converted = await _converter.ConvertAsync(kind.Value, new MemoryStream(download.Bytes), ct, pages);
        }
        catch (FileConversionException ex)
        {
            return ToolResult.Ok(new { metadata, content = (string?)null, note = $"The file could not be read: {ex.Error.Message}" });
        }

        var text = new StringBuilder();
        var images = new List<ImagePart>();
        foreach (var part in converted.Parts)
        {
            switch (part)
            {
                case ConvertedText textPart:
                    text.Append(textPart.Text);
                    break;
                case ConvertedImage image:
                    images.Add(new ImagePart(image.Data, image.MediaType));
                    text.Append($"[image {images.Count}]\n\n");
                    break;
            }
        }

        if (text.Length == 0)
        {
            return ToolResult.Ok(new { metadata, pages = pagesText, content = (string?)null, note = "There is no content in the file or in the requested pages." });
        }

        var result = ToolResult.Ok(new
        {
            metadata,
            pages = pagesText,
            content = text.ToString().Trim(),
            note = images.Count > 0 ? $"{images.Count} images are attached, in the order of the [image n] markers." : null
        });
        return images.Count > 0 ? result with { Images = images } : result;
    }
}
