using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChatUiT.Server.Errors;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.Files;

namespace ChatUiT.Server.Services;

/// <summary>
/// Writes every chat of a user as a zip: one file with all chats in the chosen format, and the
/// originals of the chats' files under <c>files/</c>. Red chats are written decrypted.
/// </summary>
public sealed class ChatExportService
{
    public static readonly IReadOnlyDictionary<string, string> FileExtensions = new Dictionary<string, string>
    {
        ["json"] = "json",
        ["markdown"] = "md",
        ["txt"] = "txt"
    };

    private const int ChatsLoadedAtOnce = 8;

    private readonly IChatService _chatService;
    private readonly FileService _fileService;

    public ChatExportService(IChatService chatService, FileService fileService)
    {
        _chatService = chatService;
        _fileService = fileService;
    }

    /// <param name="format">One of the keys of <see cref="FileExtensions"/>.</param>
    /// <param name="destination">A stream that accepts synchronous writes.</param>
    public async Task WriteAsync(string userId, string format, Stream destination, CancellationToken cancellationToken)
    {
        var exportedAt = DateTime.UtcNow;
        var files = new List<ExportedFile>();

        await using var archive = await ZipArchive.CreateAsync(destination, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);

        var chatsEntry = archive.CreateEntry($"chats.{FileExtensions[format]}", CompressionLevel.Optimal);
        await using (var chatsStream = await chatsEntry.OpenAsync(cancellationToken))
        {
            var writer = CreateWriter(format, chatsStream, exportedAt);
            await writer.BeginAsync();

            foreach (var batch in (await _chatService.GetChatListAsync(userId)).Chunk(ChatsLoadedAtOnce))
            {
                var chats = await Task.WhenAll(batch.Select(header => _chatService.GetChatByIdAsync(userId, header.Id, includeFileContent: false)));
                foreach (var chat in chats)
                {
                    if (chat == null)
                    {
                        continue;
                    }

                    var messages = chat.Messages
                        .Where(message => message.Role != AiChatRole.System)
                        .Select(message => new ExportedMessage(message, message.Files.Select(file => AddFile(files, chat.Id, file)).ToList()))
                        .ToList();

                    await writer.WriteChatAsync(chat, messages);
                }
            }

            await writer.EndAsync();
        }

        foreach (var file in files)
        {
            FileDownload original;
            try
            {
                original = await _fileService.OpenChatFileAsync(userId, file.ChatId, file.File);
            }
            catch (FileRequestException)
            {
                continue;
            }

            var entry = archive.CreateEntry(file.Path, CompressionLevel.Optimal);
            await using var entryStream = await entry.OpenAsync(cancellationToken);
            await original.WriteToAsync(entryStream, cancellationToken);
        }
    }

    private static ExportedFile AddFile(List<ExportedFile> files, string chatId, ChatFile file)
    {
        var exported = new ExportedFile(chatId, file, $"files/{chatId}/{file.Id}/{SafeFileName(file.SourceFilename)}");
        files.Add(exported);
        return exported;
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return safe.Length == 0 || safe == "." || safe == ".." ? "file" : safe;
    }

    private static ChatWriter CreateWriter(string format, Stream stream, DateTime exportedAt) => format switch
    {
        "json" => new JsonChatWriter(stream, exportedAt),
        "markdown" => new TextChatWriter(stream, exportedAt, markdown: true),
        _ => new TextChatWriter(stream, exportedAt, markdown: false)
    };

    private sealed record ExportedFile(string ChatId, ChatFile File, string Path);

    private sealed record ExportedMessage(ChatMessage Message, List<ExportedFile> Files);

    private abstract class ChatWriter
    {
        public abstract Task BeginAsync();
        public abstract Task WriteChatAsync(Chat chat, List<ExportedMessage> messages);
        public abstract Task EndAsync();
    }

    private sealed class JsonChatWriter(Stream stream, DateTime exportedAt) : ChatWriter
    {
        private readonly Utf8JsonWriter _json = new(stream, new JsonWriterOptions { Indented = true });

        public override async Task BeginAsync()
        {
            _json.WriteStartObject();
            _json.WriteString("exportedAt", exportedAt);
            _json.WriteStartArray("chats");
            await _json.FlushAsync();
        }

        public override async Task WriteChatAsync(Chat chat, List<ExportedMessage> messages)
        {
            _json.WriteStartObject();
            _json.WriteString("id", chat.Id);
            _json.WriteString("name", chat.Name);
            _json.WriteString("createdAt", chat.CreatedAt);
            _json.WriteString("updatedAt", chat.UpdatedAt);
            _json.WriteBoolean("isFavorite", chat.IsFavorite);
            _json.WriteBoolean("redEnabled", chat.RedEnabled);
            _json.WriteString("assistantId", chat.AssistantId);
            _json.WriteStartArray("messages");
            foreach (var (message, files) in messages)
            {
                _json.WriteStartObject();
                _json.WriteString("id", message.Id);
                _json.WriteString("role", message.Role.ToString());
                _json.WriteString("timestamp", message.Timestamp);
                _json.WriteString("assistantName", message.AssistantName);
                _json.WriteString("content", message.Content);
                _json.WriteStartArray("files");
                foreach (var file in files)
                {
                    _json.WriteStartObject();
                    _json.WriteString("name", file.File.SourceFilename);
                    _json.WriteString("contentType", file.File.ContentType);
                    _json.WriteNumber("size", file.File.Size);
                    _json.WriteString("path", file.Path);
                    _json.WriteEndObject();
                }
                _json.WriteEndArray();
                _json.WriteEndObject();
            }
            _json.WriteEndArray();
            _json.WriteEndObject();
            await _json.FlushAsync();
        }

        public override async Task EndAsync()
        {
            _json.WriteEndArray();
            _json.WriteEndObject();
            await _json.FlushAsync();
            await _json.DisposeAsync();
        }
    }

    private sealed class TextChatWriter(Stream stream, DateTime exportedAt, bool markdown) : ChatWriter
    {
        private readonly StreamWriter _text = new(stream, new UTF8Encoding(false), leaveOpen: true);

        private static string Time(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

        public override async Task BeginAsync()
        {
            await _text.WriteLineAsync(markdown ? "# ChatUiT export" : "ChatUiT export");
            await _text.WriteLineAsync($"Exported: {Time(exportedAt)}");
            await _text.WriteLineAsync();
        }

        public override async Task WriteChatAsync(Chat chat, List<ExportedMessage> messages)
        {
            if (markdown)
            {
                await _text.WriteLineAsync($"## {chat.Name}");
                await _text.WriteLineAsync();
            }
            else
            {
                await _text.WriteLineAsync(new string('=', 60));
                await _text.WriteLineAsync(chat.Name);
                await _text.WriteLineAsync(new string('=', 60));
            }

            await _text.WriteLineAsync($"Created: {Time(chat.CreatedAt)}{(markdown ? "  " : "")}");
            await _text.WriteLineAsync($"Updated: {Time(chat.UpdatedAt)}{(markdown ? "  " : "")}");
            await _text.WriteLineAsync($"Favorite: {(chat.IsFavorite ? "yes" : "no")}{(markdown ? "  " : "")}");
            await _text.WriteLineAsync($"Red: {(chat.RedEnabled ? "yes" : "no")}");
            await _text.WriteLineAsync();

            foreach (var (message, files) in messages)
            {
                var author = message.Role == AiChatRole.Assistant && !string.IsNullOrWhiteSpace(message.AssistantName)
                    ? message.AssistantName
                    : message.Role.ToString();
                await _text.WriteLineAsync(markdown
                    ? $"### {author} ({Time(message.Timestamp)})"
                    : $"[{author}] {Time(message.Timestamp)}");
                await _text.WriteLineAsync();
                await _text.WriteLineAsync(message.Content);
                await _text.WriteLineAsync();

                if (files.Count > 0)
                {
                    await _text.WriteLineAsync("Files:");
                    foreach (var file in files)
                    {
                        await _text.WriteLineAsync(markdown
                            ? $"- [{file.File.SourceFilename}](<{file.Path}>)"
                            : $"- {file.File.SourceFilename}: {file.Path}");
                    }
                    await _text.WriteLineAsync();
                }
            }

            await _text.FlushAsync();
        }

        public override async Task EndAsync()
        {
            await _text.FlushAsync();
            await _text.DisposeAsync();
        }
    }
}
