using Microsoft.AspNetCore.DataProtection;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Teams;

public static class TeamsExtensions
{
    public static IHostApplicationBuilder AddTeams(this IHostApplicationBuilder builder)
    {
        var dataDir = builder.Configuration["Gateway:DataDir"]
            ?? Path.Combine(builder.Environment.ContentRootPath, ".data");

        // The DataProtection keys are stored in a file, so the stored cookies can still be decrypted after a restart
        // (without the keys, the cookies have to be imported again).
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")))
            .SetApplicationName("teams-gateway");

        builder.Services.AddSingleton<SecureStore>();
        builder.Services.AddSingleton<SkypeTokenProvider>();
        builder.Services.AddSingleton<IPeopleDirectory, PeopleDirectory>();
        builder.Services.AddHttpClient(nameof(PeopleDirectory));
        builder.Services.AddHttpClient<ChatsvcClient>(client =>
            client.BaseAddress = new Uri("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/"));
        builder.Services.AddHttpClient<MediaClient>();
        builder.Services.AddSingleton<TrouterClient>();
        return builder;
    }
}
