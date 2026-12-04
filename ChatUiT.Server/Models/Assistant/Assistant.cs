using System;
using System.Collections.Generic;
using System.Linq;

namespace ChatUiT.Server.Models;

public class Assistant
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new List<string>();

    /// <summary>One of <see cref="AssistantAppearance.Icons"/>, or null for the default icon.</summary>
    public string? Icon { get; set; }

    public ChatSettings ChatSettings { get; set; } = new ChatSettings();
    public List<AssistantFile> Files { get; set; } = new List<AssistantFile>();

    /// <summary>Knowledge sources loaded at send time and carried like knowledge files. See <c>IKnowledgeSource</c>.</summary>
    public List<string> KnowledgeSourceIds { get; set; } = new List<string>();
    internal string OwnerId { get; set; } = string.Empty;
    /// <summary>Last write. Cache key for derived per-assistant values such as prompt token counts.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>System assistants only: who may see and use it. Null means everyone.</summary>
    public AssistantAccessPolicy? Access { get; set; }

    public const string SystemOwnerId = "System";

    /// <summary>
    /// The model's level for each assistant tier it supports, lowest first: Fast (None, or Low when
    /// the model always reasons), Normal (Medium) and Extra (High). Empty when the model does not reason.
    /// </summary>
    public static List<ReasoningEffort> Efforts(LanguageModelCapabilities capabilities)
    {
        var fast = capabilities.CanDisableReasoning ? ReasoningEffort.None : ReasoningEffort.Low;
        return new[] { fast, ReasoningEffort.Medium, ReasoningEffort.High }
            .Where(capabilities.SupportedEfforts.Contains)
            .ToList();
    }

    /// <summary>
    /// Maps an effort onto the model's level for the same tier, with XHigh and Max counted as Extra.
    /// A tier the model lacks steps down to the nearest lower tier, else up to the lowest one.
    /// A model that does not reason resolves to None.
    /// </summary>
    public static ReasoningEffort NormalizeEffort(LanguageModelCapabilities capabilities, ReasoningEffort requested)
    {
        var levels = Efforts(capabilities);
        if (levels.Count == 0)
        {
            return ReasoningEffort.None;
        }

        var tier = Tier(requested);
        return levels.LastOrDefault(level => Tier(level) <= tier, levels[0]);
    }

    private static int Tier(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None or ReasoningEffort.Low => 0,
        ReasoningEffort.Medium => 1,
        _ => 2
    };

    public bool IsSystem => OwnerId == SystemOwnerId;
}

/// <summary>
/// Who may use a system assistant: any listed role or any listed Entra group. Tool policies are
/// not enforced on system assistants, so this is what decides who reaches their tools.
/// </summary>
public sealed class AssistantAccessPolicy
{
    public List<UserRole> AllowedRoles { get; set; } = new();

    public List<string> AllowedGroupIds { get; set; } = new();

    public bool Allows(UserAccess access)
        => AllowedRoles.Any(access.Roles.Contains)
           || AllowedGroupIds.Any(id => access.GroupIds.Contains(id, StringComparer.OrdinalIgnoreCase));
}

/// <summary>The icons an assistant can pick. Mirrored on the client.</summary>
public static class AssistantAppearance
{
    public static readonly IReadOnlySet<string> Icons = new HashSet<string>
    {
        "robot", "chat", "code", "sigma", "calculator", "book", "school", "flask", "chart", "document",
        "pen", "translate", "scales", "heartPulse", "lightbulb", "briefcase", "calendar", "globe", "palette", "search"
    };

    /// <summary>The icon when it is one of <see cref="Icons"/>, otherwise null.</summary>
    public static string? NormalizeIcon(string? icon) => icon != null && Icons.Contains(icon) ? icon : null;
}

public static class AssistantFileCategories
{
    public const string AlwaysLoaded = "alwaysLoaded";
    public const string SelectiveLoaded = "selectiveLoaded";
    public const string RagLoaded = "ragLoaded";
}

/// <summary>How many tokens the always-loaded files of an assistant may use together. Mirrored on the client.</summary>
public static class AlwaysLoadedFileLimit
{
    public const int MaxTokens = 100_000;

    /// <summary>Half the model's context window, never more than <see cref="MaxTokens"/>.</summary>
    public static int For(LanguageModelCapabilities capabilities) => Math.Min(capabilities.MaxContextTokens / 2, MaxTokens);
}

public class AssistantFile : ChatFile
{
    [Newtonsoft.Json.JsonProperty("category")]
    public string Category { get; set; } = AssistantFileCategories.AlwaysLoaded;

    [Newtonsoft.Json.JsonProperty("description")]
    public string? Description { get; set; }
}

public class UserAssistantsResult
{
    public List<Assistant> Owned { get; set; } = new();
    public List<Assistant> System { get; set; } = new();
    public List<Assistant> Shared { get; set; } = new();
}
