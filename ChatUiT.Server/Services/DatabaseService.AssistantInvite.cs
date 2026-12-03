using System.Net;
using ChatUiT.Server.Models;
using Microsoft.Azure.Cosmos;

namespace ChatUiT.Server.Services;

public partial class DatabaseService
{
    public async Task CreateAssistantInviteAsync(AssistantInvite invite)
    {
        await EnsureInitializedAsync();

        var document = new AssistantInviteDocument
        {
            Id = invite.Id,
            PartitionKey = ConfigurationPartitionKeyValue,
            AssistantId = invite.AssistantId,
            SingleUse = invite.SingleUse,
            ExpiresOn = invite.ExpiresOn,
            Used = invite.Used
        };

        await _assistantInviteContainer!.CreateItemAsync(document, new PartitionKey(ConfigurationPartitionKey));
    }

    public async Task<AssistantInvite?> GetAssistantInviteAsync(string inviteId)
    {
        await EnsureInitializedAsync();

        var document = await ReadItemOrDefaultAsync<AssistantInviteDocument>(_assistantInviteContainer!, inviteId, ConfigurationPartitionKey);

        return document == null
            ? null
            : new AssistantInvite
            {
                Id = document.Id,
                AssistantId = document.AssistantId,
                SingleUse = document.SingleUse,
                ExpiresOn = document.ExpiresOn,
                Used = document.Used
            };
    }

    public async Task<bool> MarkAssistantInviteUsedAsync(string inviteId)
    {
        await EnsureInitializedAsync();

        try
        {
            await _assistantInviteContainer!.PatchItemAsync<AssistantInviteDocument>(
                inviteId,
                new PartitionKey(ConfigurationPartitionKey),
                new[] { PatchOperation.Set("/used", true) },
                new PatchItemRequestOptions { FilterPredicate = "FROM c WHERE c.used = false" });
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task ReleaseAssistantInviteAsync(string inviteId)
    {
        await EnsureInitializedAsync();

        await _assistantInviteContainer!.PatchItemAsync<AssistantInviteDocument>(
            inviteId,
            new PartitionKey(ConfigurationPartitionKey),
            new[] { PatchOperation.Set("/used", false) });
    }
}
