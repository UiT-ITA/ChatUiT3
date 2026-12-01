using System.Net;
using System.Text;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.Encryption;
using Microsoft.Azure.Cosmos;

namespace ChatUiT.Server.Services;

public partial class DatabaseService
{
    public async Task<CanvasConnection?> GetCanvasConnectionAsync(string userId)
    {
        await EnsureInitializedAsync();

        var document = await ReadItemOrDefaultAsync<CanvasConnectionDocument>(_canvasConnectionsContainer!, userId, userId);
        if (document == null)
        {
            return null;
        }

        var key = await _chatKeys.GetUserKeyAsync(userId);
        return new CanvasConnection
        {
            UserId = document.UserId,
            CanvasUserId = document.CanvasUserId,
            CanvasUserName = document.CanvasUserName,
            RefreshToken = Encoding.UTF8.GetString(ChatContentCipher.Decrypt(key, document.RefreshToken)),
            ConnectedAt = document.ConnectedAt
        };
    }

    public async Task SaveCanvasConnectionAsync(CanvasConnection connection)
    {
        await EnsureInitializedAsync();

        var key = await _chatKeys.GetUserKeyAsync(connection.UserId);
        var document = new CanvasConnectionDocument
        {
            Id = connection.UserId,
            UserId = connection.UserId,
            CanvasUserId = connection.CanvasUserId,
            CanvasUserName = connection.CanvasUserName,
            RefreshToken = ChatContentCipher.Encrypt(key, Encoding.UTF8.GetBytes(connection.RefreshToken)),
            ConnectedAt = connection.ConnectedAt
        };

        await _canvasConnectionsContainer!.UpsertItemAsync(document, new PartitionKey(connection.UserId));
    }

    public async Task<bool> DeleteCanvasConnectionAsync(string userId)
    {
        await EnsureInitializedAsync();

        try
        {
            await _canvasConnectionsContainer!.DeleteItemAsync<CanvasConnectionDocument>(userId, new PartitionKey(userId));
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }
}
