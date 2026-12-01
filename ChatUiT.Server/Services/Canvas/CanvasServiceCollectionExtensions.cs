using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services.Canvas;

public static class CanvasServiceCollectionExtensions
{
    /// <summary>Registers the Canvas client, the sign-in state protector and the Canvas toolbox.</summary>
    public static IServiceCollection AddCanvasToolbox(this IServiceCollection services)
    {
        services.AddHttpClient(CanvasClient.HttpClientName, client => client.DefaultRequestHeaders.UserAgent.ParseAdd(CanvasClient.UserAgent));
        services.AddHttpClient(CanvasClient.FileHttpClientName, client => client.DefaultRequestHeaders.UserAgent.ParseAdd(CanvasClient.UserAgent));
        services.AddSingleton<CanvasClient>();
        services.AddSingleton<CanvasStateProtector>();

        foreach (var function in CanvasToolbox.Functions)
        {
            services.AddSingleton(function);
            services.AddSingleton<ITool>(sp => (ITool)sp.GetRequiredService(function));
        }

        services.AddSingleton<IToolbox>(CanvasToolbox.Build);
        return services;
    }
}
