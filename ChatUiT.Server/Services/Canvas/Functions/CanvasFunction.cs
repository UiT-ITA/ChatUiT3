using System.Net;
using System.Text.Json;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.Tools;
using ReverseMarkdown;

namespace ChatUiT.Server.Services.Canvas.Functions;

/// <summary>Which of the student's courses a call covers.</summary>
public enum CanvasCourseState
{
    Active,
    Completed,
    All
}

/// <summary>
/// Base of the Canvas tools: red data, and a failed Canvas call becomes a result the model can act
/// on. In a chat, a call from a student who is not signed in to Canvas waits for the Canvas
/// sign-in as a confirmation does, and runs once the student has signed in. A student who is
/// signed in, and a call outside a chat, runs at once.
/// </summary>
public abstract class CanvasFunction<TArgs> : Tool<TArgs>, IConfirmableTool where TArgs : class
{
    public const string NotConnectedInChat =
        "The user is not signed in to Canvas, so Canvas could not be read. Tell the user that Canvas needs a Canvas sign-in.";

    public const string NotConnectedWithoutChat =
        "The user is not signed in to Canvas. Tell the user to sign in to Canvas through ChatUiT on the web, by asking about Canvas in a chat there.";

    public const string NotConfigured =
        "Canvas is not set up in ChatUiT. Tell the user that an administrator must set it up. Do not retry.";

    protected CanvasFunction(CanvasClient canvas) => Canvas = canvas;

    protected CanvasClient Canvas { get; }

    public override DataClassification Classification => DataClassification.Red;

    public bool AlwaysAsks => false;

    /// <summary>The sign-in preview in a chat when Canvas is set up and the student is not signed in. Otherwise null, and the call runs at once.</summary>
    public async Task<ToolPreview?> PrepareAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        ToolSchema.Deserialize<TArgs>(invocation.Arguments);
        if (invocation.Context.ChatId == null || await Canvas.GetConfigOrDefaultAsync() == null || await Canvas.IsConnectedAsync(invocation.Context.UserId))
        {
            return null;
        }

        return new ToolPreview("Sign in to Canvas", null, [], AllowEdit: false, Kind: ToolPreviewKind.CanvasSignIn);
    }

    public Task<ToolResult> CommitAsync(ToolInvocation invocation, JsonElement approvedArguments, CancellationToken cancellationToken)
        => ExecuteAsync(invocation with { Arguments = approvedArguments }, cancellationToken);

    protected sealed override async Task<ToolResult> ExecuteAsync(TArgs args, ToolInvocation invocation, CancellationToken ct)
    {
        try
        {
            return await RunAsync(args, invocation.Context, ct);
        }
        catch (CanvasNotConnectedException)
        {
            return ToolResult.Error(invocation.Context.ChatId == null ? NotConnectedWithoutChat : NotConnectedInChat);
        }
        catch (CanvasNotConfiguredException)
        {
            return ToolResult.Error(NotConfigured);
        }
        catch (CanvasAccessDeniedException ex)
        {
            return ToolResult.Error($"{ex.Message}. The user has no access to this in Canvas.");
        }
        catch (CanvasRequestException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            return ToolResult.Error("The Canvas developer key in ChatUiT does not allow this request. This is a configuration error an administrator must fix. Tell the user so and do not retry.");
        }
        catch (CanvasRequestException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return ToolResult.Error("Not found in Canvas. Check the ids.");
        }
        catch (CanvasRequestException ex)
        {
            return ToolResult.Error(ex.Message);
        }
    }

    protected abstract Task<ToolResult> RunAsync(TArgs args, ToolExecutionContext context, CancellationToken ct);

    /// <summary>The id when it is a Canvas numeric id.</summary>
    /// <exception cref="ToolArgumentException"/>
    protected static string RequireId(string? id, string name)
    {
        var trimmed = id?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 20 || !trimmed.All(char.IsAsciiDigit))
        {
            throw new ToolArgumentException($"{name} must be a Canvas id: digits only.");
        }

        return trimmed;
    }

    /// <summary>The id, or null when it is empty.</summary>
    protected static string? OptionalId(string? id, string name) => string.IsNullOrWhiteSpace(id) ? null : RequireId(id, name);

    /// <summary>The student's courses in <paramref name="state"/>, with their term. All is active and completed together.</summary>
    protected async Task<List<JsonElement>> ListCoursesAsync(string userId, CanvasCourseState state, CancellationToken ct)
    {
        var states = state == CanvasCourseState.All ? new[] { "active", "completed" } : [state == CanvasCourseState.Active ? "active" : "completed"];
        var courses = new List<JsonElement>();
        var seen = new HashSet<string>();
        foreach (var enrollmentState in states)
        {
            foreach (var course in await Canvas.GetAllAsync(userId, $"/api/v1/courses?enrollment_state={enrollmentState}&include[]=term", ct))
            {
                if (Str(course, "id") is { } id && seen.Add(id))
                {
                    courses.Add(course);
                }
            }
        }

        return courses;
    }

    /// <summary>Runs <paramref name="action"/> for each item, at most four at a time, and keeps the order.</summary>
    protected static async Task<TResult[]> ForEachAsync<TItem, TResult>(IReadOnlyList<TItem> items, Func<TItem, Task<TResult>> action, CancellationToken ct)
    {
        var results = new TResult[items.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (index, _) => results[index] = await action(items[index]));
        return results;
    }

    /// <summary>
    /// Runs <paramref name="action"/> for each course, at most four at a time, and keeps the order.
    /// With <paramref name="skipUnreadable"/>, a course Canvas denies or does not find is left out of
    /// the results and listed in Skipped.
    /// </summary>
    protected static async Task<(List<TResult> Results, List<object> Skipped)> ForEachCourseAsync<TResult>(
        IReadOnlyList<(string Id, string? Name)> courses, Func<(string Id, string? Name), Task<TResult>> action, bool skipUnreadable, CancellationToken ct)
    {
        var outcomes = await ForEachAsync(courses, async course =>
        {
            try
            {
                return (Read: true, Value: await action(course));
            }
            catch (Exception ex) when (skipUnreadable && ex is CanvasAccessDeniedException or CanvasRequestException { Status: HttpStatusCode.NotFound })
            {
                return (Read: false, Value: default(TResult)!);
            }
        }, ct);

        var results = outcomes.Where(outcome => outcome.Read).Select(outcome => outcome.Value).ToList();
        var skipped = courses.Where((_, index) => !outcomes[index].Read).Select(course => (object)new { id = course.Id, name = course.Name }).ToList();
        return (results, skipped);
    }

    public const string SkippedCoursesNote = "Canvas denied access to or did not find the courses in skippedCourses, so they are left out.";

    protected static string? Str(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => current.GetRawText(),
            _ => null
        };
    }

    protected static bool Bool(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    protected static double? Number(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    protected static JsonElement Prop(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    protected static IEnumerable<JsonElement> Array(JsonElement element, string property)
        => Prop(element, property) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    protected static IReadOnlyList<string> Strings(JsonElement element, string property)
        => Array(element, property).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList();

    protected static bool Matches(string? search, params string?[] values)
        => string.IsNullOrWhiteSpace(search) || values.Any(value => value?.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>The HTML as markdown text.</summary>
    protected static string HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var converter = new Converter(new Config
        {
            GithubFlavored = true,
            Formatting = { RemoveComments = true },
            Tags = { Unknown = Config.UnknownTagsOption.Bypass }
        });
        return converter.Convert(html).Trim();
    }

    /// <summary>A short summary of a course for results.</summary>
    protected static object CourseSummary(JsonElement course) => new
    {
        id = Str(course, "id"),
        name = Str(course, "name"),
        code = Str(course, "course_code"),
        term = Str(course, "term", "name")
    };
}
