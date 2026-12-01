using ChatUiT.Server.Errors;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatUiT.Server.Controllers;

[ApiController]
[Route("api/admin/settings")]
[Authorize(Roles = "Admin")]
public class AdminSettingsController : ControllerBase
{
    private readonly ISettingsService _settingsService;
    private readonly IModelService _modelService;
    private readonly IAssistantService _assistantService;

    public AdminSettingsController(
        ISettingsService settingsService,
        IModelService modelService,
        IAssistantService assistantService)
    {
        _settingsService = settingsService;
        _modelService = modelService;
        _assistantService = assistantService;
    }

    [HttpGet]
    public async Task<ActionResult<AppSettingsDto>> GetSettings()
    {
        // Effective, so the page shows the model actually in use rather than a blank selection
        var settings = await _settingsService.GetEffectiveAppSettingsAsync();
        return Ok(MapToDto(settings));
    }

    [HttpPut]
    public async Task<ActionResult<AppSettingsDto>> UpdateSettings(UpdateAppSettingsDto updateDto)
    {
        if (!await IsKnownModelAsync(updateDto.DefaultModelId))
        {
            return ApiErrors.BadRequest(ErrorCodes.SettingsModelUnknown, $"Unknown model id {updateDto.DefaultModelId}.");
        }

        if (!await IsKnownModelAsync(updateDto.ChatNamingModelId))
        {
            return ApiErrors.BadRequest(ErrorCodes.SettingsModelUnknown, $"Unknown model id {updateDto.ChatNamingModelId}.");
        }

        if (!await IsSystemAssistantAsync(updateDto.DefaultAssistantId))
        {
            return ApiErrors.BadRequest(ErrorCodes.SettingsAssistantUnknown, $"Unknown system assistant id {updateDto.DefaultAssistantId}.");
        }

        var canvasBaseUrl = (updateDto.CanvasBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (canvasBaseUrl.Length > 0 && !IsCanvasBaseUrl(canvasBaseUrl))
        {
            return ApiErrors.BadRequest(ErrorCodes.SettingsCanvasUrlInvalid);
        }

        var stored = await _settingsService.GetAppSettingsAsync();
        var settings = new AppSettings
        {
            DefaultModelId = updateDto.DefaultModelId,
            ChatNamingModelId = updateDto.ChatNamingModelId,
            DefaultAssistantId = updateDto.DefaultAssistantId,
            CanvasBaseUrl = canvasBaseUrl,
            CanvasClientId = (updateDto.CanvasClientId ?? string.Empty).Trim(),
            CanvasClientSecret = string.IsNullOrWhiteSpace(updateDto.CanvasClientSecret) ? stored.CanvasClientSecret : updateDto.CanvasClientSecret.Trim()
        };

        await _settingsService.UpdateAppSettingsAsync(settings);

        return Ok(MapToDto(settings));
    }

    private static AppSettingsDto MapToDto(AppSettings settings) => new()
    {
        DefaultModelId = settings.DefaultModelId,
        ChatNamingModelId = settings.ChatNamingModelId,
        DefaultAssistantId = settings.DefaultAssistantId,
        CanvasBaseUrl = settings.CanvasBaseUrl,
        CanvasClientId = settings.CanvasClientId,
        CanvasClientSecretSet = !string.IsNullOrEmpty(settings.CanvasClientSecret)
    };

    // An absolute https address with no path, query or fragment
    private static bool IsCanvasBaseUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.AbsolutePath == "/"
            && uri.Query.Length == 0
            && uri.Fragment.Length == 0
            && string.IsNullOrEmpty(uri.UserInfo);

    // An empty id means "not selected" and is always valid
    private async Task<bool> IsKnownModelAsync(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return true;
        }

        return await _modelService.GetModelAsync<LanguageModel>(modelId) != null;
    }

    // Deliberately not checked against Model.AllowedAsDefault: that flag exists so users cannot
    // pin an expensive model, and an admin choosing the org-wide default is exactly who should
    // be trusted with that decision. Only "is this a real system assistant" is enforced.
    private async Task<bool> IsSystemAssistantAsync(string assistantId)
    {
        if (string.IsNullOrWhiteSpace(assistantId))
        {
            return true;
        }

        return await _assistantService.GetSystemAssistantForAdminAsync(assistantId) != null;
    }
}
