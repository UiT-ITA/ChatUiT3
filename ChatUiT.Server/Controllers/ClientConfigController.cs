using System.Text.Json;
using ChatUiT.Server.Services.Training;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatUiT.Server.Controllers;

[ApiController]
[AllowAnonymous]
[AllowWithoutTraining]
public sealed class ClientConfigController : ControllerBase
{
    private readonly IConfiguration _configuration;

    public ClientConfigController(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    [HttpGet("api/client-config.js")]
    public ContentResult Get()
    {
        var instance = (_configuration["EntraId:Instance"] ?? "https://login.microsoftonline.com/").TrimEnd('/');
        var config = new
        {
            clientId = _configuration["EntraId:ClientId"],
            authority = $"{instance}/{_configuration["EntraId:TenantId"]}",
            apiScope = $"{_configuration["EntraId:Audience"]}/{_configuration["EntraId:Scopes"]}",
        };

        Response.Headers.CacheControl = "no-cache";
        return Content($"window.chatuitConfig = {JsonSerializer.Serialize(config)};", "text/javascript");
    }
}
