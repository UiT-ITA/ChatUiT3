using ChatUiT.Server.Models;
using ChatUiT.Server.Services.MediaGenerations;
using ChatUiT.Server.Telemetry;

namespace ChatUiT.Server.Services;

/// <summary>
/// Once an hour, deletes the chats of every user who has switched on automatic deletion, when
/// the chat is not a favourite and was last updated longer ago than the user's period. Deletes
/// the user's generations last updated longer ago than the period as well.
/// </summary>
public sealed class ChatRetentionService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IDatabaseService _databaseService;
    private readonly IChatService _chatService;
    private readonly MediaGenerationService _mediaGenerations;
    private readonly AppTelemetry _telemetry;

    public ChatRetentionService(IDatabaseService databaseService, IChatService chatService, MediaGenerationService mediaGenerations, AppTelemetry telemetry)
    {
        _databaseService = databaseService;
        _chatService = chatService;
        _mediaGenerations = mediaGenerations;
        _telemetry = telemetry;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await DeleteOldChatsAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _telemetry.ChatAutoDeleteFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Deletes the old chats and generations of every user who has switched on automatic deletion.</summary>
    public async Task DeleteOldChatsAsync(CancellationToken cancellationToken)
    {
        foreach (var (userId, retention) in await _databaseService.GetUsersWithChatRetentionAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!ChatRetentionSettings.Periods.TryGetValue(retention.Period, out var period) || period == null)
            {
                continue;
            }

            try
            {
                var cutoff = DateTime.UtcNow - period.Value;
                var deleted = await _chatService.DeleteChatsNotUpdatedSinceAsync(userId, cutoff);
                var deletedGenerations = await _mediaGenerations.DeleteNotUpdatedSinceAsync(userId, cutoff);
                if (deleted > 0 || deletedGenerations > 0)
                {
                    _telemetry.ChatsAutoDeleted(deleted, deletedGenerations, retention.Period);
                }
            }
            catch (Exception ex)
            {
                _telemetry.ChatAutoDeleteFailed(ex);
            }
        }
    }
}
