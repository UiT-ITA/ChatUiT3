using ChatUiT.Server.Models;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ChatUiT.Server.Services;

public partial class DatabaseService
{
    public async Task AddMediaGenerationAsync(MediaGeneration generation)
    {
        await EnsureInitializedAsync();

        await _mediaGenerationContainer!.CreateItemAsync(MapMediaGenerationDocument(generation), new PartitionKey(generation.UserId));
    }

    public async Task<bool> UpdateMediaGenerationAsync(MediaGeneration generation)
    {
        await EnsureInitializedAsync();

        try
        {
            await _mediaGenerationContainer!.ReplaceItemAsync(MapMediaGenerationDocument(generation), generation.Id, new PartitionKey(generation.UserId));
            return true;
        }
        catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<MediaGeneration?> GetMediaGenerationAsync(string userId, string generationId)
    {
        await EnsureInitializedAsync();

        var document = await ReadItemOrDefaultAsync<MediaGenerationDocument>(_mediaGenerationContainer!, generationId, userId);
        return document == null ? null : MapMediaGeneration(document);
    }

    public async Task<List<MediaGeneration>> GetMediaGenerationsAsync(string userId)
    {
        await EnsureInitializedAsync();

        var documents = await QueryItemsAsync<MediaGenerationDocument>(
            _mediaGenerationContainer!,
            new QueryDefinition("SELECT * FROM c WHERE c.userId = @userId ORDER BY c.createdAt DESC")
                .WithParameter("@userId", userId),
            userId);

        return documents.Select(MapMediaGeneration).ToList();
    }

    public async Task DeleteMediaGenerationAsync(string userId, string generationId)
    {
        await EnsureInitializedAsync();

        try
        {
            await _mediaGenerationContainer!.DeleteItemAsync<MediaGenerationDocument>(generationId, new PartitionKey(userId));
        }
        catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
        }
    }

    private static MediaGenerationDocument MapMediaGenerationDocument(MediaGeneration generation) => new()
    {
        Id = generation.Id,
        UserId = generation.UserId,
        Type = generation.Type,
        ModelId = generation.ModelId,
        ModelName = generation.ModelName,
        Prompt = generation.Prompt,
        CreatedAt = generation.CreatedAt,
        Deadline = generation.Deadline,
        Status = generation.Status,
        Error = generation.Error,
        FinishedAt = generation.FinishedAt,
        InputTokens = generation.InputTokens,
        OutputTokens = generation.OutputTokens,
        Files = generation.Files.ToList()
    };

    private static MediaGeneration MapMediaGeneration(MediaGenerationDocument document) => MediaGeneration.Restore(
        document.Id,
        document.UserId,
        document.Type,
        document.ModelId,
        document.ModelName,
        document.Prompt,
        document.CreatedAt,
        document.Deadline,
        document.Status,
        document.Error,
        document.FinishedAt,
        document.InputTokens,
        document.OutputTokens,
        document.Files);

    private sealed class MediaGenerationDocument
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        [JsonProperty("userId")]
        public string UserId { get; set; } = string.Empty;

        [JsonProperty("type")]
        [JsonConverter(typeof(StringEnumConverter))]
        public ModelType Type { get; set; }

        [JsonProperty("modelId")]
        public string ModelId { get; set; } = string.Empty;

        [JsonProperty("modelName")]
        public string ModelName { get; set; } = string.Empty;

        [JsonProperty("prompt")]
        public string Prompt { get; set; } = string.Empty;

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("deadline")]
        public DateTime Deadline { get; set; }

        [JsonProperty("status")]
        [JsonConverter(typeof(StringEnumConverter))]
        public MediaGenerationStatus Status { get; set; }

        [JsonProperty("error")]
        public string? Error { get; set; }

        [JsonProperty("finishedAt")]
        public DateTime? FinishedAt { get; set; }

        [JsonProperty("inputTokens")]
        public int? InputTokens { get; set; }

        [JsonProperty("outputTokens")]
        public int? OutputTokens { get; set; }

        [JsonProperty("files")]
        public List<ChatFile> Files { get; set; } = new();
    }
}
