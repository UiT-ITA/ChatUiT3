using System.Collections.Generic;

namespace ChatUiT.Server.Models;

public class UserInfo
{
    public string Username { get; set; } = string.Empty;
    public List<UserRole> Roles { get; set; } = new List<UserRole>();
    public UserPreferences Preferences { get; set; } = new UserPreferences();

    /// <summary>The user's stored result of the mandatory training, or null when they have not passed it.</summary>
    public TrainingResult? Training { get; set; }
}

/// <summary>A passed attempt at the mandatory training test.</summary>
public class TrainingResult
{
    public DateTimeOffset CompletedAt { get; set; }
    public int Score { get; set; }
    public int QuestionCount { get; set; }
    public int CourseVersion { get; set; }
}

public class UserPreferences
{
    public NotificationSettings Notifications { get; set; } = new NotificationSettings();
    public DisplaySettings Display { get; set; } = new DisplaySettings();
    public UserProfile Profile { get; set; } = new UserProfile();
    public List<string> SharedAssistantIds { get; set; } = new List<string>();
    public List<string> FavoritedAssistantIds { get; set; } = new List<string>();
    public List<string> HiddenAssistantIds { get; set; } = new List<string>();

    /// <summary>
    /// The assistant the user pinned for new chats, or null when they have not pinned one.
    /// Kept as stored even when it stops being usable: eligibility is re-checked on every read
    /// (the assistant may be deleted, its model removed, or its model may no longer be
    /// default-eligible), so a pin that stops resolving starts working again by itself if the
    /// assistant's model is switched back. Nothing cascades into this field when someone else
    /// edits a shared or system assistant.
    /// </summary>
    public string? DefaultAssistantId { get; set; }

    public ChatRetentionSettings ChatRetention { get; set; } = new ChatRetentionSettings();
}

/// <summary>How long the user's chats are kept before they are deleted automatically.</summary>
public class ChatRetentionSettings
{
    public const string Forever = "forever";

    /// <summary>The periods the user can choose, with their length. Forever has no length.</summary>
    public static readonly IReadOnlyDictionary<string, TimeSpan?> Periods = new Dictionary<string, TimeSpan?>
    {
        ["1week"] = TimeSpan.FromDays(7),
        ["1month"] = TimeSpan.FromDays(30),
        ["3months"] = TimeSpan.FromDays(90),
        ["1year"] = TimeSpan.FromDays(365),
        [Forever] = null
    };

    /// <summary>One of the keys of <see cref="Periods"/>.</summary>
    public string Period { get; set; } = Forever;

    /// <summary>Chats not updated within the period, other than favourites, are deleted.</summary>
    public bool AutoDelete { get; set; }
}

public class NotificationSettings
{
    // Will be used later for push notifications
    public Dictionary<string, bool> DismissedNotifications { get; set; } = new Dictionary<string, bool>();
}

/// <summary>
/// What the user has told us about themselves. Read only by prompt snippets an assistant
/// owner has enabled; nothing here comes from the directory.
/// </summary>
public class UserProfile
{
    public string DisplayName { get; set; } = string.Empty;
    public string JobRole { get; set; } = string.Empty;
    public string AnswerPreferences { get; set; } = string.Empty;
}

public class DisplaySettings
{
    public string Theme { get; set; } = "dark";
    public string Language { get; set; } = "en-US";
    public bool CompactMode { get; set; } = false;
    public int FontSize { get; set; } = 14;
}
