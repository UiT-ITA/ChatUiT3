using System.Reflection;
using ChatUiT.Server.Errors;
using ChatUiT.Server.Hubs;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using ChatUiT.Server.Services.TokenCounting;
using ChatUiT.Server.Services.Tools;
using ChatUiT.Server.Telemetry;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ChatUiT.Server.Tests;

/// <summary>Adding a shared assistant with an invite, against a fake database.</summary>
public class AssistantInviteServiceTests
{
    private const string Owner = "owner@uit.no";
    private const string Recipient = "recipient@uit.no";
    private static readonly UserAccess Access = new([], []);

    private readonly Assistant _assistant = new() { Id = "assistant-1", Name = "Pirat" };
    private readonly UserInfo _user = new() { Username = Recipient };
    private readonly Fake<IDatabaseService> _database;
    private readonly AssistantService _service;
    private AssistantInvite? _invite = new() { Id = "invite-1", AssistantId = "assistant-1", SingleUse = true };
    private bool _markSucceeds = true;
    private bool _saveSucceeds = true;

    public AssistantInviteServiceTests()
    {
        typeof(Assistant).GetProperty("OwnerId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_assistant, Owner);

        IDatabaseService database;
        (database, _database) = Fake<IDatabaseService>.Create();
        _database.Handlers["GetAssistantInviteAsync"] = _ => Task.FromResult(_invite);
        _database.Handlers["GetAssistantByIdAsync"] = _ => Task.FromResult<Assistant?>(_assistant);
        _database.Handlers["GetUserAsync"] = _ => Task.FromResult<UserInfo?>(_user);
        _database.Handlers["MarkAssistantInviteUsedAsync"] = _ => Task.FromResult(_markSucceeds);
        _database.Handlers["UpdateUserAsync"] = _ => Task.FromResult(_saveSucceeds);

        var (toolAccess, toolAccessFake) = Fake<IToolAccessService>.Create();
        toolAccessFake.Handlers["CheckToolIdsAsync"] = _ => Task.FromResult(new ToolIdCheck([], []));

        _service = new AssistantService(
            database,
            Fake<IModelService>.Create().Proxy,
            Fake<IHubContext<AppHub, IAppHubClient>>.Create().Proxy,
            Fake<IToolboxRegistry>.Create().Proxy,
            toolAccess,
            Fake<ITokenCountingService>.Create().Proxy,
            Options.Create(new ToolOptions()),
            new AppTelemetry(NullLogger<AppTelemetry>.Instance),
            null!);
    }

    private async Task<ErrorCode> AddRefusedWith()
        => (await Assert.ThrowsAsync<AssistantInviteException>(() => _service.AddSharedAssistantAsync("invite-1", Recipient, Access))).Error;

    [Fact]
    public async Task Add_SingleUseInvite_AddsTheAssistantAndMarksTheInviteUsed()
    {
        Assert.True(await _service.AddSharedAssistantAsync("invite-1", Recipient, Access));

        Assert.Equal(["assistant-1"], _user.Preferences.SharedAssistantIds);
        Assert.Contains("MarkAssistantInviteUsedAsync", _database.Calls);
        Assert.DoesNotContain("ReleaseAssistantInviteAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_UnlimitedInvite_DoesNotMarkTheInviteUsed()
    {
        _invite!.SingleUse = false;

        Assert.True(await _service.AddSharedAssistantAsync("invite-1", Recipient, Access));

        Assert.DoesNotContain("MarkAssistantInviteUsedAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_ExpiredInvite_IsRefusedBeforeTheAssistantIsRead()
    {
        _invite!.ExpiresOn = new DateOnly(2000, 1, 1);

        Assert.Equal(ErrorCodes.AssistantInviteExpired, await AddRefusedWith());
        Assert.DoesNotContain("GetAssistantByIdAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_MissingInvite_IsRefusedBeforeTheAssistantIsRead()
    {
        _invite = null;

        Assert.Equal(ErrorCodes.AssistantInviteInvalid, await AddRefusedWith());
        Assert.DoesNotContain("GetAssistantByIdAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_ByTheOwner_IsRefusedAndKeepsTheInvite()
    {
        Assert.Equal(ErrorCodes.AssistantInviteOwnAssistant,
            (await Assert.ThrowsAsync<AssistantInviteException>(() => _service.AddSharedAssistantAsync("invite-1", Owner, Access))).Error);
        Assert.DoesNotContain("MarkAssistantInviteUsedAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_WhenTheUserHasTheAssistant_IsRefusedAndKeepsTheInvite()
    {
        _user.Preferences.SharedAssistantIds.Add("assistant-1");

        Assert.Equal(ErrorCodes.AssistantInviteAlreadyAdded, await AddRefusedWith());
        Assert.DoesNotContain("MarkAssistantInviteUsedAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_WhenSomeoneElseUsedTheInviteFirst_IsRefusedAndSavesNothing()
    {
        _markSucceeds = false;

        Assert.Equal(ErrorCodes.AssistantInviteUsed, await AddRefusedWith());
        Assert.DoesNotContain("UpdateUserAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_WhenTheUserIsNotSaved_ReleasesTheInvite()
    {
        _saveSucceeds = false;

        Assert.False(await _service.AddSharedAssistantAsync("invite-1", Recipient, Access));
        Assert.Contains("ReleaseAssistantInviteAsync", _database.Calls);
    }

    [Fact]
    public async Task Add_WhenSavingTheUserThrows_ReleasesTheInvite()
    {
        _database.Handlers["UpdateUserAsync"] = _ => Task.FromException<bool>(new InvalidOperationException("Cosmos is down"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.AddSharedAssistantAsync("invite-1", Recipient, Access));
        Assert.Contains("ReleaseAssistantInviteAsync", _database.Calls);
    }
}

/// <summary>
/// A stand-in for an interface. A method listed in <see cref="Handlers"/> runs its handler. Any other
/// method returns a completed task, a stand-in for an interface type, or the type's default value.
/// </summary>
public class Fake<T> : DispatchProxy where T : class
{
    public Dictionary<string, Func<object?[]?, object?>> Handlers { get; } = new();
    public List<string> Calls { get; } = new();

    public static (T Proxy, Fake<T> Fake) Create()
    {
        var proxy = DispatchProxy.Create<T, Fake<T>>();
        return (proxy, (Fake<T>)(object)proxy);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        Calls.Add(method!.Name);
        if (Handlers.TryGetValue(method.Name, out var handler)) return handler(args);

        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var result = DefaultOf(type.GetGenericArguments()[0]);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, [result]);
        }
        return DefaultOf(type);
    }

    private static object? DefaultOf(Type type)
    {
        if (type.IsInterface) return DispatchProxy.Create(type, typeof(Fake<>).MakeGenericType(type));
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
