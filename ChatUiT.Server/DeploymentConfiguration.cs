namespace ChatUiT.Server;

public static class DeploymentConfiguration
{
    private static readonly string[] RequiredKeys =
    [
        "EntraId:TenantId",
        "EntraId:ClientId",
        "EntraId:Audience",
        "BlobStorage:AccountEndpoint",
        "KeyVault:Uri",
    ];

    private static readonly string[] CosmosKeys =
    [
        "CosmosNoSql:AccountEndpoint",
        "CosmosNoSql:ConnectionString",
        "ConnectionStrings:CosmosDBConnection",
        "ConnectionStrings:CosmosNoSql",
    ];

    public static IReadOnlyList<string> Missing(IConfiguration configuration)
    {
        var missing = RequiredKeys.Where(key => IsMissing(configuration, key)).Select(EnvironmentVariableName).ToList();
        if (CosmosKeys.All(key => IsMissing(configuration, key)))
        {
            missing.Add(string.Join(" or ", CosmosKeys.Select(EnvironmentVariableName)));
        }
        return missing;
    }

    public static void ThrowIfIncomplete(IConfiguration configuration)
    {
        var missing = Missing(configuration);
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "The deployment is missing these settings. Set them as app settings on the web app or slot: " + string.Join(", ", missing));
        }
    }

    private static bool IsMissing(IConfiguration configuration, string key) => string.IsNullOrWhiteSpace(configuration[key]);

    private static string EnvironmentVariableName(string key) => key.Replace(":", "__");
}
