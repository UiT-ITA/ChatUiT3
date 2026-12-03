using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatUiT.Server.Controllers;

// The signed-in user's own profile: the facts prompt snippets may read.
[ApiController]
[Route("api/users/me/profile")]
[Authorize]
public class UsersController : ControllerBase
{
    private const int NameMaxLength = 200;
    private const int AnswerPreferencesMaxLength = 2000;

    private readonly IDatabaseService _databaseService;
    private readonly UserService _userService;
    private readonly Telemetry.AppTelemetry _telemetry;

    public UsersController(IDatabaseService databaseService, UserService userService, Telemetry.AppTelemetry telemetry)
    {
        _databaseService = databaseService;
        _userService = userService;
        _telemetry = telemetry;
    }

    [HttpGet]
    public async Task<ActionResult<UserProfileDto>> GetProfile()
    {
        var user = await _databaseService.GetUserAsync(_userService.GetCurrentUserId(User));
        return Ok(MapToDto(user?.Preferences.Profile ?? new UserProfile()));
    }

    [HttpPut]
    public async Task<ActionResult<UserProfileDto>> UpdateProfile([FromBody] UserProfileDto request)
    {
        var user = await _databaseService.GetUserAsync(_userService.GetCurrentUserId(User));
        if (user == null)
        {
            return NotFound();
        }

        var previous = user.Preferences.Profile;
        user.Preferences.Profile = new UserProfile
        {
            DisplayName = Clamp(request.DisplayName, NameMaxLength),
            JobRole = Clamp(request.JobRole, NameMaxLength),
            AnswerPreferences = Clamp(request.AnswerPreferences, AnswerPreferencesMaxLength)
        };

        await _databaseService.UpdateUserAsync(user);

        var profile = user.Preferences.Profile;
        var changed = new List<string>();
        if (previous.DisplayName != profile.DisplayName) changed.Add("displayName");
        if (previous.JobRole != profile.JobRole) changed.Add("jobRole");
        if (previous.AnswerPreferences != profile.AnswerPreferences) changed.Add("answerPreferences");
        _telemetry.ProfileUpdated(changed);
        return Ok(MapToDto(user.Preferences.Profile));
    }

    [HttpGet("~/api/users/me/chat-retention")]
    public async Task<ActionResult<ChatRetentionDto>> GetChatRetention()
    {
        var user = await _databaseService.GetUserAsync(_userService.GetCurrentUserId(User));
        return Ok(MapToDto(user?.Preferences.ChatRetention ?? new ChatRetentionSettings()));
    }

    [HttpPut("~/api/users/me/chat-retention")]
    public async Task<ActionResult<ChatRetentionDto>> UpdateChatRetention([FromBody] ChatRetentionDto request)
    {
        if (request.Period == null || !ChatRetentionSettings.Periods.ContainsKey(request.Period))
        {
            return Errors.ApiErrors.BadRequest(Errors.ErrorCodes.RequestInvalid, "The period must be 1week, 1month, 3months, 1year or forever.");
        }

        var user = await _databaseService.GetUserAsync(_userService.GetCurrentUserId(User));
        if (user == null)
        {
            return NotFound();
        }

        user.Preferences.ChatRetention = new ChatRetentionSettings
        {
            Period = request.Period,
            AutoDelete = request.AutoDelete
        };

        await _databaseService.UpdateUserAsync(user);
        return Ok(MapToDto(user.Preferences.ChatRetention));
    }

    private static ChatRetentionDto MapToDto(ChatRetentionSettings retention) => new()
    {
        Period = retention.Period,
        AutoDelete = retention.AutoDelete
    };

    private static string Clamp(string? value, int maxLength)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static UserProfileDto MapToDto(UserProfile profile) => new()
    {
        DisplayName = profile.DisplayName,
        JobRole = profile.JobRole,
        AnswerPreferences = profile.AnswerPreferences
    };
}
