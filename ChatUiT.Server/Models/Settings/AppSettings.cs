namespace ChatUiT.Server.Models;

public class AppSettings
{
    // Model.Id preselected when creating assistants
    public string DefaultModelId { get; set; } = string.Empty;

    // Model.Id used to generate names for new chats
    public string ChatNamingModelId { get; set; } = string.Empty;

    // Assistant.Id a new chat starts on when the user has not pinned one of their own.
    // Unlike the two model ids above this is passed through unresolved: resolving it needs the
    // caller's assistant list, which lives in the client, so SettingsService does not depend on
    // IAssistantService just to validate one id.
    public string DefaultAssistantId { get; set; } = string.Empty;

    // The Canvas instance the Canvas tools read from, e.g. https://uit.instructure.com
    public string CanvasBaseUrl { get; set; } = string.Empty;

    // Client id of the Canvas developer key
    public string CanvasClientId { get; set; } = string.Empty;

    // Client secret of the Canvas developer key. Never sent to the client.
    public string CanvasClientSecret { get; set; } = string.Empty;
}
