using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

public class ServiceRegistrationTests
{
    // With a registration missing, the relay would only fail at startup after a deployment
    [Fact]
    public void Hosted_services_and_their_dependencies_resolve()
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.Services.AddLogging();
        builder.AddRelayServices();
        using var services = builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var hosted = services.GetServices<IHostedService>().ToList();

        Assert.Contains(hosted, s => s is RelayWorker);
        Assert.Contains(hosted, s => s is SlackSocketMode);
    }
}
