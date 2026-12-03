using ChatUiT.Server.Errors;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.AiProviders.Images;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.MediaGenerations;

namespace ChatUiT.Server.Controllers;

/// <summary>
/// The user's generations with image models (and later voice models). A generation runs in
/// the background; its events arrive over the hub and its outputs are downloaded here.
/// </summary>
[ApiController]
[Route("api/media-generations")]
[Authorize]
public class MediaGenerationsController : ControllerBase
{
    /// <summary>A mask or a markup image beside the input images.</summary>
    private const int MaxOverlayImages = 2;

    /// <summary>Room for the request JSON and the multipart framing.</summary>
    private const long FormOverheadBytes = 1024 * 1024;

    private readonly MediaGenerationService _generations;
    private readonly ImagePromptRefiner _promptRefiner;
    private readonly IDatabaseService _database;
    private readonly FileService _fileService;
    private readonly IModelService _modelService;
    private readonly IAiProviderRegistry _providers;
    private readonly UserService _userService;

    public MediaGenerationsController(
        MediaGenerationService generations,
        ImagePromptRefiner promptRefiner,
        IDatabaseService database,
        FileService fileService,
        IModelService modelService,
        IAiProviderRegistry providers,
        UserService userService)
    {
        _generations = generations;
        _promptRefiner = promptRefiner;
        _database = database;
        _fileService = fileService;
        _modelService = modelService;
        _providers = providers;
        _userService = userService;
    }

    /// <summary>The image models the caller's roles allow.</summary>
    [HttpGet("image-models")]
    public async Task<ActionResult<List<UserImageModelDto>>> GetImageModels()
    {
        var models = await _modelService.GetModelsForUserAsync<ImageModel>(_userService.GetUserRoles(User));
        return Ok(models
            .OrderBy(m => m.ModelName, StringComparer.OrdinalIgnoreCase)
            .Select(m => new UserImageModelDto
            {
                Id = m.Id,
                ModelName = m.ModelName,
                Description = m.Description,
                Capabilities = ModelDtoMapper.ToDto(m.Capabilities)
            })
            .ToList());
    }

    [HttpGet]
    public async Task<ActionResult<List<MediaGenerationDto>>> GetGenerations()
    {
        var generations = await _generations.GetGenerationsAsync(_userService.GetCurrentUserId(User));
        return Ok(generations.Select(MediaGenerationDto.From).ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<MediaGenerationDto>> GetGeneration(string id)
    {
        var generation = await _generations.GetGenerationAsync(_userService.GetCurrentUserId(User), id);
        return generation == null ? ApiErrors.NotFound(ErrorCodes.MediaGenerationNotFound) : Ok(MediaGenerationDto.From(generation));
    }

    /// <summary>An output, from memory while the run's events are kept, and else from the stored files.</summary>
    [HttpGet("{id}/outputs/{outputId}")]
    public async Task<IActionResult> GetOutput(string id, string outputId, CancellationToken cancellationToken)
    {
        var userId = _userService.GetCurrentUserId(User);
        if (_generations.FindRunningOutput(userId, id, outputId) is { } output)
        {
            return File(output.Content, output.MediaType);
        }

        try
        {
            var file = await _fileService.OpenGenerationFileAsync(userId, id, outputId);
            return file == null
                ? ApiErrors.NotFound(ErrorCodes.MediaOutputNotFound)
                : await FileTransfer.WriteAsync(Response, file, download: false, cancellationToken);
        }
        catch (FileRequestException ex)
        {
            return FileTransfer.Error(ex);
        }
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteGeneration(string id)
    {
        var userId = _userService.GetCurrentUserId(User);
        if (await _database.GetMediaGenerationAsync(userId, id) == null)
        {
            return ApiErrors.NotFound(ErrorCodes.MediaGenerationNotFound);
        }

        await _generations.DeleteAsync(userId, id);
        return NoContent();
    }

    /// <summary>Rewrites a prompt for an image model with the default language model.</summary>
    [HttpPost("image-models/{modelId}/refine-prompt")]
    public async Task<ActionResult<RefineImagePromptResultDto>> RefineImagePrompt(string modelId, [FromBody] RefineImagePromptRequestDto dto, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dto.Prompt))
        {
            return ApiErrors.BadRequest(ErrorCodes.ImagePromptRequired);
        }

        var model = await _modelService.GetModelForUserAsync<ImageModel>(modelId, _userService.GetUserRoles(User));
        if (model == null)
        {
            return ApiErrors.NotFound(ErrorCodes.ImageModelNotFound);
        }

        try
        {
            var prompt = await _promptRefiner.RefineAsync(model, dto.Prompt, dto.IsEdit, cancellationToken);
            return Ok(new RefineImagePromptResultDto { Prompt = prompt });
        }
        catch (ImagePromptRefinementException ex)
        {
            return ApiErrors.Result(StatusCodes.Status422UnprocessableEntity, ex.Error);
        }
    }

    /// <summary>
    /// Starts an image generation on <paramref name="modelId"/>, or an edit when input images are
    /// sent. The form holds an <see cref="ImageGenerationRequestDto"/> as JSON in <c>request</c> and
    /// the files in <c>inputImages</c>, <c>mask</c> and <c>markup</c>. The body may be as large as
    /// the model's input limits allow.
    /// </summary>
    [HttpPost("image-models/{modelId}/generations")]
    [Consumes("multipart/form-data")]
    [DisableFormValueModelBinding]
    public async Task<ActionResult<MediaGenerationDto>> StartImageGeneration(string modelId, CancellationToken cancellationToken)
    {
        if (await _modelService.GetModelForUserAsync<ImageModel>(modelId, _userService.GetUserRoles(User)) == null)
        {
            return ApiErrors.NotFound(ErrorCodes.ImageModelNotFound);
        }

        var resolved = await _modelService.GetModelWithEndpointAsync<ImageModel>(modelId);
        if (resolved is not var (endpoint, model) || !_providers.Supports(endpoint.EndpointType))
        {
            return ApiErrors.BadRequest(ErrorCodes.ImageEndpointMissing);
        }

        var form = await ReadFormAsync(model.Capabilities, cancellationToken);
        if (form == null)
        {
            return ApiErrors.Result(StatusCodes.Status413PayloadTooLarge, ErrorCodes.ImagesTooLarge);
        }

        ImageGenerationRequestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ImageGenerationRequestDto>(form["request"].ToString(), JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return ApiErrors.BadRequest(ErrorCodes.ImageRequestNotJson);
        }

        if (dto == null)
        {
            return ApiErrors.BadRequest(ErrorCodes.ImageRequestEmpty);
        }

        var inputImages = form.Files.GetFiles("inputImages");
        var mask = form.Files.GetFile("mask");
        var markup = form.Files.GetFile("markup");

        var images = new List<ImageInput>();
        foreach (var file in inputImages)
        {
            if (await ReadImageAsync(file) is not { } image)
            {
                return ApiErrors.BadRequest(ErrorCodes.NotAnImage, $"{file.FileName} is not a PNG, JPEG or WebP image.");
            }

            images.Add(image);
        }

        ImageInput? maskImage = null;
        if (mask != null && (maskImage = await ReadImageAsync(mask)) == null)
        {
            return ApiErrors.BadRequest(ErrorCodes.NotAnImage, $"{mask.FileName} is not a PNG, JPEG or WebP image.");
        }

        ImageInput? markupImage = null;
        if (markup != null && (markupImage = await ReadImageAsync(markup)) == null)
        {
            return ApiErrors.BadRequest(ErrorCodes.NotAnImage, $"{markup.FileName} is not a PNG, JPEG or WebP image.");
        }

        var parameters = new ImageGenerationParameters
        {
            Prompt = dto.Prompt.Trim(),
            Size = dto.Size == null ? null : new ImageSize(dto.Size.Width, dto.Size.Height),
            AutoAspectRatio = dto.AutoAspectRatio,
            Quality = dto.Quality,
            Count = dto.Count,
            OutputFormat = dto.OutputFormat,
            Compression = dto.Compression,
            Background = dto.Background,
            Moderation = dto.Moderation,
            PartialImages = dto.PartialImages,
            WebGrounding = dto.WebGrounding,
            InputImages = images,
            Mask = maskImage,
            Markup = markupImage
        };

        var problems = ImageParameterValidator.Validate(model.Capabilities, parameters);
        if (problems.Count > 0)
        {
            return ApiErrors.BadRequest(problems);
        }

        var generation = await _generations.StartImageGenerationAsync(
            _userService.GetCurrentUserId(User),
            new ImageRequest { Model = model, Endpoint = endpoint, Parameters = parameters });

        return Accepted(MediaGenerationDto.From(generation));
    }

    [HttpPost("{id}/cancel")]
    public IActionResult CancelGeneration(string id)
    {
        return _generations.TryCancel(_userService.GetCurrentUserId(User), id) ? NoContent() : NotFound();
    }

    /// <summary>
    /// The request's form, read with a body limit of what the model accepts: its input images and
    /// a mask or markup at the largest input size. Null when the body is larger. A model without
    /// an input size limit keeps the server's limit.
    /// </summary>
    private async Task<IFormCollection?> ReadFormAsync(ImageModelCapabilities capabilities, CancellationToken cancellationToken)
    {
        var options = new FormOptions();
        if (capabilities.Editing is not { } editing)
        {
            options.MultipartBodyLengthLimit = FormOverheadBytes;
            SetBodyLimit(FormOverheadBytes);
        }
        else if (editing.MaxInputImageBytes is { } maxImageBytes)
        {
            var limit = (editing.MaxInputImages + MaxOverlayImages) * maxImageBytes + FormOverheadBytes;
            options.MultipartBodyLengthLimit = limit;
            SetBodyLimit(limit);
        }

        try
        {
            return await Request.ReadFormAsync(options, cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private void SetBodyLimit(long bytes)
    {
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = bytes;
        }
    }

    /// <summary>The file as an image input, or null when it is not a PNG, JPEG or WebP.</summary>
    private static async Task<ImageInput?> ReadImageAsync(IFormFile file)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer);
        var content = buffer.ToArray();
        return DetectFormat(content) is { } format ? new ImageInput(content, format, file.FileName) : null;
    }

    private static ImageFormat? DetectFormat(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return ImageFormat.Png;
        }

        if (content.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return ImageFormat.Jpeg;
        }

        if (content.Length >= 12 && content[..4].SequenceEqual("RIFF"u8) && content.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return ImageFormat.Webp;
        }

        return null;
    }
}
