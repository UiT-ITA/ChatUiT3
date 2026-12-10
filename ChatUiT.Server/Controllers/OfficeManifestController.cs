using System.IO.Compression;
using System.Text;
using ChatUiT.Server.Services.Training;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatUiT.Server.Controllers;

[ApiController]
[AllowAnonymous]
[AllowWithoutTraining]
public sealed class OfficeManifestController : ControllerBase
{
    private const string Section = "OfficeAddin";
    private static readonly string[] RequiredKeys = ["AddinUrl", "AppUrl"];

    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;

    public OfficeManifestController(IConfiguration configuration, IWebHostEnvironment environment)
    {
        _configuration = configuration;
        _environment = environment;
    }

    [HttpGet("office/office.xml")]
    public Task<IActionResult> Office() => XmlManifest("office.template.xml");

    [HttpGet("office/outlook.xml")]
    public Task<IActionResult> Outlook() => XmlManifest("outlook.template.xml");

    [HttpGet("office/chatuit-teams.zip")]
    public async Task<IActionResult> Teams()
    {
        if (MissingSettings() is { } missing)
        {
            return missing;
        }
        var template = _environment.WebRootFileProvider.GetFileInfo("office/chatuit-teams.template.zip");
        if (!template.Exists)
        {
            return NotFound();
        }

        var output = new MemoryStream();
        await using (var source = template.CreateReadStream())
        using (var input = new ZipArchive(source, ZipArchiveMode.Read))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                await using var entryInput = entry.Open();
                var target = zip.CreateEntry(entry.FullName);
                await using var entryOutput = target.Open();
                if (entry.FullName == "manifest.json")
                {
                    using var reader = new StreamReader(entryInput, Encoding.UTF8);
                    var text = Fill(await reader.ReadToEndAsync());
                    await entryOutput.WriteAsync(Encoding.UTF8.GetBytes(text));
                }
                else
                {
                    await entryInput.CopyToAsync(entryOutput);
                }
            }
        }

        output.Position = 0;
        return File(output, "application/zip", "chatuit-teams.zip");
    }

    private async Task<IActionResult> XmlManifest(string templateName)
    {
        if (MissingSettings() is { } missing)
        {
            return missing;
        }
        var template = _environment.WebRootFileProvider.GetFileInfo($"office/{templateName}");
        if (!template.Exists)
        {
            return NotFound();
        }

        await using var stream = template.CreateReadStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Content(Fill(await reader.ReadToEndAsync()), "application/xml", Encoding.UTF8);
    }

    private IActionResult? MissingSettings()
    {
        var missing = RequiredKeys
            .Where(key => string.IsNullOrWhiteSpace(_configuration[$"{Section}:{key}"]))
            .Select(key => $"{Section}__{key}")
            .ToList();
        return missing.Count == 0
            ? null
            : StatusCode(StatusCodes.Status500InternalServerError,
                "The Office add-in manifests need these settings on the web app or slot: " + string.Join(", ", missing));
    }

    // The placeholders must match placeholderReplacements in ChatUiT.Office/webpack.config.js.
    private string Fill(string template)
    {
        var addinUrl = new Uri(_configuration[$"{Section}:AddinUrl"]!.TrimEnd('/') + "/");
        var appUrl = new Uri(_configuration[$"{Section}:AppUrl"]!.TrimEnd('/') + "/");
        return template
            .Replace("{{AddinUrl}}", addinUrl.AbsoluteUri)
            .Replace("{{AppUrl}}", appUrl.AbsoluteUri)
            .Replace("{{AddinOrigin}}", addinUrl.GetLeftPart(UriPartial.Authority))
            .Replace("{{AddinHost}}", addinUrl.Authority)
            .Replace("{{AppHost}}", appUrl.Authority);
    }
}
