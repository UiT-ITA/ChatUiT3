using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;

namespace ChatUiT.Server.Services.MediaGenerations;

using ChatUiT.Server.Hubs;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.AiProviders.Images;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.Streaming;
using ChatUiT.Server.Errors;

/// <summary>
/// Runs generations in the background, the way chat replies run: each run has a deadline and
/// can be cancelled, and its events go into a <see cref="LiveStream{TEvent}"/> that clients
/// read over the hub. A generation is stored when it starts, and its finished outputs and
/// outcome when it is done.
/// </summary>
public sealed class MediaGenerationService
{
    /// <summary>Upper bound on a run, per image it asks for.</summary>
    private static readonly TimeSpan TimeoutPerImage = TimeSpan.FromMinutes(5);

    /// <summary>How long a finished run's events stay readable for late clients.</summary>
    private static readonly TimeSpan StreamRetention = TimeSpan.FromMinutes(5);

    private readonly IAiProviderRegistry _providers;
    private readonly IDatabaseService _database;
    private readonly FileService _files;
    private readonly IHubContext<AppHub, IAppHubClient> _hubContext;
    private readonly Telemetry.AppTelemetry _telemetry;
    private readonly ConcurrentDictionary<string, LiveStream<MediaGenerationEvent>> _streams = new();
    private readonly ConcurrentDictionary<string, RunHandle> _runs = new();
    private readonly ConcurrentDictionary<string, MediaGeneration> _generations = new();

    public MediaGenerationService(
        IAiProviderRegistry providers,
        IDatabaseService database,
        FileService files,
        IHubContext<AppHub, IAppHubClient> hubContext,
        Telemetry.AppTelemetry telemetry)
    {
        _providers = providers;
        _database = database;
        _files = files;
        _hubContext = hubContext;
        _telemetry = telemetry;
    }

    /// <summary>Starts an image generation or edit. The request must already have passed <see cref="ImageParameterValidator"/>.</summary>
    public async Task<MediaGeneration> StartImageGenerationAsync(string userId, ImageRequest request)
    {
        var timeout = TimeoutPerImage * request.Parameters.Count;
        var generation = new MediaGeneration
        {
            Deadline = DateTime.UtcNow + timeout,
            UserId = userId,
            Type = ModelType.Image,
            ModelId = request.Model.Id,
            ModelName = request.Model.ModelName,
            Prompt = request.Parameters.Prompt
        };
        await _database.AddMediaGenerationAsync(generation);

        var parameters = request.Parameters;
        var info = new Telemetry.ImageGenerationInfo(
            generation.Id,
            request.Model.ModelId,
            parameters.Size is { } size ? $"{size.Width}x{size.Height}" : parameters.AutoAspectRatio ? "auto" : null,
            parameters.Quality?.ToString(),
            parameters.Count,
            parameters.InputImages.Count);
        _telemetry.ImageGenerationStarted(info);

        var provider = _providers.For(request.Endpoint.EndpointType);
        Start(generation, info, timeout, (stream, stopwatch, cancellationToken) => RunImageGenerationAsync(provider, request, generation, stream, stopwatch, cancellationToken));
        return generation;
    }

    /// <summary>False when nothing is running: the run already finished, or the generation belongs to someone else.</summary>
    public bool TryCancel(string userId, string generationId)
    {
        if (!_runs.TryGetValue(Key(userId, generationId), out var handle))
        {
            return false;
        }

        // Flag before cancelling: the run reads it the moment the token fires.
        handle.UserCancelled = true;

        try
        {
            handle.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        return true;
    }

    /// <summary>The user's generations, newest first. A stale one is marked as failed first, as <see cref="GetGenerationAsync"/> does.</summary>
    public async Task<List<MediaGeneration>> GetGenerationsAsync(string userId)
    {
        var generations = await _database.GetMediaGenerationsAsync(userId);
        for (var i = 0; i < generations.Count; i++)
        {
            generations[i] = await FailIfStaleAsync(generations[i]);
        }

        return generations;
    }

    /// <summary>
    /// The generation, or null when the user has none with the id. One left Running (for example
    /// after a server restart mid-run) is marked as failed once its deadline has passed and no
    /// run for it is active.
    /// </summary>
    public async Task<MediaGeneration?> GetGenerationAsync(string userId, string generationId)
    {
        var generation = await _database.GetMediaGenerationAsync(userId, generationId);
        return generation == null ? null : await FailIfStaleAsync(generation);
    }

    private async Task<MediaGeneration> FailIfStaleAsync(MediaGeneration generation)
    {
        if (generation.Status != MediaGenerationStatus.Running ||
            DateTime.UtcNow < generation.Deadline ||
            _generations.ContainsKey(Key(generation.UserId, generation.Id)))
        {
            return generation;
        }

        generation.Finish(MediaGenerationStatus.Failed, ErrorCodes.ImageGenerationStale.FormatWithoutReference());
        await _database.UpdateMediaGenerationAsync(generation);
        return generation;
    }

    /// <summary>An output of a generation whose events are still kept. Null otherwise.</summary>
    public MediaOutput? FindRunningOutput(string userId, string generationId, string outputId) =>
        _generations.TryGetValue(Key(userId, generationId), out var generation) ? generation.FindOutput(outputId) : null;

    /// <summary>Deletes the generation and its files.</summary>
    public async Task DeleteAsync(string userId, string generationId)
    {
        await _database.DeleteMediaGenerationAsync(userId, generationId);
        await _files.DeleteAllAsync(generationId);
    }

    /// <summary>Deletes every generation of the user with its files. Returns the number of generations deleted.</summary>
    public Task<int> DeleteAllAsync(string userId) => DeleteWhereAsync(userId, _ => true);

    /// <summary>
    /// Deletes the user's generations last updated before <paramref name="cutoff"/>, with their
    /// files. A generation is last updated when it finishes. Returns the number of generations deleted.
    /// </summary>
    public Task<int> DeleteNotUpdatedSinceAsync(string userId, DateTime cutoff) =>
        DeleteWhereAsync(userId, generation => (generation.FinishedAt ?? generation.CreatedAt) < cutoff);

    private async Task<int> DeleteWhereAsync(string userId, Func<MediaGeneration, bool> predicate)
    {
        var deleted = 0;
        foreach (var generation in (await _database.GetMediaGenerationsAsync(userId)).Where(predicate))
        {
            await DeleteAsync(userId, generation.Id);
            deleted++;
        }

        return deleted;
    }

    /// <summary>Sends the generation's events, from the first, to one hub connection.</summary>
    public void StartClientStream(string connectionId, string userId, string generationId)
    {
        if (!_streams.TryGetValue(Key(userId, generationId), out var stream))
        {
            _telemetry.ImageStreamMissing(generationId);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var generationEvent in stream.GetReader())
                {
                    await _hubContext.Clients.Client(connectionId).ReceiveMediaGenerationEvent(generationId, generationEvent);
                }
            }
            catch (Exception ex)
            {
                _telemetry.ImageStreamFailed(generationId, connectionId, ex);
            }
        });
    }

    private void Start(
        MediaGeneration generation,
        Telemetry.ImageGenerationInfo info,
        TimeSpan timeout,
        Func<LiveStream<MediaGenerationEvent>, Stopwatch, CancellationToken, Task> run)
    {
        var key = Key(generation.UserId, generation.Id);
        var stream = new LiveStream<MediaGenerationEvent>();
        _streams[key] = stream;
        _generations[key] = generation;

        // The run is registered for cancelling before its task starts
        var cancellation = new CancellationTokenSource();
        var handle = new RunHandle { Cts = cancellation };
        cancellation.CancelAfter(timeout);
        _runs[key] = handle;

        _ = Task.Run(async () =>
        {
            using var ownedCancellation = cancellation;
            var stopwatch = Stopwatch.StartNew();

            try
            {
                try
                {
                    await run(stream, stopwatch, cancellation.Token);
                    generation.Finish(MediaGenerationStatus.Completed);
                    Record(Telemetry.Outcomes.Succeeded, null, null);
                }
                catch (Exception) when (handle.UserCancelled)
                {
                    generation.Finish(MediaGenerationStatus.Cancelled);
                    Record(Telemetry.Outcomes.Cancelled, null, null);
                }
                catch (OperationCanceledException)
                {
                    var error = ErrorCodes.ImageGenerationTimedOut with { Message = $"The model did not finish within {timeout.TotalMinutes:0} minutes." };
                    generation.Finish(MediaGenerationStatus.Failed, error.Format());
                    Record(Telemetry.Outcomes.Failed, Telemetry.ErrorCategories.Timeout, null, error);
                }
                catch (ImageGenerationFailedException ex)
                {
                    generation.Finish(MediaGenerationStatus.Failed, ex.Error.Format());
                    Record(Telemetry.Outcomes.Failed, null, ex, ex.Error);
                }
                catch (Exception ex)
                {
                    var error = ProviderErrors.Classify(ex) ?? ErrorCodes.ImageGenerationFailed;
                    generation.Finish(MediaGenerationStatus.Failed, error.Format());
                    Record(Telemetry.Outcomes.Failed, null, ex, error);
                }
                finally
                {
                    _runs.TryRemove(key, out _);
                }

                await SaveAsync(generation);
                PublishOutcome(generation, stream, stopwatch);
            }
            finally
            {
                await Task.Delay(StreamRetention);
                _generations.TryRemove(key, out _);
                if (_streams.TryRemove(key, out var removed))
                {
                    removed.Dispose();
                }
            }

            void Record(string outcome, string? errorCategory, Exception? exception, ErrorCode? error = null) =>
                _telemetry.ImageGenerationFinished(info, outcome, stopwatch.ElapsedMilliseconds, generation.InputTokens, generation.OutputTokens, errorCategory, exception, error?.Code);
        });
    }

    /// <summary>
    /// Stores the finished outputs as the generation's files and writes its outcome. When that
    /// fails, the generation fails without files. When the generation was deleted meanwhile, its
    /// files are deleted.
    /// </summary>
    private async Task SaveAsync(MediaGeneration generation)
    {
        try
        {
            var files = new List<ChatFile>();
            foreach (var output in generation.Outputs.Where(o => o.PartialIndex == null).OrderBy(o => o.Index))
            {
                using var content = new MemoryStream(output.Content, writable: false);
                var fileName = $"image-{output.Index + 1}.{output.MediaType.Split('/')[1]}";
                files.Add(await _files.StoreGenerationFileAsync(generation.Id, output.Id, fileName, output.MediaType, content, CancellationToken.None));
            }

            generation.SetFiles(files);
            if (!await _database.UpdateMediaGenerationAsync(generation))
            {
                await _files.DeleteAllAsync(generation.Id);
            }
        }
        catch (Exception ex)
        {
            _telemetry.ImageGenerationSaveFailed(generation.Id, ex);
            generation.SetFiles([]);
            generation.Finish(MediaGenerationStatus.Failed, ErrorCodes.ImageGenerationNotSaved.Format());
            try
            {
                await _files.DeleteAllAsync(generation.Id);
                await _database.UpdateMediaGenerationAsync(generation);
            }
            catch (Exception cleanupException)
            {
                _telemetry.ImageGenerationSaveFailed(generation.Id, cleanupException);
            }
        }
    }

    private static async Task RunImageGenerationAsync(
        IAiProvider provider,
        ImageRequest request,
        MediaGeneration generation,
        LiveStream<MediaGenerationEvent> stream,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        await foreach (var imageEvent in provider.GenerateImagesAsync(request, cancellationToken))
        {
            switch (imageEvent)
            {
                case ImageStreamEvent.PartialImage partial:
                    PublishOutput(generation.AddOutput(partial.ImageIndex, partial.PartialIndex, ImageApiHttp.MediaType(partial.Format), partial.Content), MediaGenerationEventKind.PartialOutput);
                    break;
                case ImageStreamEvent.Image image:
                    PublishOutput(generation.AddOutput(image.ImageIndex, null, ImageApiHttp.MediaType(image.Format), image.Content), MediaGenerationEventKind.Output);
                    break;
                case ImageStreamEvent.Usage usage:
                    generation.AddUsage(usage.InputTokens, usage.OutputTokens);
                    stream.Publish(new MediaGenerationEvent
                    {
                        Kind = MediaGenerationEventKind.Usage,
                        ElapsedMs = stopwatch.ElapsedMilliseconds,
                        InputTokens = generation.InputTokens,
                        OutputTokens = generation.OutputTokens
                    });
                    break;
            }
        }

        void PublishOutput(MediaOutput output, MediaGenerationEventKind kind) => stream.Publish(new MediaGenerationEvent
        {
            Kind = kind,
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            OutputId = output.Id,
            OutputIndex = output.Index,
            PartialIndex = output.PartialIndex,
            MediaType = output.MediaType
        });
    }

    private static void PublishOutcome(MediaGeneration generation, LiveStream<MediaGenerationEvent> stream, Stopwatch stopwatch)
    {
        stream.Publish(new MediaGenerationEvent
        {
            Kind = generation.Status switch
            {
                MediaGenerationStatus.Completed => MediaGenerationEventKind.Completed,
                MediaGenerationStatus.Cancelled => MediaGenerationEventKind.Cancelled,
                _ => MediaGenerationEventKind.Failed
            },
            ElapsedMs = stopwatch.ElapsedMilliseconds,
            Error = generation.Error
        });
        stream.Complete();
    }

    private static string Key(string userId, string generationId) => $"{userId}:{generationId}";
}
